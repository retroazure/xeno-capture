using System;
using System.Threading;
using XenoCapture.Engine;

namespace XenoCapture.UI;

internal sealed partial class Direct3DHost
{
    sealed partial class RenderLoop
    {
        HighRateCadence highRateCadence;
        GenerationDeliveryBudget deliveryBudget;
        GeneratedDisplayTiming generatedTiming;
        int limitedMultiplier;
        int selectedMultiplier;
        (double Refresh, long Period, PreviewUpscaler Upscaler, AiVideoSettings Ai, MotionQuality Quality, bool Sync, DlssSettings Dlss, bool Lite, int Flow) highRateSettings;
        long cadenceEpoch;
        long cadenceDue;
        long lastInterpolationInputAt;
        long cadenceScheduledPeriod;
        long cadenceLead = 15_000;
        long firstVfgDraw;
        long lastGeneratedPair;
        int cadencePhase;
        int interpolationStep;
        bool smoothHalfRate;
        bool extraSmoothPhase;
        (string Content, int Rate, int Limit, long Period, string Detail) statusKey;
        string? statusText;

        bool MonitorRate(int factor, long period) =>
            factor > 4 || (factor == 4 && HighRateCadence.Eligible(period)) ||
            (factor >= 3 && (Renderer.UseVfg || Renderer.UseDlssGeneration));

        bool SelectInterpolation(FrameGenerationMode requested, in CaptureSnapshot capture)
        {
            if (multiplier <= 1 || (!capture.HasFrame && !Renderer.HasInterpolationFrame)) return false;

            long candidatePeriod = GetContentPeriod(capture.Duration);
            // A refresh or content-rate change cannot reinterpret a pair mid-flight.
            if (interpolationStep != 0 && Renderer.HasInterpolationFrame)
            {
                multiplier = limitedMultiplier != 0 ? limitedMultiplier : selectedMultiplier;
                return true;
            }
            if (Renderer.GenerationCoolingDown)
            {
                // Retain provider resources but skip comparison, readback and
                // generation until the next trial. Resume with two fresh inputs.
                if (Renderer.HasInterpolationFrame) Renderer.DiscardInterpolationPair();
                deliveryBudget = default;
                highRateCadence = default;
                generatedTiming = default;
                cadenceScheduledPeriod = 0;
                SetFrameGenerationStatus("GPU busy · showing source frames");
                return false;
            }
            if (requested is FrameGenerationMode.Auto or FrameGenerationMode.VfgAuto)
                multiplier = Math.Max(2, FrameGenerationPolicy.FitDisplay(candidatePeriod, refreshHz));
            selectedMultiplier = multiplier;
            bool generating = timingFailure == null && Renderer.FrameGenerationFailure == null
                && FrameGenerationPolicy.CanGenerate(candidatePeriod, refreshHz, capture.Width, capture.Height, multiplier);
            var settings = (refreshHz, candidatePeriod, host.Upscaler, host.AiVideo, host.MotionQuality, host.SmoothSourcePacing, host.Dlss, host.LiteGeneration, host.MediumFlowHeight);
            if (settings != highRateSettings || !generating)
            {
                highRateCadence = default;
                deliveryBudget = default;
                if (limitedMultiplier != 0 || refreshHz != highRateSettings.Refresh)
                    cadenceScheduledPeriod = 0;
                limitedMultiplier = 0;
                highRateSettings = settings;
            }
            else if (highRateCadence.NeedsLowerMultiplier) ReduceMultiplier(candidatePeriod);
            if (generating && limitedMultiplier != 0) multiplier = limitedMultiplier;
            if (!generating) SetFrameGenerationStatus(InterpolationStatus(capture));
            return generating;
        }

        void ReduceMultiplier(long period)
        {
            int current = limitedMultiplier != 0 ? limitedMultiplier : multiplier;
            limitedMultiplier = current == 3 ? 2 : current > 4
                ? Math.Max(2, FrameGenerationPolicy.FitDisplay(period, refreshHz,
                    FrameGenerationPolicy.UsesDlss(previousMode) ? 4 : current - 1))
                : FrameGenerationPolicy.HighRateFallbackMultiplier(period, refreshHz, host.isFullscreen && host.SmoothSourcePacing);
            highRateCadence = default;
            deliveryBudget = default;
            cadenceScheduledPeriod = 0;
        }

