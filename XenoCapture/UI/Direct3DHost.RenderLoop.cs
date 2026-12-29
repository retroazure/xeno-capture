using System;
using System.Diagnostics;
using System.Threading;
using XenoCapture.Engine;

namespace XenoCapture.UI;

internal sealed partial class Direct3DHost
{
    sealed partial class RenderLoop
    {
        // The render thread owns the attached preview and its timing state.
        // The host supplies settings, the latest capture, and presentation callbacks.
        readonly Direct3DHost host;
        readonly nint window;

        D3DPreview? preview;
        FrameDeadlineWaiter? deadline;
        nint renderSignal;
        D3DPreview Renderer => preview!; // Draw paths run only with an attached preview.

        FrameGenerationMode previousMode = FrameGenerationMode.Off;
        DuplicateMode duplicates, previousDuplicates;
        int multiplier = 2;
        string? timingFailure;
        long viewportWaitLimit;
        double refreshHz;
        long refreshChecked;
        int lastCaptureWidth;
        int lastCaptureHeight;
        long lastCapturePeriod;
        long contentFramePeriod;
        long consumedArrival;
        long diagnosticLatchedAt;
        long consumedDeadline;
        bool consumedReplacement;
        long lastPresentedAt;

        bool entryAnimating;
        bool motionTimerUnavailable;
        long motionRedrawAt;
        long dockInterval;
        PresentedFrame lastMotionFrame;

        // Latch the rendering options together. A UI event during a draw
        // must never tear down the model supplying that draw's texture.
        readonly record struct Effects(PreviewUpscaler Upscaler, AiVideoSettings AiVideo,
            DlssSettings Dlss, MotionQuality MotionQuality, int MediumFlowHeight, bool LiteGeneration);
        Effects effects;
        bool haveEffects;

        readonly record struct CaptureSnapshot(bool Enabled, bool HasFrame, PixelLayout? Layout,
            long Duration, int Width, int Height);

        internal RenderLoop(Direct3DHost host, nint window)
        {
            this.host = host;
            this.window = window;
        }

        internal void Run()
        {
            Exception? error = null;
            bool notify = false;
            Apartment? apartment = null;
            MultimediaScheduling? scheduling = null;

            Interlocked.Increment(ref liveRenderers);
            try
            {
                scheduling = MultimediaScheduling.Enter("Playback");
                apartment = new Apartment();
                if (host.warmup == null)
                    preview = new D3DPreview(window, Volatile.Read(ref host.pixelWidth), Volatile.Read(ref host.pixelHeight));

                viewportWaitLimit = Clock.Now + 300_000;
                renderSignal = host.signal.SafeWaitHandle.DangerousGetHandle();
                RenderFrames();
            }
            catch (Exception ex)
            {
                error = ex;
                lock (host.gate) notify = !host.stopping;
            }
            finally
            {
                ClearSourceHistory();
                try { preview?.Dispose(); }
                catch (Exception ex)
                {
                    if (error == null)
                    {
                        error = ex;
                        lock (host.gate) notify = !host.stopping;
                    }
                }

                deadline?.Dispose();
                apartment?.Dispose();
                scheduling?.Dispose();
                Complete(error, notify);
            }
        }

        void Complete(Exception? error, bool notify)
        {
            lock (host.gate)
            {
                host.stopping = true;
                host.active = false;
                host.latest?.Dispose();
                host.latest = null;
                host.inactiveWaiter?.TrySetException(error ?? new ObjectDisposedException(nameof(Direct3DHost)));
                host.inactiveWaiter = null;
                host.signal.Dispose();
            }
            if (notify && error != null)
            {
                try { host.Failed?.Invoke(error); }
                catch { } // An observer cannot interrupt teardown.
            }
            Interlocked.Decrement(ref liveRenderers);
            host.completed.TrySetResult();
        }

