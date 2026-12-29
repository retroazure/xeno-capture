using System;
using System.Threading;
using XenoCapture.Engine;

namespace XenoCapture.UI;

internal sealed partial class Direct3DHost
{
    sealed partial class RenderLoop
    {
        readonly record struct PredictionMode(int TargetFps, bool RecoveringGaps, bool Warp)
        {
            internal bool Requested => TargetFps > 0 || RecoveringGaps || Warp;
        }

        SourceFramePacing sourcePacing;
        FullscreenSourceCadence steadyCadence;
        GeneratedDisplayTiming sourceTiming;
        bool sourcePacingTimerUnavailable;

        long CaptureDeadline(Packet frame, bool steady)
        {
            long due = steadyCadence.Deadline(frame.Time, frame.Duration, consumedArrival, refreshHz, steady);
            if (!steady || consumedDeadline == 0 ||
                (previousMode != FrameGenerationMode.Off && !Renderer.GenerationCoolingDown)) return due;
            return sourceTiming.ReleaseSource(consumedDeadline, frame.Duration, refreshHz, lastPresentedAt,
                consumedDeadline - consumedArrival);
        }

        readonly record struct SourceSettings(long Viewport, long Duration, PreviewUpscaler Upscaler,
            double Sharpness, AiVideoSettings Ai, DlssSettings Dlss, float Strength, FrameRepair Restore, bool Smoothing);
        SourceSettings lastSourceSettings;
        Packet? lastSource;

        void ClearSourceHistory()
        {
            lastSource?.Dispose();
            lastSource = null;
        }

        long predictionDue;
        long predictionEnd;
        long predictionArrival;
        long predictionRestoreAt;
        bool predictionStarted, predictionSearchedFastMotion;
        bool predictionShown;
        bool? predictionReady;
        double predictionDrawMs;
        long lastWarpAt;

