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
        long lastInterpolationInputAt;
#if XENO_RUST
        RustCore.Timeline timeline = new() { Lead = 15_000 };
        RustCore.Pressure pressure;
        int lateSlotDebt;
        uint missedPairs;
        bool mediumVfg;
        AiVideoSettings? realtimeAi;
        long monitoredPair;
        void ResetDeliveryRecovery()
        {
            mediumVfg = false;
            realtimeAi = null;
            missedPairs = 0;
            monitoredPair = 0;
        }

        bool RecoverDelivery(bool losing)
        {
            bool high = Renderer.UseVfg && !mediumVfg && effects.MotionQuality == MotionQuality.High;
            var ai = effects.AiVideo;
            bool heavy = realtimeAi == null && ai.Enabled && Renderer.AiVideoActive && ai.Model == VideoModel.HighBitrate &&
                ai.Quality > 1 && !ai.DoubleSr;
            int delivered = monitoredPair == 0 ? -1 : lastGeneratedPair == monitoredPair ? 1 : 0;
            monitoredPair = 0;
            if (!high && !heavy) return false;
            // Adjust only between pairs. Preserve the selected resolution,
            // model preferences and multiplier for the next configuration.
            switch (RustCore.xeno_recover_delivery(ref missedPairs, delivered, losing ? 1 : 0, high ? 1 : 0, heavy ? 1 : 0))
            {
                case RustCore.Recovery.MediumVfg:
                    mediumVfg = true;
                    break;
                case RustCore.Recovery.LighterSr:
                    Renderer.AiVideo = realtimeAi = ai with { Quality = Math.Min(2, ai.Quality - 1) };
                    break;
                default: return false;
            }
            highRateCadence = default;
            deliveryBudget = default;
            pressure = default;
            lateSlotDebt = 0;
            return true;
        }
        long cadenceDue { get => timeline.Due; set => timeline.Due = value; }
        long cadenceScheduledPeriod { get => timeline.Period; set => timeline.Period = value; }
        long cadenceLead { get => timeline.Lead; set => timeline.Lead = value; }
#else
        long cadenceEpoch;
        long cadenceDue;
        long cadenceScheduledPeriod;
        long cadenceLead = 15_000;
        int cadencePhase;
#endif
        long firstVfgDraw;
        long lastGeneratedPair;
        int interpolationStep;
        bool smoothHalfRate;
        bool extraSmoothPhase;
        (string Content, int Rate, int Limit, long Period, string Detail, bool AdaptiveSr) statusKey;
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
            var settings = (refreshHz, candidatePeriod, effects.Upscaler, effects.AiVideo, effects.MotionQuality, host.SmoothSourcePacing, effects.Dlss, effects.LiteGeneration, effects.MediumFlowHeight);
#if XENO_RUST
            if (settings != highRateSettings)
            {
                ResetDeliveryRecovery();
                Renderer.AiVideo = effects.AiVideo;
                Renderer.ResetGenerationBudget();
            }
#endif
            if (Renderer.GenerationCoolingDown)
            {
                // Retain provider resources but skip comparison, readback and
                // generation until the next trial. Resume with two fresh inputs.
                if (Renderer.HasInterpolationFrame) Renderer.DiscardInterpolationPair();
                deliveryBudget = default;
                highRateCadence = default;
                generatedTiming = default;
                cadenceScheduledPeriod = 0;
                SetFrameGenerationStatus("Missed frame deadlines · retrying generation");
                return false;
            }
#if XENO_RUST
            var selection = RustCore.xeno_select(requested, candidatePeriod, refreshHz, capture.Width, capture.Height,
                timingFailure == null && Renderer.FrameGenerationFailure == null ? 1 : 0,
                settings != highRateSettings ? 1 : 0, highRateCadence.NeedsLowerMultiplier ? 1 : 0);
            multiplier = selectedMultiplier = selection.Factor;
            bool generating = selection.Active != 0;
            bool reduce = selection.Reduce != 0;
            if (selection.Reset != 0)