        string InterpolationStatus(in CaptureSnapshot capture)
        {
            if (timingFailure != null) return timingFailure;
            if (Renderer.FrameGenerationFailure is { } failure) return failure;
            if ((long)capture.Width * capture.Height > 1920L * 1080) return "1080p input limit";
            if (capture.Duration <= 0) return "Waiting for source timing";
            if (refreshHz < 2) return "Display refresh rate unavailable";
            return $"Needs {10_000_000.0 * multiplier / GetContentPeriod(capture.Duration):0} Hz · screen {refreshHz:0} Hz";
        }

        void RenderInterpolation(FrameGenerationMode requested, bool pending)
        {
            try { deadline ??= new FrameDeadlineWaiter(host.signal); }
            catch (System.ComponentModel.Win32Exception)
            {
                timingFailure = "Accurate frame timing unavailable";
                return;
            }
            if (!Renderer.HasInterpolationFrame)
            {
                PresentFirstInterpolationFrame(requested, pending);
                return;
            }

            // The two-image history must not be overwritten until every
            // intermediate and the current real frame have been displayed.
            if (pending && interpolationStep == 0)
            {
                using var next = TakeLatestFrame();
                if (next != null)
                {
                    if (!PrepareInterpolation(next)) return;
                    lastInterpolationInputAt = Clock.Now;
                    if (!Renderer.FrameWasDuplicate)
                    {
                        if (Renderer.GenerationCoolingDown)
                        {
                            interpolationStep = multiplier;
                            StartCadence(Clock.Now - contentFramePeriod / multiplier);
                        }
                        else
                        {
                            interpolationStep = Renderer.HasInterpolationPair ? 1 : multiplier;
                            AlignPair();
                        }
                    }
                }
            }
            if (!pending && Clock.Now - lastInterpolationInputAt > Math.Max(contentFramePeriod * 3, 1_000_000))
            {
                Renderer.ResetInterpolation();
                deliveryBudget = default;
                cadenceDue = 0;
                interpolationStep = 0;
                Volatile.Write(ref host.frameGenerationActive, false);
                highRateCadence = default;
                limitedMultiplier = 0;
                SetFrameGenerationStatus("Waiting for video");
                host.signal.WaitOne();
                return;
            }
            // The flip chain already holds this source. Leave the slot free for
            // the next pair, including on irregular USB delivery with VFG.
            // Capture, settings and shutdown signal this wait immediately.
            if (!pending && interpolationStep == 0 && !entryAnimating && host.isFullscreen &&
                host.SmoothSourcePacing && (host.SteadyFullscreenPacing || (Renderer.UseVfg && Renderer.VfgGenerated > 0)) &&
                !Renderer.SourceEffectsPreparing &&
                lastMotionFrame.Kind == PresentationKind.Source && lastMotionFrame.Time == Renderer.CachedFrame.Time)
            {
                host.signal.WaitOne(20);
                return;
            }
            if (cadenceScheduledPeriod != contentFramePeriod) StartCadence(Clock.Now);
            // Submit the GPU work just ahead of the presentation
            // deadline, so its variable cost does not shift the phase.
            long interval = contentFramePeriod / multiplier;
            // The previous phase before VFG starts is a cheap source draw.
            // Use the last first-phase cost instead. Preparation can start
            // sooner, but the presentation deadline never moves.
            long draw = interpolationStep == 1 && Renderer.UseVfg && firstVfgDraw > 0
                ? firstVfgDraw : (long)(Renderer.LastUploadDrawMs * 10_000);
            long lead = interpolationStep == 0 ? 0 : Math.Clamp(draw + 2_500, 2_500, Math.Min(15_000, interval / 4));
            long release = host.SmoothSourcePacing && !entryAnimating
                ? generatedTiming.Release(cadenceDue, interval, refreshHz, lastPresentedAt) : cadenceDue;
            long renderDue = release - lead;
            // Don't consume a flip slot with a duplicate just before the next
            // capture arrives. The capture signal ends this wait immediately.
            if (interpolationStep == 0 && !entryAnimating && Renderer.HasInterpolationPair && !smoothHalfRate)
                renderDue = cadenceDue + Math.Min(15_000, interval / 4);
            if (Clock.Now < renderDue)
            {
                deadline!.WaitUntil(renderDue);
                return;
            }
            // A generated image must never hold the source behind a 20 ms DXGI wait.
            long expires = interpolationStep > 0 && interpolationStep < PairSteps
                ? FrameGenerationPolicy.PhaseExpiry(cadenceDue, interval) : 0;
            if (!WaitForFrameSlot(expires))
            {
                if (expires != 0 && Clock.Now >= expires) SkipIntermediate();
                return;
            }
            if (!IsActive() || !IsCurrentMode(requested)) return;
            if (interpolationStep == 0)
            {
                lock (host.gate) { if (host.latest != null) return; }
            }
            long now = Clock.Now;
            int missed = FrameGenerationPolicy.MissedPhases(now, cadenceDue, contentFramePeriod, multiplier);
            if (missed >= multiplier)
            {
                // A full content interval was lost. Show the newest
                // capture and start a fresh phase sequence.
                using var fresh = TakeLatestFrame();
                if (fresh != null)
                {
                    if (!PrepareInterpolation(fresh)) return;
                    lastInterpolationInputAt = consumedArrival;
                }
                StartCadence(now - contentFramePeriod / multiplier);
                interpolationStep = multiplier;
                extraSmoothPhase = false;
                release = cadenceDue;
            }
            else if (missed > 0)
            {
                if (interpolationStep > 0) interpolationStep = Math.Min(PairSteps, interpolationStep + missed);
                AdvanceCadence(missed);
                if (now < cadenceDue) return;
                release = cadenceDue;
            }
            PrepareDraw();
            bool intermediate = interpolationStep > 0 && interpolationStep < PairSteps;
            long pair = Renderer.InterpolationPairRevision;
            PresentedFrame shown;
            if (intermediate)
            {
                shown = Renderer.RenderIntermediate(interpolationStep, PairSteps, host.Sharpness, host.Upscaler);
                if (interpolationStep == 1 && Renderer.UseVfg && Renderer.VfgGenerated > 0 &&
                    shown.Kind == PresentationKind.Interpolated)
                {
                    long cost = Math.Min(15_000, (long)(Renderer.LastUploadDrawMs * 10_000));
                    firstVfgDraw = cost >= firstVfgDraw ? cost : firstVfgDraw + (cost - firstVfgDraw) / 4;
                }
                if (extraSmoothPhase) shown = shown with { Duration = interval };
            }
            else
            {
                Renderer.RenderCachedFrame(host.Sharpness, host.Upscaler);
                shown = interpolationStep == PairSteps ? Renderer.CachedFrame : Renderer.CachedFrame with { Kind = PresentationKind.Repeated };
            }
            while (Clock.Now < release && IsActive() && IsCurrentMode(requested))
                deadline!.WaitUntil(release);
            if (!IsActive() || !IsCurrentMode(requested)) return;
            if (intermediate && Clock.Now >= FrameGenerationPolicy.PhaseExpiry(cadenceDue, interval))
            {
                SkipIntermediate();
                return;
            }
            if (interpolationStep == 0)
            {
                lock (host.gate) { if (host.latest != null) return; }
            }
            // Do not jump back to the older source after a generated phase has already been shown.
            if (FrameGenerationPolicy.ShouldPresentPhase(shown.Kind, intermediate, pair, lastGeneratedPair))
            {
                if (Present(shown))
                {
                    if (shown.Kind == PresentationKind.Interpolated) lastGeneratedPair = pair;
                    if (shown.Kind == PresentationKind.Repeated)
                        host.DiagnosticRepeat?.Invoke(interpolationStep, Renderer.FrameGenerationDetail,
                            Renderer.FrameMotionConfidence, Renderer.UnmatchedHighContrastFraction, Renderer.GeneratedPixelFraction);
                }
            }
            interpolationStep = intermediate ? interpolationStep + 1 : 0;
            if (!intermediate) extraSmoothPhase = false;
            AdvanceCadence(1);
        }