        void RenderFrames()
        {
            while (TryReadCapture(out var capture))
            {
                var requested = host.FrameGeneration;
#if !XENO_RUST
                multiplier = FrameGenerationPolicy.Multiplier(requested);
                var prediction = new PredictionMode(FrameGenerationPolicy.PredictiveTarget(requested),
                    requested == FrameGenerationMode.RecoverGaps, requested == FrameGenerationMode.FrameWarp);
#endif
                duplicates = host.Duplicates;

                // A pending marker must cover the last GPU use. Finish it
                // before a layout change or docking redraw can use the context.
                var docking = Volatile.Read(ref host.fullscreenDock);
                if ((!capture.Enabled || docking != null) && preview?.SwitchPending == true &&
                    !preview.ReadyForEffectSwitch())
                {
                    host.signal.WaitOne(1);
                    continue;
                }
                if (!capture.Enabled)
                {
                    Suspend(requested);
                    continue;
                }
                if (docking != null)
                {
                    RenderFullscreenExit(docking);
                    continue;
                }
                // Captures wake the timer, but should not restart the animation
                // clock. The next display slot uses the freshest available image.
                if (entryAnimating && host.fullscreenExpansion != null && WaitForMotionRedraw()) continue;
                if (!EnsureRenderer(requested, capture)) continue;
                if (!ApplyEffects(requested)) continue;

                Renderer.LoadVideoEffectsInBackground = true;
                Renderer.AiVideo = ActiveAiSettings();
                PublishAiStatus();

#if XENO_RUST
                var plan = RustCore.xeno_playback(requested, host.SmoothSourcePacing ? 1 : 0,
                    host.SteadyFullscreenPacing ? 1 : 0, host.isFullscreen ? 1 : 0, entryAnimating ? 1 : 0,
                    capture.HasFrame || Renderer.HasInterpolationFrame ? 1 : 0);
                multiplier = plan.Multiplier;
                var prediction = new PredictionMode(plan.Target, plan.Recovery != 0, plan.Warp != 0);
                bool paceSource = plan.Pace != 0, steadySource = plan.Steady != 0;
                if (plan.Refresh != 0) UpdateRefreshRate();
#else
                bool paceSource = (requested == FrameGenerationMode.Off || prediction.RecoveringGaps) && host.SmoothSourcePacing;
                bool steadySource = host.isFullscreen && paceSource && host.SteadyFullscreenPacing && !entryAnimating;
                if ((multiplier > 1 || prediction.Requested || paceSource) && (capture.HasFrame || Renderer.HasInterpolationFrame))
                    UpdateRefreshRate();
#endif

                bool generating = SelectInterpolation(requested, capture);
                int activeMultiplier = generating ? multiplier : 0;
                if (host.EffectiveFrameGenerationMultiplier != activeMultiplier)
                    Volatile.Write(ref host.effectiveFrameGenerationMultiplier, activeMultiplier);

                if (generating) RenderInterpolation(requested, capture.HasFrame);
                else
                {
                    if (multiplier > 1 && Renderer.GenerationCoolingDown && host.SmoothSourcePacing)
                    {
                        paceSource = true;
                        steadySource = host.isFullscreen && host.SteadyFullscreenPacing && !entryAnimating;
                    }
                    RenderSource(requested, capture, prediction, paceSource, steadySource);
                }
            }
        }

        bool ApplyEffects(FrameGenerationMode requested)
        {
            var next = new Effects(host.Upscaler, host.AiVideo, host.Dlss, host.MotionQuality,
                host.MediumFlowHeight, host.LiteGeneration);
            bool providerChanged = previousMode != requested || previousDuplicates != duplicates;
            bool settingsChanged = haveEffects && next != effects;
            bool retry = host.retryVfx;
            if (Renderer.SwitchPending || (haveEffects && (providerChanged || settingsChanged || retry)))
            {
                if (!Renderer.ReadyForEffectSwitch())
                {
                    // Coalesce rapid selections. Keep the last presentation and
                    // leave the newest capture replaceable while the GPU drains.
                    host.signal.WaitOne(1);
                    return false;
                }
            }
            effects = next;
            haveEffects = true;
            UpdateFrameGenerationMode(requested);
            if (retry)
            {
                host.retryVfx = false;
                Renderer.RetryVideoEffects();
            }
            if ((providerChanged || settingsChanged || retry) && Renderer.HasInterpolationFrame)
                Renderer.DiscardInterpolationPair();
            if (!providerChanged && (settingsChanged || retry)) ResetFrameSchedule(requested);
            return true;
        }

        bool TryReadCapture(out CaptureSnapshot capture)
        {
            lock (host.gate)
            {
                if (host.stopping)
                {
                    capture = default;
                    return false;
                }
                bool enabled = host.active;
                if (enabled && host.animateNextEntry)
                {
                    entryAnimating = true;
                    motionRedrawAt = 0;
                    host.animateNextEntry = false;
                }
                var frame = host.latest;
                capture = new(enabled, enabled && frame != null, frame?.Layout, frame?.Duration ?? lastCapturePeriod,
                    frame?.Width ?? lastCaptureWidth, frame?.Height ?? lastCaptureHeight);
                return true;
            }
        }