        void RenderSource(FrameGenerationMode requested, in CaptureSnapshot capture, PredictionMode prediction,
            bool paceSource, bool steadySource)
        {
            long predictionInterval = ConfigureSourcePlayback(requested, capture, prediction, out bool predicting);
            if (!capture.HasFrame)
            {
                PresentWithoutCapture(requested, prediction, predictionInterval, predicting);
                return;
            }

            if (!WaitForFrameSlot() || !IsActive() || !IsCurrentMode(requested)) return;
            // ResizeBuffers can stall. Keep the capture slot replaceable until it completes.
            PrepareDraw();
            // Start the draw on arrival. Only the remaining portion of a learned
            // capture deadline can delay presentation, in preview or fullscreen.
            bool canWait = paceSource && !entryAnimating && !sourcePacingTimerUnavailable;
            bool useCaptureCadence = canWait && (requested == FrameGenerationMode.Off
                ? SourceFramePacing.HasRefreshHeadroom(refreshHz, capture.Duration)
                : steadySource && FullscreenSourceCadence.RefreshInterval(capture.Duration, refreshHz) != 0);
            if (!useCaptureCadence) steadyCadence = default;
            bool prepareAhead = useCaptureCadence || (canWait && host.isFullscreen && Renderer.AiVideo.Enabled);
            if (paceSource && !prepareAhead && WaitForSourcePacing()) return;

            host.DiagnosticBeforeFrameLatch?.Invoke();
            using var frame = TakeLatestFrame();
            if (frame == null)
            {
                Interlocked.Increment(ref host.skippedAfterWait);
                return;
            }

            // Compare only with the last successful present. Keep the full image so
            // even a one-pixel change outside the cadence sampler reaches the screen.
            bool automatic = duplicates == DuplicateMode.Automatic && requested == FrameGenerationMode.Off && !entryAnimating;
            var settings = automatic ? new SourceSettings(Volatile.Read(ref host.viewportChangedAt), frame.Duration,
                effects.Upscaler, host.Sharpness, Renderer.AiVideo, Renderer.Dlss, Renderer.EffectStrength,
                Renderer.RestoreAreas, Renderer.EdgeSmoothing) : default;
            var compared = automatic && settings == lastSourceSettings ? lastSource : null;
            if (compared != null && frame.IsExactVideoRepeatOf(compared))
            {
                Interlocked.Increment(ref host.skippedCaptureDuplicates);
                return;
            }
            bool steady = useCaptureCadence && steadySource && FullscreenSourceCadence.RefreshInterval(frame.Duration, refreshHz) != 0;
            if (steady) host.DiagnosticSteadySourceDraw?.Invoke();
            long sourceDue = useCaptureCadence
                ? CaptureDeadline(frame, steady)
                : prepareAhead ? SourcePacingDeadline(frame, consumedArrival, LastSourceDisplayTime(), prepareAhead: true) : 0;

            long featureCreations = Renderer.VsrFeatureCreations;
            bool drawn = DrawSourceFrame(frame, prediction, predicting, !entryAnimating, ref predictionInterval, compared);
            ClearSourceHistory();
            if (!drawn) return;
            predictionDue = 0;
            predictionShown = false;
            host.DiagnosticAfterSourceDraw?.Invoke();

            // Refresh at most once after a long draw so bursts cannot starve presentation.
            using var fresh = RefreshAfterAiStartup(featureCreations, frame.Duration)
                ?? (Clock.Now - consumedArrival >= Math.Max(50_000, frame.Duration) ? TakeLatestFrame() : null);
            bool supersededDuringHold = fresh == null && WaitAfterSourceDraw(requested, sourceDue, steady);
            using var replacement = fresh == null && (useCaptureCadence || supersededDuringHold) ? TakeLatestFrame() : null;
            var newest = fresh ?? replacement;
            if (newest != null)
            {
                if (useCaptureCadence)
                    sourceDue = CaptureDeadline(newest, steady);
                DrawSourceFrame(newest, prediction, predicting, false, ref predictionInterval);
            }
            if (!IsActive()) return;

            var shown = newest ?? frame;
            // The capture clock supplies the cadence. Keep the next refresh
            // available for an early capture or a frame recovering a gap.
            bool accepted = Present(new PresentedFrame(shown.Time, shown.Duration));
            if (accepted && automatic && !Renderer.SourceEffectsPreparing)
            {
                lastSource = shown.Retain();
                lastSourceSettings = settings with { Duration = shown.Duration };
            }
            if (accepted && (requested == FrameGenerationMode.Off || prediction.RecoveringGaps))
            {
                uint? presentCount = !useCaptureCadence && host.isFullscreen && paceSource && !entryAnimating
                    && SourceFramePacing.HasRefreshHeadroom(refreshHz, shown.Duration) ? Renderer.LastPresentCount() : null;
                sourcePacing = new(shown.Time, shown.Duration, consumedArrival, presentCount);
            }
            if (predicting) SchedulePrediction(accepted, prediction, predictionInterval, useCaptureCadence ? sourceDue : 0, shown);
        }

#if XENO_RUST
        long GetPredictionInterval(PredictionMode mode, long contentPeriod) => RustCore.xeno_prediction(
            contentPeriod, refreshHz, mode.TargetFps, mode.RecoveringGaps ? 1 : 0, mode.Warp ? 1 : 0);
#else
        long GetPredictionInterval(PredictionMode mode, long contentPeriod) => mode.Warp
            ? FrameWarpTiming.Interval(contentPeriod, refreshHz) : mode.RecoveringGaps
            ? (SourceFramePacing.HasRefreshHeadroom(refreshHz, contentPeriod) ? contentPeriod : 0)
            : FrameGenerationPolicy.PredictionInterval(mode.TargetFps, refreshHz, contentPeriod);
#endif

        long ConfigureSourcePlayback(FrameGenerationMode requested, in CaptureSnapshot capture,
            PredictionMode mode, out bool predicting)
        {
            long interval = mode.Requested
                ? GetPredictionInterval(mode, mode.RecoveringGaps ? capture.Duration : GetContentPeriod(capture.Duration)) : 0;
            predicting = interval > 0 && (long)capture.Width * capture.Height <= 1920L * 1080
                && Renderer.FrameGenerationFailure == null && timingFailure == null;
            if (predicting && deadline == null)
            {
                try { deadline = new FrameDeadlineWaiter(host.signal); }
                catch (System.ComponentModel.Win32Exception)
                {
                    timingFailure = "Accurate frame timing unavailable";
                    predicting = false;
                }
            }
            if (!predicting)
            {
                if (Renderer.HasInterpolationFrame) Renderer.ResetInterpolation();
                predictionDue = 0;
                predictionShown = false;
                Volatile.Write(ref host.frameGenerationActive, false);
            }
            cadenceDue = 0;
            interpolationStep = 0;
            if (requested == FrameGenerationMode.Off) SetFrameGenerationStatus("Off");
            else if (mode.Requested && (capture.HasFrame || capture.Duration > 0))
                SetFrameGenerationStatus(PredictionStatus(capture, mode, predicting));
            return interval;
        }