#else
            if (requested is FrameGenerationMode.Auto or FrameGenerationMode.VfgAuto)
                multiplier = Math.Max(2, FrameGenerationPolicy.FitDisplay(candidatePeriod, refreshHz));
            selectedMultiplier = multiplier;
            bool generating = timingFailure == null && Renderer.FrameGenerationFailure == null
                && FrameGenerationPolicy.CanGenerate(candidatePeriod, refreshHz, capture.Width, capture.Height, multiplier);
            bool reduce = highRateCadence.NeedsLowerMultiplier;
            if (settings != highRateSettings || !generating)
#endif
            {
                highRateCadence = default;
                deliveryBudget = default;
                if (limitedMultiplier != 0 || refreshHz != highRateSettings.Refresh)
                    cadenceScheduledPeriod = 0;
                limitedMultiplier = 0;
                highRateSettings = settings;
#if XENO_RUST
                pressure = default;
                lateSlotDebt = 0;
#endif
            }
            else if (reduce) ReduceMultiplier(candidatePeriod);
#if XENO_RUST
            else if (limitedMultiplier != 0 && capture.HasFrame && RustCore.xeno_retry(ref pressure) != 0)
            {
                limitedMultiplier = 0;
                highRateCadence = default;
                deliveryBudget = default;
                cadenceScheduledPeriod = 0;
            }
#endif
            if (generating && limitedMultiplier != 0) multiplier = limitedMultiplier;
            if (!generating) SetFrameGenerationStatus(InterpolationStatus(capture));
            return generating;
        }

        void ReduceMultiplier(long period)
        {
            int current = limitedMultiplier != 0 ? limitedMultiplier : multiplier;
#if XENO_RUST
            limitedMultiplier = RustCore.xeno_limit(ref pressure, current, period, refreshHz, FrameGenerationPolicy.UsesDlss(previousMode) ? 1 : 0,
                host.isFullscreen && host.SmoothSourcePacing ? 1 : 0, highRateCadence.NeedsLowerMultiplier ? 1 : 0);
#else
            limitedMultiplier = current == 3 ? 2 : current > 4
                ? Math.Max(2, FrameGenerationPolicy.FitDisplay(period, refreshHz,
                    FrameGenerationPolicy.UsesDlss(previousMode) ? 4 : current - 1))
                : FrameGenerationPolicy.HighRateFallbackMultiplier(period, refreshHz, host.isFullscreen && host.SmoothSourcePacing);
#endif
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
                WaitForWork();
                return;
            }
            // The flip chain already holds this source. Leave the slot free for
            // the next pair, including on irregular USB delivery with VFG.
            // Capture, settings and shutdown signal this wait immediately.
            bool preparing = Renderer.SourceEffectsPreparing;
            bool holdSource = host.isFullscreen && host.SmoothSourcePacing &&
                (host.SteadyFullscreenPacing || (Renderer.UseVfg && Renderer.VfgGenerated > 0));
#if XENO_RUST
            // A source already in the flip chain remains visible during a
            // late USB tick. Redrawing it spends another AI pass for no gain.
            holdSource |= host.isFullscreen && (Renderer.AiVideo.Enabled ||
                (Renderer.UseVfg && Renderer.VfgGenerated > 0) || (host.SmoothSourcePacing && selectedMultiplier == 4));
            // A replacement SR model can finish on the next input. Keep
            // polling first-time startup when there is no active fallback.
            if (realtimeAi != null) preparing = false;
#endif
            if (!pending && interpolationStep == 0 && !entryAnimating &&
                (Renderer.PairWarpActive || holdSource) &&
                !preparing &&
                lastMotionFrame.Kind == PresentationKind.Source && lastMotionFrame.Time == Renderer.CachedFrame.Time)
            {
                host.signal.WaitOne(20);
                return;
            }
            if (cadenceScheduledPeriod != contentFramePeriod) StartCadence(Clock.Now);
            // Submit the GPU work just ahead of the presentation
            // deadline, so its variable cost does not shift the phase.
            long interval = contentFramePeriod / multiplier;