        void Suspend(FrameGenerationMode requested)
        {
            if (host.warmup == null)
            {
                Renderer.SuspendEnhancements();
                haveEffects = false;
                PublishAiStatus();
            }
            else
            {
                // Keep the swap chain attached during the layout change.
                if (host.inactiveWaiter != null) preview?.ResetForLayout(requested);
                entryAnimating = false;
                motionRedrawAt = 0;
                refreshChecked = 0;
            }

            ResetFrameSchedule(requested);
            lock (host.gate)
            {
                host.inactiveWaiter?.TrySetResult();
                host.inactiveWaiter = null;
            }
            WaitForWork();
        }

        void WaitForWork()
        {
            // A timer or DXGI wait can consume the auto-reset notification
            // before an idle branch runs. Stop is a persistent condition.
            lock (host.gate) { if (host.stopping) return; }
            host.signal.WaitOne();
        }

        void ResetFrameSchedule(FrameGenerationMode requested)
        {
            timingFailure = null;
            previousMode = requested;
            deliveryBudget = default;
            previousDuplicates = duplicates;
            ClearSourceHistory();
            cadenceDue = 0;
            interpolationStep = 0;
            cadenceScheduledPeriod = 0;
            firstVfgDraw = 0;
#if XENO_RUST
            pressure = default;
            lateSlotDebt = 0;
            ResetDeliveryRecovery();
#endif
            generatedTiming = default;
            consumedDeadline = 0;
            highRateCadence = default;
            limitedMultiplier = 0;
            extraSmoothPhase = false;
            Volatile.Write(ref host.frameGenerationActive, false);
            predictionDue = 0;
            predictionShown = false;
            lastWarpAt = 0;
            sourcePacing = default;
            steadyCadence = default;
            sourceTiming = default;
        }

        void UpdateFrameGenerationMode(FrameGenerationMode requested)
        {
            if (requested == previousMode && duplicates == previousDuplicates) return;

            // VFG changes the multiplier on the next pair. Retain the registered
            // CUDA textures and models when only the phase count changes.
            bool keepVfg = FrameGenerationPolicy.UsesVfg(requested) && FrameGenerationPolicy.UsesVfg(previousMode)
                && duplicates == previousDuplicates && Renderer.VfgFailure == null;
            if (!keepVfg && (Renderer.HasInterpolationFrame || requested != previousMode))
                Renderer.ResetInterpolation();
            if (keepVfg) Renderer.ResetGenerationBudget();
            ResetFrameSchedule(requested);
        }

        void UpdateRefreshRate()
        {
            if (Clock.Now - refreshChecked <= 10_000_000 && refreshChecked != 0) return;

            double currentRefresh = host.DiagnosticRefreshRate > 0 ? host.DiagnosticRefreshRate : DisplayTiming.RefreshRate(window);
            if (refreshHz != currentRefresh)
            {
                generatedTiming = default;
                consumedDeadline = 0;
                sourcePacing = default;
                steadyCadence = default;
                sourceTiming = default;
            }
            refreshHz = currentRefresh;
            refreshChecked = Clock.Now;
        }

        bool EnsureRenderer(FrameGenerationMode requested, in CaptureSnapshot capture)
        {
            if (preview != null) return true;

            // Auto sizes inference to the fullscreen viewport. Avoid
            // presenting at a transient size immediately before DXGI resize.
            if (host.isFullscreen && host.AiVideo is { Enabled: true, OutputHeight: 0 }
                && !(requested == FrameGenerationMode.Off && capture.Layout != PixelLayout.Bgr32 && host.FullscreenViewportReady()))
            {
                long readyAt = Math.Min(viewportWaitLimit, Volatile.Read(ref host.viewportChangedAt) + 120_000);
                if (Clock.Now < readyAt)
                {
                    try
                    {
                        deadline ??= new FrameDeadlineWaiter(host.signal);
                        deadline.WaitUntil(readyAt);
                        return false;
                    }
                    catch (System.ComponentModel.Win32Exception) { viewportWaitLimit = 0; }
                }
            }

            var retained = host.warmup?.Take();
            if (retained == null && !capture.HasFrame)
            {
                PublishIdleAiStatus();
                WaitForWork();
                return false;
            }

            int width = Volatile.Read(ref host.pixelWidth);
            int height = Volatile.Read(ref host.pixelHeight);
            if (retained == null) preview = new D3DPreview(window, width, height);
            else
            {
                preview = retained;
                retained.AttachWindow(window, width, height);
            }
            return true;
        }