        string PredictionStatus(in CaptureSnapshot capture, PredictionMode mode, bool predicting)
        {
            if (timingFailure != null) return timingFailure;
            if (Renderer.FrameGenerationFailure is { } failure) return failure;
            if ((long)capture.Width * capture.Height > 1920L * 1080) return "Motion prediction supports up to 1080p input · showing source";
            if (refreshHz <= 1) return "Display refresh rate unavailable · showing source";
            if (capture.Duration <= 0) return "Waiting for source timing";
            if (mode.Warp)
            {
                if (!predicting) return "Frame Warp · needs a faster display · showing source";
                if (entryAnimating || Renderer.SourceEffectsPreparing) return "Frame Warp · preparing";
                return lastWarpAt > 0 && Clock.Now - lastWarpAt < 1_000_000 ? "Frame Warp · predicting motion from video"
                    : "Frame Warp · showing source until motion is stable";
            }
            if (!predicting)
                return mode.RecoveringGaps ? "Gap recovery needs more display refresh headroom" : "Showing source at its native cadence";
            return mode.RecoveringGaps ? "Gap recovery · late captures only · no frame buffering"
                : $"{Math.Min(mode.TargetFps, refreshHz):0} fps target · no frame buffering";
        }

        void PresentWithoutCapture(FrameGenerationMode requested, PredictionMode prediction, long interval, bool predicting)
        {
            if (predicting && TryPresentPrediction(requested, interval, prediction.RecoveringGaps)) return;
            if (entryAnimating && host.FullscreenEntryStarted != 0 && Renderer.CanRedrawFullscreenMotion)
            {
                if (WaitForMotionRedraw() || !WaitForFrameSlot() || !IsActive()) return;
                lock (host.gate) { if (host.latest != null) return; }
                // New captures wake the wait and keep priority. Between them,
                // move the prepared image without uploading or upscaling it again.
                PrepareDraw(updateAi: false);
                Renderer.RedrawFullscreenMotion();
                lock (host.gate) { if (host.latest != null) return; }
                if (!Present(lastMotionFrame with { Kind = PresentationKind.Repeated }))
                    motionRedrawAt = Clock.Now + EntryRedrawInterval;
                return;
            }

            WaitForWork();
            lock (host.gate)
                if (!host.stopping && host.active && host.latest == null)
                    Interlocked.Increment(ref host.emptyWakeups);
        }

        bool DrawSourceFrame(Packet source, PredictionMode mode, bool predicting, bool allowRepeatSkip, ref long interval,
            Packet? compared = null)
        {
            if (mode.Requested)
            {
                lastCaptureWidth = source.Width;
                lastCaptureHeight = source.Height;
                lastCapturePeriod = source.Duration;
                contentFramePeriod = mode.RecoveringGaps ? source.Duration : GetContentPeriod(source.Duration);
                interval = GetPredictionInterval(mode, contentFramePeriod);
                if (predicting && interval > 0 && (long)source.Width * source.Height <= 1920L * 1080
                    && Renderer.CachePredictionSource(source, contentFramePeriod,
                        allowRepeatSkip && contentFramePeriod > source.Duration * 3 / 2, mode.Warp))
                {
                    if (Renderer.FrameWasDuplicate)
                    {
                        Interlocked.Increment(ref host.skippedCaptureDuplicates);
                        return false;
                    }
                    Renderer.RenderCachedFrame(host.Sharpness, effects.Upscaler, retainForWarp: mode.Warp);
                    return true;
                }
                if (Renderer.HasInterpolationFrame) Renderer.ResetInterpolation();
            }
            Renderer.Draw(source, host.Sharpness, effects.Upscaler, compared);
            return true;
        }

        bool WaitAfterSourceDraw(FrameGenerationMode requested, long due, bool steady)
        {
            if (due <= Clock.Now || !host.SmoothSourcePacing || host.FrameGeneration != requested || !IsActive()) return false;

            // Start GPU work during the hold so it can finish before the present deadline.
            Renderer.SubmitPendingDraw();
            host.DiagnosticDuringSourceHold?.Invoke();
            while (host.SmoothSourcePacing && host.FrameGeneration == requested && (!steady || host.SteadyFullscreenPacing))
            {
                lock (host.gate)
                {
                    if (host.stopping || !host.active) return false;
                    if (host.latest != null) return true;
                }
                if (due <= Clock.Now || !WaitForSourceDeadline(due)) break;
            }
            return false;
        }