#if XENO_RUST
            bool aligned = host.SmoothSourcePacing && !entryAnimating;
            int sync = !aligned ? 0 : host.isFullscreen ? 2 : 1;
            bool verified = sync == 2 && Renderer.UseVfg && Renderer.VerifiedPan != default;
            bool waitSource = interpolationStep == 0 && !entryAnimating && Renderer.HasInterpolationPair && !smoothHalfRate;
            int vfg = !Renderer.UseVfg ? 0 : lateSlotDebt >= 4 ? 2 : 1;
            var slot = RustCore.xeno_slot(generatedTiming, new(cadenceDue, lastPresentedAt, interval,
                (long)(Renderer.LastUploadDrawMs * 10_000), firstVfgDraw, refreshHz, interpolationStep, multiplier,
                sync, vfg, verified ? 1 : 0, waitSource ? 1 : 0));
            long release = slot.Release, renderDue = slot.Prepare;
            long endpointDeadline = slot.EndpointDeadline;
#else
            const long endpointDeadline = 0;
            // The previous phase before VFG starts is a cheap source draw.
            // Use the last first-phase cost instead. Preparation can start
            // sooner, but the presentation deadline never moves.
            long draw = interpolationStep == 1 && Renderer.UseVfg && firstVfgDraw > 0
                ? firstVfgDraw : (long)(Renderer.LastUploadDrawMs * 10_000);
            long lead = interpolationStep == 0 ? 0 : Math.Clamp(draw + 2_500, 2_500, Math.Min(15_000, interval / 4));
            long release = host.SmoothSourcePacing && !entryAnimating
                ? generatedTiming.Release(cadenceDue, interval, refreshHz, lastPresentedAt) : cadenceDue;
            // A confirmed VFG pan has no motion readback. Queue the first
            // CUDA phase within its existing slot instead of estimating
            // readiness from a CPU draw that did not wait for the GPU.
            if (Renderer.UseVfg && Renderer.VerifiedPan != default && multiplier == 2 &&
                host.SmoothSourcePacing && host.isFullscreen && !entryAnimating &&
                Math.Abs(interval * refreshHz / 10_000_000 - 2) < .01)
            {
                if (interpolationStep == 1) lead = Math.Min(20_000, interval / 4);
                release = cadenceDue;
            }
            long renderDue = release - lead;
            // Don't consume a flip slot with a duplicate just before the next
            // capture arrives. The capture signal ends this wait immediately.
            if (interpolationStep == 0 && !entryAnimating && Renderer.HasInterpolationPair && !smoothHalfRate)
                renderDue = cadenceDue + Math.Min(15_000, interval / 4);
#endif
            // Only prepare a live intermediate. The clock below still owns
            // phase selection, expiry, cancellation and all Present calls.
            if (Renderer.UseVfg && host.isFullscreen && host.SmoothSourcePacing && !entryAnimating &&
                interpolationStep > 0 && interpolationStep < PairSteps && !smoothHalfRate &&
                !host.DiagnosticSerialPhases && Clock.Now < cadenceDue)
                Renderer.PrepareVfgPhase(interpolationStep, PairSteps);
            if (Clock.Now < renderDue)
            {
                deadline!.WaitUntil(renderDue);
                return;
            }
            // A generated image must never hold the source behind a 20 ms DXGI wait.
            long expires = interpolationStep > 0 && interpolationStep < PairSteps
                ? FrameGenerationPolicy.PhaseExpiry(cadenceDue, interval) : 0;
            if (!WaitForFrameSlot(expires, endpointDeadline))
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
#if XENO_RUST
            long vfgArrival = Renderer.UseVfg && Renderer.VfgGenerated > 0 && !entryAnimating && !smoothHalfRate
                ? consumedArrival : 0;
            var phase = RustCore.xeno_resolve_phase(ref timeline, slot, ref lateSlotDebt, now, vfgArrival,
                interpolationStep, PairSteps, multiplier);
            interpolationStep = phase.Step;
            if (phase.Action == RustCore.PhaseAction.Wait) return;
            release = phase.Release;
            if (phase.Action == RustCore.PhaseAction.Restart)
#else
            int missed = FrameGenerationPolicy.MissedPhases(now, cadenceDue, contentFramePeriod, multiplier);
            if (missed >= multiplier)
#endif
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
#if !XENO_RUST
            else if (missed > 0)
            {
                if (interpolationStep > 0) interpolationStep = Math.Min(PairSteps, interpolationStep + missed);
                AdvanceCadence(missed);
                if (now < cadenceDue) return;
                release = cadenceDue;
            }