        bool IsActive()
        {
            lock (host.gate) return !host.stopping && host.active;
        }

        bool WaitForFrameSlot(long expires = 0, long endpointDeadline = 0)
        {
            bool endpoint = expires == 0 && endpointDeadline > 0;
            long deadlineAt = endpoint ? endpointDeadline : expires;
            uint timeoutMs = deadlineAt == 0 ? 20u : (uint)Math.Clamp((deadlineAt - Clock.Now + 9_999) / 10_000, 0, 20);
            var result = Renderer.WaitForFrameSlot(renderSignal, timeoutMs, endpoint);
            if (expires == 0 && result is FrameSlotWait.TimedOut or FrameSlotWait.NonblockingProbe)
                Interlocked.Increment(ref host.frameWaitTimeouts);
            return result is FrameSlotWait.Ready or FrameSlotWait.NonblockingProbe;
        }
        Packet? TakeLatestFrame()
        {
            lock (host.gate)
            {
                if (host.stopping || !host.active) return null;
                var packet = host.latest;
                consumedArrival = host.latestArrival;
                if (packet != null && host.DiagnosticSubmission != null) diagnosticLatchedAt = Clock.Now;
                consumedDeadline = host.latestDeadline;
                consumedReplacement = host.replacedPendingFrame;
                host.latest = null;
                return packet;
            }
        }

        Packet? RefreshAfterAiStartup(long previousCreations, long duration)
        {
            if (!effects.AiVideo.Enabled || Renderer.VsrFeatureCreations == previousCreations || Renderer.LastUploadDrawMs <= Math.Max(5, duration / 5000.0))
                return null;
            lock (host.gate) { if (host.stopping || !host.active || host.latest == null) return null; }
            Renderer.CompleteAiWork();
            return TakeLatestFrame();
        }

        void Requeue(Packet packet)
        {
            lock (host.gate)
            {
                if (host.stopping || !host.active) return;
                if (host.latest == null)
                {
                    host.latest = packet.Retain();
                    host.latestArrival = consumedArrival;
                    host.latestDeadline = consumedDeadline;
                    host.replacedPendingFrame = false;
                }
                host.signal.Set();
            }
        }

        AiVideoSettings ActiveAiSettings()
        {
            var requested = effects.AiVideo;
#if XENO_RUST
            if (realtimeAi != null && highRateSettings.Ai == requested) return realtimeAi;
#endif
            return requested;
        }