        int PairSteps => extraSmoothPhase ? 3 : multiplier;

        void SkipIntermediate()
        {
            interpolationStep++;
            AdvanceCadence(1);
        }

        void PresentFirstInterpolationFrame(FrameGenerationMode requested, bool pending)
        {
            if (!pending)
            {
                host.signal.WaitOne();
                return;
            }
            if (!WaitForFrameSlot() || !IsActive() || !IsCurrentMode(requested)) return;
            using var first = TakeLatestFrame();
            if (first == null || !PrepareInterpolation(first)) return;

            PrepareDraw();
            long featureCreations = Renderer.VsrFeatureCreations;
            Renderer.RenderCachedFrame(host.Sharpness, host.Upscaler);
            using var fresh = RefreshAfterAiStartup(featureCreations, contentFramePeriod);
            if (fresh != null && PrepareInterpolation(fresh)) Renderer.RenderCachedFrame(host.Sharpness, host.Upscaler);
            Present(Renderer.CachedFrame);
            cadenceLead = FrameGenerationPolicy.CadenceLead(contentFramePeriod, multiplier, Renderer.FrameAnalysisMs);
            StartCadence(Math.Max(Clock.Now, consumedArrival + cadenceLead));
            interpolationStep = 0;
            lastInterpolationInputAt = Clock.Now;
        }