#endif
            PrepareDraw();
            bool intermediate = interpolationStep > 0 && interpolationStep < PairSteps;
            long pair = Renderer.InterpolationPairRevision;
            PresentedFrame shown;
            if (intermediate)
            {
                shown = Renderer.RenderIntermediate(interpolationStep, PairSteps, host.Sharpness, effects.Upscaler);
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
                Renderer.RenderCachedFrame(host.Sharpness, effects.Upscaler, pairEndpoint: interpolationStep == PairSteps);
                shown = interpolationStep == PairSteps
                    ? Renderer.CachedFrame with { Warped = Renderer.PairWarpActive }
                    : Renderer.CachedFrame with { Kind = PresentationKind.Repeated };
            }
            while (Clock.Now < release && IsActive() && IsCurrentMode(requested))
#if XENO_RUST
                deadline!.WaitUntil(release, precise: true);
#else
                deadline!.WaitUntil(release);
#endif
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
                else if (endpointDeadline > 0 && !intermediate && Clock.Now < endpointDeadline)
                {
                    // Retry a busy endpoint only while it is still current.
                    // The next pass rechecks the mode, cancellation and source.
                    deadline!.WaitUntil(Math.Min(endpointDeadline, Clock.Now + 5_000));
                    return;
                }
            }
            interpolationStep = intermediate ? interpolationStep + 1 : 0;
            if (!intermediate) extraSmoothPhase = false;
            AdvanceCadence(1);
        }

        int PairSteps => extraSmoothPhase ? 3 : multiplier;

        void SkipIntermediate()
        {
#if XENO_RUST
            if (Renderer.UseVfg && !entryAnimating && !smoothHalfRate)
                lateSlotDebt = Math.Min(8, lateSlotDebt + 2);
#endif
            interpolationStep++;
            AdvanceCadence(1);
        }

        void PresentFirstInterpolationFrame(FrameGenerationMode requested, bool pending)
        {
            if (!pending)
            {
                WaitForWork();
                return;
            }
            if (!WaitForFrameSlot() || !IsActive() || !IsCurrentMode(requested)) return;
            using var first = TakeLatestFrame();
            if (first == null || !PrepareInterpolation(first)) return;

            PrepareDraw();
            long featureCreations = Renderer.VsrFeatureCreations;
            Renderer.RenderCachedFrame(host.Sharpness, effects.Upscaler);
            using var fresh = RefreshAfterAiStartup(featureCreations, contentFramePeriod);
            if (fresh != null && PrepareInterpolation(fresh)) Renderer.RenderCachedFrame(host.Sharpness, effects.Upscaler);
            Present(Renderer.CachedFrame);
            cadenceLead = FrameGenerationPolicy.CadenceLead(contentFramePeriod, multiplier, Renderer.FrameAnalysisMs);
            StartCadence(Math.Max(Clock.Now, consumedArrival + cadenceLead));
            interpolationStep = 0;
            lastInterpolationInputAt = Clock.Now;
        }

        bool LosingCaptures(long period)
        {
            bool measuring = !entryAnimating && Renderer.HasInterpolationFrame;
#if XENO_RUST
            measuring &= !Renderer.SourceEffectsPreparing && (!Renderer.UseVfg || Renderer.VfgGenerated > 0 || Renderer.VfgFailure != null);
            if (!measuring) deliveryBudget = default;
            bool active = measuring && period == contentFramePeriod && Renderer.UseVfg && Renderer.VfgGenerated > 0;
            if (RustCore.xeno_capture_pressure(ref pressure, active ? 1 : 0,
                consumedReplacement ? 1 : 0, lateSlotDebt) != 0) return true;
#endif
            return measuring && deliveryBudget.Overloaded(consumedReplacement, period, contentFramePeriod);
        }

        bool PrepareInterpolation(Packet packet)
        {
            contentFramePeriod = GetContentPeriod(packet.Duration);
            // A busy flip chain can lose captures even with cheap analysis.
            // Try the existing display-rate fallback before pausing generation.
            bool losing = LosingCaptures(packet.Duration);
#if XENO_RUST
            if (RecoverDelivery(losing)) losing = false;
#endif
            if (losing)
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
            Renderer.MotionQuality = effects.MotionQuality;
#if XENO_RUST
            if (mediumVfg) Renderer.MotionQuality = MotionQuality.Medium;
#endif
            Renderer.MediumFlowHeight = effects.MediumFlowHeight;
            Renderer.UseRife = previousMode is FrameGenerationMode.Rife2x or FrameGenerationMode.Rife3x;
            Renderer.UseDlssGeneration = FrameGenerationPolicy.UsesDlss(previousMode);
            Renderer.UseVfg = FrameGenerationPolicy.UsesVfg(previousMode);
            Renderer.LiteGeneration = effects.LiteGeneration;
            Renderer.Repair = host.Repair;
            long span = packet.Time - Renderer.CachedFrame.Time;
            bool checkPan = Renderer.UseVfg || previousMode is FrameGenerationMode.Auto or FrameGenerationMode.Adaptive2x
                or FrameGenerationMode.Adaptive3x or FrameGenerationMode.Adaptive4x;
            if (!Renderer.PrepareInterpolation(packet, contentFramePeriod, duplicates != DuplicateMode.Off, checkPan,
                forceHalfRate: duplicates == DuplicateMode.HalfRate, warpMultiplier: host.WarpWithGeneration ? multiplier : 0))
            {
                Volatile.Write(ref host.frameGenerationActive, false);
                SetFrameGenerationStatus(Renderer.FrameGenerationFailure ?? "Unavailable");
                Requeue(packet);
                return false;
            }
            if (Renderer.FrameWasDuplicate) Interlocked.Increment(ref host.skippedCaptureDuplicates);
            else if (Renderer.VerifiedPan != default) Interlocked.Increment(ref host.VerifiedPanPairs);
#if XENO_RUST
            if (lateSlotDebt >= 4 && Renderer.UseVfg && Renderer.VerifiedPan != default)
                Renderer.SubmitPendingDraw();
            if (!entryAnimating && !Renderer.SourceEffectsPreparing && Renderer.CanGenerateMidpoint &&
                (!Renderer.UseVfg || Renderer.VfgGenerated > 0) && !Renderer.FrameWasDuplicate)
                monitoredPair = Renderer.InterpolationPairRevision;
#endif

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
#if XENO_RUST
            if (mediumVfg && Renderer.VfgGenerated > 0) detail = "NVIDIA VFG · Medium for pacing";
            bool adaptiveSr = realtimeAi != null && Renderer.AiVideoActive;
#else
            const bool adaptiveSr = false;
#endif
            // Timing and model selection still run for every pair. Only build
            // a new display string when one of the visible values changes.
            int limit = limitedMultiplier != 0 ? selectedMultiplier : 0;
            var key = (content, multiplier, limit, contentFramePeriod, detail, adaptiveSr);
            if (statusText == null || statusKey != key)
            {
                string reason = limit == 0 ? "" : $"{limit}× limited by presentation · ";
                string scaler = adaptiveSr ? " · Adaptive SR quality" : "";
                statusText = $"{content}{multiplier}× · {reason}{10_000_000.0 / contentFramePeriod:0}→{10_000_000.0 * multiplier / contentFramePeriod:0} fps · {detail}{scaler}";
                statusKey = key;
                host.generationStatusFormats++;
            }
            SetFrameGenerationStatus(statusText);
            Volatile.Write(ref host.frameGenerationActive, true);
            return true;
        }

#if XENO_RUST
        void StartCadence(long epoch) => RustCore.xeno_start(ref timeline, epoch, contentFramePeriod, multiplier);
        void AdvanceCadence(int phases) => RustCore.xeno_advance(ref timeline, contentFramePeriod, multiplier, phases);
        void AlignPair()
        {
            long lead = FrameGenerationPolicy.CadenceLead(contentFramePeriod, multiplier, Renderer.FrameAnalysisMs);
            bool syncedPan = Renderer.UseVfg && Renderer.VerifiedPan != default &&
                host.isFullscreen && host.SmoothSourcePacing && !entryAnimating;
            bool steady = host.SmoothSourcePacing && host.SteadyFullscreenPacing && !entryAnimating &&
                contentFramePeriod == lastCapturePeriod;
            RustCore.xeno_align(ref timeline, new(consumedArrival, steady ? consumedDeadline : 0, lastPresentedAt,
                contentFramePeriod, lead, refreshHz, multiplier, smoothHalfRate && !extraSmoothPhase ? 1 : 0,
                syncedPan ? 1 : 0));
        }
#else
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
#endif
    }
}