        void PrepareDraw(bool updateAi = true)
        {
            Renderer.EffectStrength = host.EffectStrength;
            Renderer.RestoreAreas = (host.RestoreHud ? host.Repair & FrameRepair.FixedAreas : FrameRepair.None)
                | (host.ProtectHudText ? FrameRepair.Text : FrameRepair.None);
            Renderer.DisablePhaseQueueForDiagnostics = host.DiagnosticSerialPhases;
            Renderer.Dlss = effects.Dlss;
            if (updateAi) Renderer.AiVideo = ActiveAiSettings();
            int width = Volatile.Read(ref host.pixelWidth), height = Volatile.Read(ref host.pixelHeight);
            Renderer.Resize(width, height);
            Renderer.EdgeSmoothing = host.EdgeSmoothing;
            Renderer.RetainFullscreenOutput = host.isFullscreen;
            if (entryAnimating)
            {
                long started = host.FullscreenEntryStarted;
                Renderer.PresentationScale = FullscreenMotion.Scale(started == 0 ? 0 : Clock.Now - started);
                Renderer.PresentationBounds = host.fullscreenExpansion?.Clip(width, height, Renderer.PresentationScale);
            }
        }
        bool Present(PresentedFrame frame, bool restoreSource = false, bool docking = false)
        {
            var measure = host.DiagnosticSubmission;
            long submitting = measure == null ? 0 : Clock.Now;
            bool accepted = Renderer.Present(allowBlocking: !docking && (frame.Kind == PresentationKind.Source || restoreSource),
                syncInterval: !docking && host.SmoothSourcePacing ? 1u : 0u);
            host.LastSubmissionMs = Renderer.LastUploadDrawMs;
            Volatile.Write(ref host.enhancedUpscalingActive, Renderer.UsedEnhancedUpscaling);
            Volatile.Write(ref host.rtxVideoRequested, Renderer.RtxVideoRequested);
            Volatile.Write(ref host.upscalingFallbackReason, Renderer.UpscalingFallbackReason);
            PublishAiStatus();
            if (!accepted) return false;
            lastPresentedAt = Clock.Now;
            measure?.Invoke(frame.Kind, consumedArrival, diagnosticLatchedAt, submitting, lastPresentedAt);
#if XENO_RUST
            if (limitedMultiplier != 0 && !entryAnimating && !docking && host.FrameGenerationActive)
                RustCore.xeno_delivery(ref pressure, lastPresentedAt, contentFramePeriod, limitedMultiplier,
                    frame.Kind == PresentationKind.Repeated || consumedReplacement ? 1 : 0);
#endif
            // Startup and the Auto-size handoff are not sustained throughput.
            // Observe the active scaler before choosing a lower multiplier.
            if (Renderer.DlssPreparing) highRateCadence = default;
            else if (!docking && !entryAnimating && host.FrameGenerationActive && MonitorRate(multiplier, contentFramePeriod)
                && (!Renderer.UseVfg || Renderer.VfgGenerated > 0 || Renderer.VfgFailure != null)
                && (!Renderer.UseDlssGeneration || Renderer.DlssGenerated > 0 || Renderer.DlssGenerationFailure != null))
                highRateCadence.Observe(lastPresentedAt, contentFramePeriod, multiplier);
            if (frame.Kind != PresentationKind.Repeated) lastMotionFrame = frame;
            if (entryAnimating)
            {
                host.StartFullscreenEntry(lastPresentedAt);
                if (host.fullscreenExpansion is { } expansion)
                {
                    if (motionRedrawAt == 0)
                    {
                        UpdateRefreshRate();
                        motionRedrawAt = lastPresentedAt;
                    }
                    long interval = MotionInterval(refreshHz);
                    motionRedrawAt += interval;
                    // Skip missed slots without adding a full extra wait after a slow GPU draw.
                    if (motionRedrawAt < lastPresentedAt) motionRedrawAt = lastPresentedAt;
                    expansion.PresentedScale = Renderer.PresentationScale;
                    expansion.NotifyFrame?.Invoke();
                }
                else motionRedrawAt = lastPresentedAt + EntryRedrawInterval;
                entryAnimating = Renderer.PresentationScale < 1;
            }
            if (frame.Kind is PresentationKind.Interpolated or PresentationKind.Predicted)
                Interlocked.Increment(ref host.generatedPresentations);
            if (frame.Kind == PresentationKind.Repeated) Interlocked.Increment(ref host.repeatedPresentations);
            host.FramePresented?.Invoke(frame);
            if (docking) return true;
            var displayObserver = host.DiagnosticDisplayFrame;
            bool trackGrid = host.FrameGenerationActive && !entryAnimating && host.SmoothSourcePacing && refreshHz > 1;
            bool trackSource = !trackGrid && consumedDeadline > 0 && !entryAnimating && host.SteadyFullscreenPacing;
            if (!trackSource) sourceTiming = default;
            if ((trackGrid || trackSource || displayObserver != null) && Renderer.TryGetDisplayFrame(out var timing))
            {
                long sync = (long)(timing.SyncQpcTime * (10_000_000.0 / Stopwatch.Frequency));
                if (trackGrid) generatedTiming.Observe(timing.SyncRefreshCount, sync, refreshHz);
                if (trackSource) sourceTiming.Observe(timing.SyncRefreshCount, sync, refreshHz);
                displayObserver?.Invoke(timing.PresentCount, timing.PresentRefreshCount);
            }
            return true;
        }
        void PublishAiStatus()
        {
            Volatile.Write(ref host.dlssActive, Renderer.DlssActive);
            Volatile.Write(ref host.dlssStatus, Renderer.DlssStatus);
            Volatile.Write(ref host.dlssFallbackReason, Renderer.DlssFallbackReason);
            Volatile.Write(ref host.vsrFeatureCreations, Renderer.VsrFeatureCreations);
            Volatile.Write(ref host.vfgSessionCreations, Renderer.VfgSessionCreations);
            Volatile.Write(ref host.completedSwitches, Renderer.CompletedSwitches);
            Volatile.Write(ref host.aiVideoActive, Renderer.AiVideoActive);
            Volatile.Write(ref host.aiVideoStatus, Renderer.AiVideoStatus);
            Volatile.Write(ref host.aiVideoFallbackReason, Renderer.AiVideoFallbackReason);
        }
        void PublishIdleAiStatus()
        {
            Volatile.Write(ref host.dlssActive, false);
            Volatile.Write(ref host.dlssStatus, "Off");
            Volatile.Write(ref host.dlssFallbackReason, null);
            Volatile.Write(ref host.aiVideoActive, false);
            Volatile.Write(ref host.aiVideoFallbackReason, null);
            Volatile.Write(ref host.aiVideoStatus, host.AiVideo.Enabled ? "AI Video SR · waiting for video" : "Off");
        }