        void SchedulePrediction(bool accepted, PredictionMode mode, long interval, long sourceDue, Packet shown)
        {
            predictionDue = 0;
            if (mode.Warp)
            {
                // The actual source has already been submitted. Spend only
                // the spare display slots before the next expected capture.
                predictionReady = false;
                bool enabled = accepted && interval > 0 && !entryAnimating && !Renderer.SourceEffectsPreparing &&
                    Clock.Now - consumedArrival < FrameWarpTiming.Horizon(contentFramePeriod) &&
                    CanShowPrediction(FrameGenerationMode.FrameWarp) && Renderer.BeginFrameWarp(shown);
                Volatile.Write(ref host.frameGenerationActive, enabled);
                if (!enabled) return;
                predictionStarted = true;
                predictionReady = null;
                predictionArrival = consumedArrival;
                // The capture slot is the origin. A slow draw must not push
                // every remaining phase into the next source's refresh.
                predictionDue = consumedArrival + interval;
                predictionEnd = consumedArrival + FrameWarpTiming.Horizon(contentFramePeriod);
                while (predictionDue <= predictionEnd && predictionDue < lastPresentedAt + interval / 3)
                    predictionDue += interval;
                // A recurring 32 ms USB gap must not snap the camera back.
                predictionRestoreAt = consumedArrival + 3 * contentFramePeriod;
                return;
            }
            bool hasPair = accepted && Renderer.HasInterpolationPair;
            Volatile.Write(ref host.frameGenerationActive, hasPair);
            if (!hasPair) return;

            // The same clock that spaces real captures tells gap recovery when
            // the next capture is genuinely late. Early arrivals can carry jitter.
            predictionArrival = mode.RecoveringGaps ? Math.Max(consumedArrival, sourceDue) : consumedArrival;
            if (mode.RecoveringGaps)
            {
                predictionDue = Math.Max(lastPresentedAt + contentFramePeriod / 2,
                    predictionArrival + contentFramePeriod + FrameGenerationPolicy.GapRecoveryGrace(contentFramePeriod));
                predictionEnd = predictionArrival + contentFramePeriod + FrameGenerationPolicy.GapRecoveryExpiry(contentFramePeriod);
                predictionRestoreAt = predictionArrival + contentFramePeriod * 3;
            }
            else
            {
                predictionDue = lastPresentedAt + interval;
                predictionEnd = consumedArrival + contentFramePeriod - interval / 4;
                predictionRestoreAt = consumedArrival + contentFramePeriod + interval / 2;
            }
            predictionStarted = predictionSearchedFastMotion = false;
            predictionReady = null;
        }

        long? LastSourceDisplayTime() => sourcePacing.PresentCount is uint previous
            && Renderer.TryGetDisplayFrame(out var timing) && timing.PresentCount == previous
            ? timing.DisplayedAt(refreshHz) : null;
        long SourcePacingDeadline(Packet frame, long arrival, long? displayedAt, bool prepareAhead = false)
        {
            long? displayDue = displayedAt is long at
                ? sourcePacing.DisplayDeadline(frame.Time, frame.Duration, arrival, refreshHz, at, drawAhead: prepareAhead) : null;
            if (!prepareAhead && displayDue is long due) return due;

            // AI work starts at capture arrival, so cancel early arrival jitter within the
            // existing display hold even when DXGI's estimated phase would release it first.
            long captureDue = sourcePacing.Deadline(frame.Time, frame.Duration, arrival, refreshHz,
                useDisplayBudget: displayDue.HasValue);
            return Math.Max(captureDue, displayDue.GetValueOrDefault());
        }
        bool WaitForSourcePacing()
        {
            if (entryAnimating || sourcePacingTimerUnavailable) return false;
            long? displayedAt = LastSourceDisplayTime();
            long due;
            lock (host.gate)
            {
                if (host.stopping || !host.active || !host.smoothSourcePacing || host.latest is not { } frame) return false;
                due = SourcePacingDeadline(frame, host.latestArrival, displayedAt);
                if (due <= Clock.Now) return false;
                host.waitingForSourcePacing = true;
            }
            try { return WaitForSourceDeadline(due); }
            finally { lock (host.gate) host.waitingForSourcePacing = false; }
        }
        bool WaitForSourceDeadline(long due)
        {
            try
            {
                deadline ??= new FrameDeadlineWaiter(host.signal);
                Interlocked.Increment(ref host.sourcePacingWaits);
                deadline.WaitUntil(due);
                return true;
            }
            catch (System.ComponentModel.Win32Exception) { sourcePacingTimerUnavailable = true; return false; }
        }