        bool PrepareInterpolation(Packet packet)
        {
            contentFramePeriod = GetContentPeriod(packet.Duration);
            // A busy flip chain can lose captures even with cheap analysis.
            // Try the existing display-rate fallback before pausing generation.
            if (!entryAnimating && Renderer.HasInterpolationFrame &&
                deliveryBudget.Overloaded(consumedReplacement, packet.Duration, contentFramePeriod))
            {
                if (MonitorRate(multiplier, contentFramePeriod)) ReduceMultiplier(contentFramePeriod);
                else Renderer.PauseGeneration();
                interpolationStep = 0;
                Requeue(packet);
                return false;
            }
            lastCaptureWidth = packet.Width;
            lastCaptureHeight = packet.Height;
            lastCapturePeriod = packet.Duration;
            Renderer.MotionQuality = host.MotionQuality;
            Renderer.MediumFlowHeight = host.MediumFlowHeight;
            Renderer.UseRife = previousMode is FrameGenerationMode.Rife2x or FrameGenerationMode.Rife3x;
            Renderer.UseDlssGeneration = FrameGenerationPolicy.UsesDlss(previousMode);
            Renderer.UseVfg = FrameGenerationPolicy.UsesVfg(previousMode);
            Renderer.LiteGeneration = host.LiteGeneration;
            Renderer.Repair = host.Repair;
            long span = packet.Time - Renderer.CachedFrame.Time;
            bool checkPan = previousMode is FrameGenerationMode.Auto or FrameGenerationMode.Adaptive2x
                or FrameGenerationMode.Adaptive3x or FrameGenerationMode.Adaptive4x;
            if (!Renderer.PrepareInterpolation(packet, contentFramePeriod, duplicates != DuplicateMode.Off, checkPan,
                forceHalfRate: duplicates == DuplicateMode.HalfRate))
            {
                Volatile.Write(ref host.frameGenerationActive, false);
                SetFrameGenerationStatus(Renderer.FrameGenerationFailure ?? "Unavailable");
                Requeue(packet);
                return false;
            }
            if (Renderer.FrameWasDuplicate) Interlocked.Increment(ref host.skippedCaptureDuplicates);
            else if (Renderer.VerifiedPan != default) Interlocked.Increment(ref host.VerifiedPanPairs);

            smoothHalfRate = FrameGenerationPolicy.IsSmooth(previousMode) &&
                FrameGenerationPolicy.Is60Hz(packet.Duration) && Math.Abs(contentFramePeriod - 2 * packet.Duration) <= 5_000;
            extraSmoothPhase = smoothHalfRate && Renderer.HasInterpolationPair && Renderer.CanGenerateMidpoint
                && FrameGenerationPolicy.PromoteSmoothPair(packet.Duration, contentFramePeriod, span);
            string content = smoothHalfRate ? "Smooth · " : duplicates == DuplicateMode.HalfRate &&
                FrameGenerationPolicy.Is60Hz(packet.Duration) ? "30 FPS game · " : "";
            string detail = Renderer.FrameGenerationDetail;
            if (Renderer.UseVfg)
                detail = Renderer.VfgFailure != null ? $"{Renderer.VfgFailure} · {detail}"
                    : Renderer.VfgGenerated > 0 ? "NVIDIA VFG" : "VFG · preparing";
            if (Renderer.UseRife)
                detail = Renderer.RifeFailure != null ? $"{Renderer.RifeFailure} · {detail}"
                    : Renderer.RifeEvaluations > 0 ? "RIFE · DirectML" : "RIFE · preparing";
            if (Renderer.UseDlssGeneration)
                detail = Renderer.DlssGenerationFailure != null ? $"{Renderer.DlssGenerationFailure} · {detail}"
                    : Renderer.DlssGenerated > 0 ? "NVIDIA DLSS-G" : "DLSS-G · preparing";
            // Timing and model selection still run for every pair. Only build
            // a new display string when one of the visible values changes.
            int limit = limitedMultiplier != 0 ? selectedMultiplier : 0;
            var key = (content, multiplier, limit, contentFramePeriod, detail);
            if (statusText == null || statusKey != key)
            {
                string reason = limit == 0 ? "" : $"{limit}× limited by presentation · ";
                statusText = $"{content}{multiplier}× · {reason}{10_000_000.0 / contentFramePeriod:0}→{10_000_000.0 * multiplier / contentFramePeriod:0} fps · {detail}";
                statusKey = key;
                host.generationStatusFormats++;
            }
            SetFrameGenerationStatus(statusText);
            Volatile.Write(ref host.frameGenerationActive, true);
            return true;
        }