        void SetFrameGenerationStatus(string text)
        {
            if (host.FrameGenerationStatus != text)
                Volatile.Write(ref host.frameGenerationStatus, text);
        }

        long GetContentPeriod(long capturePeriod) => duplicates switch
        {
            DuplicateMode.Automatic => host.cadence.Period(capturePeriod),
            DuplicateMode.HalfRate => FrameGenerationPolicy.Content30Period(capturePeriod),
            _ => capturePeriod
        };

        bool IsCurrentMode(FrameGenerationMode requested) =>
            host.FrameGeneration == requested && host.Duplicates == duplicates;

        static long MotionInterval(double rate) =>
            rate > 1 ? (long)Math.Round(10_000_000 / Math.Clamp(rate, 30, 240)) : EntryRedrawInterval;

        void RenderFullscreenExit(FullscreenDockMotion docking)
        {
            long presentedAt = docking.PresentedAt;
            // A second F11 can arrive before the first fullscreen draw.
            // Return immediately if there is no image to animate.
            if (preview?.CanRedrawFullscreenMotion != true)
            {
                docking.Finished.TrySetResult();
                WaitForWork();
                return;
            }
            if (presentedAt != 0 && docking.Sample(presentedAt).Complete)
            {
                WaitForWork();
                return;
            }
            if (WaitForMotionRedraw() || !WaitForFrameSlot() || !IsActive()) return;

            if (presentedAt == 0)
            {
                entryAnimating = false;
                dockInterval = MotionInterval(DisplayTiming.RefreshRate(window));
                // Docking uses physical pixels. Size once from the canvas and
                // ignore intermediate WPF layout or DPI changes while it moves.
                Renderer.Resize(docking.CanvasSize.Width, docking.CanvasSize.Height);
            }
            // Keep the first pose continuous with fullscreen. Between new
            // captures, move the last prepared image at the display rate.
            using var next = presentedAt == 0 ? null : TakeLatestFrame();
            long drawAt = Clock.Now;
            long sampleTime = docking.NextPose(drawAt, dockInterval);
            var clip = docking.Sample(sampleTime).Clip;
            if (next != null) Renderer.Draw(next, host.Sharpness, effects.Upscaler, dock: clip);
            else Renderer.RedrawFullscreenMotion(clip);
            var frame = next == null ? lastMotionFrame with { Kind = PresentationKind.Repeated }
                : new PresentedFrame(next.Time, next.Duration);
            if (Present(frame, docking: true))
                docking.Presented(presentedAt == 0 ? lastPresentedAt : sampleTime);

            // The desktop compositor can run at a different frequency than
            // the selected display. Keep a steady clock and skip missed slots.
            if (presentedAt == 0) motionRedrawAt = drawAt;
            motionRedrawAt += dockInterval;
            if (motionRedrawAt <= drawAt) motionRedrawAt = drawAt + dockInterval;
        }

        bool WaitForMotionRedraw()
        {
            long remaining = motionRedrawAt - Clock.Now;
            if (remaining <= 0) return false;
            if (!motionTimerUnavailable)
            {
                try
                {
                    deadline ??= new FrameDeadlineWaiter(host.signal);
                    deadline.WaitUntil(motionRedrawAt);
                    return true;
                }
                catch (System.ComponentModel.Win32Exception) { motionTimerUnavailable = true; }
            }
            host.signal.WaitOne((int)((remaining + 9_999) / 10_000));
            return true;
        }
    }
}