        bool CanShowPrediction(FrameGenerationMode requested)
        {
            lock (host.gate)
                return !host.stopping && host.active && host.latest == null && host.fullscreenDock == null && IsCurrentMode(requested);
        }
        bool TryPresentPrediction(FrameGenerationMode requested, long interval, bool recoveringGaps)
        {
            bool warp = requested == FrameGenerationMode.FrameWarp;
            if (warp && (!Renderer.CanRedrawFullscreenMotion || interval <= 0)) return false;
            if (predictionDue == 0 || predictionDue > predictionEnd || predictionReady == false)
            {
                if (!predictionShown) return false;
                if (Clock.Now < predictionRestoreAt) { deadline!.WaitUntil(predictionRestoreAt); return true; }
                if (!WaitForFrameSlot() || !CanShowPrediction(requested)) return true;
                // If the source stalls, settle on the last real image.
                PrepareDraw();
                if (warp) Renderer.RedrawFullscreenMotion();
                else Renderer.RenderCachedFrame(host.Sharpness, effects.Upscaler);
                if (CanShowPrediction(requested))
                {
                    Present(Renderer.CachedFrame with { Kind = PresentationKind.Repeated }, restoreSource: true);
                    predictionShown = false;
                }
                return true;
            }

            if (!CanShowPrediction(requested)) return true;
            long due = predictionDue;
            long release = warp && host.isFullscreen && host.SmoothSourcePacing
                ? FrameWarpTiming.Submission(due, lastPresentedAt, interval, contentFramePeriod) : due;
            long expires = warp
                ? Math.Min(predictionArrival + contentFramePeriod - interval / 3, due + interval / 3)
                : Math.Min(predictionEnd, due + interval / 2);
            long now = Clock.Now;
            if (now > expires) { predictionDue += interval; return true; }
            // Gap recovery leaves the GPU alone during normal source cadence.
            long analysisDue = predictionArrival + interval;
            if (recoveringGaps && now < analysisDue) { deadline!.WaitUntil(analysisDue); return true; }
            if (!predictionStarted)
            {
                predictionStarted = true;
                if (!Renderer.BeginPrediction()) { predictionReady = false; return true; }
            }
            if (!recoveringGaps)
            {
                long lead = warp ? interval / 4 :
                    Math.Clamp((long)(predictionDrawMs * 10_000) + 2_500, 2_500, Math.Min(15_000, interval / 4));
                if (now < release - lead) { deadline!.WaitUntil(release - lead); return true; }
            }
            // A capture is already late here. Resolve motion and queue the draw
            // before its presentation time whenever the GPU has finished.
            long retryAt = recoveringGaps ? Math.Min(expires, due + 45_000) : due;
            if (predictionReady == null)
            {
                bool needsWiderSearch = false;
                predictionReady = warp ? Renderer.FrameWarpReady() : Renderer.PredictionReady(out needsWiderSearch);
                if (recoveringGaps && needsWiderSearch && !predictionSearchedFastMotion
                    && Clock.Now < retryAt - 10_000 && CanShowPrediction(requested))
                {
                    predictionSearchedFastMotion = true;
                    if (Renderer.BeginPrediction(searchFastMotion: true)) predictionReady = null;
                }
            }
            long checkedAt = Clock.Now;
            if (predictionReady == null && checkedAt < retryAt)
            {
                // Retry during a missing capture without waiting out the entire buffer.
                deadline!.WaitUntil(Math.Min(retryAt, checkedAt + 7_500));
                return true;
            }
            if (predictionReady != true)
            {
                predictionDue += interval;
                return true;
            }
            if (!WaitForFrameSlot(expires))
            {
                // A stale source notification can interrupt DXGI readiness.
                // Keep this recovery slot only while there is still time and no real frame.
                if (!recoveringGaps || Clock.Now >= expires || !CanShowPrediction(requested))
                    predictionDue += interval;
                return true;
            }
            predictionDue += interval;
            if (Clock.Now > expires || !CanShowPrediction(requested)) return true;

            PrepareDraw();
            if (Clock.Now > expires || !CanShowPrediction(requested) || (warp && !Renderer.CanRedrawFullscreenMotion)) return true;
            var frame = warp
                ? Renderer.RenderFrameWarp(Math.Max(due, Clock.Now) - predictionArrival, interval, host.Repair)
                : Renderer.RenderPrediction(due - predictionArrival, interval, host.Sharpness, effects.Upscaler);
            predictionDrawMs = Renderer.LastUploadDrawMs;
            if (warp)
            {
                host.DiagnosticAfterWarpDraw?.Invoke();
                if (!CanShowPrediction(requested)) return true;
            }
            if ((recoveringGaps || warp) && Clock.Now < release) Renderer.SubmitPendingDraw();
            while (Clock.Now < release && CanShowPrediction(requested)) deadline!.WaitUntil(release);
            if (Clock.Now <= expires && CanShowPrediction(requested) && Present(frame))
            {
                predictionShown = true;
                if (warp) lastWarpAt = lastPresentedAt;
            }
            return true;
        }
    }
}