        void StartCadence(long epoch)
        {
            cadenceEpoch = epoch;
            cadencePhase = 1;
            cadenceScheduledPeriod = contentFramePeriod;
            cadenceDue = FrameGenerationPolicy.PhaseTime(cadenceEpoch, contentFramePeriod, cadencePhase, multiplier);
        }
        void AdvanceCadence(int phases)
        {
            int position = cadencePhase - 1 + phases;
            cadenceEpoch += (position / multiplier) * contentFramePeriod;
            cadencePhase = position % multiplier + 1;
            cadenceDue = FrameGenerationPolicy.PhaseTime(cadenceEpoch, contentFramePeriod, cadencePhase, multiplier);
        }
        void AlignPair()
        {
            long measuredLead = FrameGenerationPolicy.CadenceLead(contentFramePeriod, multiplier, Renderer.FrameAnalysisMs);
            cadenceLead = measuredLead >= cadenceLead ? measuredLead : cadenceLead + (measuredLead - cadenceLead) / 4;
            long interval = contentFramePeriod / multiplier;
            long arrival = consumedArrival;
            if (consumedDeadline > 0 && host.SmoothSourcePacing && host.SteadyFullscreenPacing && !entryAnimating
                && contentFramePeriod == lastCapturePeriod && FullscreenSourceCadence.RefreshInterval(contentFramePeriod, refreshHz) != 0)
                arrival = consumedDeadline;
            long desired = arrival + cadenceLead;
            // A normal 30-in-60 pair reserves one transport tick. A stretched
            // three-tick pair spends it on a second interpolation, on the same grid.
            if (smoothHalfRate && !extraSmoothPhase) desired += interval;
            if (cadenceScheduledPeriod != contentFramePeriod || Math.Abs(desired - cadenceDue) > interval / 2)
            {
                // Rejoin a changed cadence or a missed input boundary
                // while giving the last displayed frame a usable interval.
                long firstDue = Math.Max(desired, lastPresentedAt + interval * 3 / 4);
                StartCadence(firstDue - interval);
                return;
            }
            long correction = FrameGenerationPolicy.GameCadenceCorrection(desired, cadenceDue, contentFramePeriod);
            cadenceEpoch += correction;
            cadenceDue += correction;
        }
    }
}
