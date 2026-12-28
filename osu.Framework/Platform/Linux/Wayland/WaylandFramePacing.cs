// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Runtime.InteropServices;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Logging;
using osu.Framework.Platform.Linux.Native;
using osu.Framework.Timing;

namespace osu.Framework.Platform.Linux.Wayland
{
    /// <summary>
    /// Paces the draw thread with a <see cref="FramePacer"/>, using the compositor's presentation feedback.
    /// </summary>
    internal sealed unsafe class WaylandFramePacing : IDisposable
    {
        private const int clock_monotonic = 1;
        private const int timer_abstime = 1;
        private const int eintr = 4;

        /// <summary>
        /// How often the pacing state is written to the performance log.
        /// </summary>
        private const long log_interval = 1_000_000_000;

        [DllImport("libc")]
        private static extern int clock_gettime(int clockId, UnixNativeSleep.TimeSpec* time);

        [DllImport("libc")]
        private static extern int clock_nanosleep(int clockId, int flags, UnixNativeSleep.TimeSpec* request, UnixNativeSleep.TimeSpec* remain);

        private readonly WaylandPresentationFeedback feedback;
        private readonly EglFrameReadyWatcher? readyWatcher;
        /// <summary>
        /// Whether frames are paced. If not, their steps are only written to the frame log.
        /// </summary>
        public bool Enabled { get; }

        private readonly FramePacer pacer;
        private readonly WaylandFrameLog? frameLog;

        private readonly Action<ulong, long> onDeadline;

        private readonly Action wakeUpdateThread;

        /// <summary>
        /// Null when the update thread is not woken for draw frames.
        /// </summary>
        private readonly UpdateFrameWaker? updateWaker;

        /// <summary>
        /// Null when frames are not paced, or when the sleep it needs is not available.
        /// </summary>
        private readonly UpdateFrameWait? updateWait;

        /// <summary>
        /// When the update frame in each buffer of the triple buffer started, or 0 when it is unknown.
        /// </summary>
        private readonly long[] updateFrameStarts = new long[TripleBuffer<DrawNode>.BUFFER_COUNT];

        /// <summary>
        /// When the update frame in each buffer finished. Only read for <see cref="frameLog"/>.
        /// </summary>
        private readonly long[] updateFrameEnds = new long[TripleBuffer<DrawNode>.BUFFER_COUNT];

        /// <summary>
        /// What the update thread did during the update frame in each buffer. Only filled for <see cref="frameLog"/>.
        /// </summary>
        private readonly ThreadTimes?[] updateThreadTimes = new ThreadTimes?[TripleBuffer<DrawNode>.BUFFER_COUNT];
        private readonly long?[] updateGameTimes = new long?[TripleBuffer<DrawNode>.BUFFER_COUNT];

        private ulong swappingFrame;
        private long lastLog = -1;

        private WaylandFramePacing(bool enabled, WaylandPresentationFeedback feedback, EglFrameReadyWatcher? readyWatcher, Action wakeUpdateThread, WaylandFrameLog? frameLog)
        {
            Enabled = enabled;
            this.wakeUpdateThread = wakeUpdateThread;
            this.frameLog = frameLog;

            if (enabled && Environment.GetEnvironmentVariable("OSU_FRAMEWORK_FRAME_PACING_WAKE_UPDATE") == "1")
                updateWaker = new UpdateFrameWaker();

            if (enabled && WakeableNativeSleep.Create() is WakeableNativeSleep sleep)
                updateWait = new UpdateFrameWait(sleep, Now);

            this.feedback = feedback;
            this.readyWatcher = readyWatcher;

            pacer = new FramePacer(readyTimesReported: readyWatcher != null)
            {
                MaximumFramesPerRefresh = int.TryParse(Environment.GetEnvironmentVariable("OSU_FRAMEWORK_FRAME_PACING_MAX_SLOTS"), out int slots) ? slots : 1,
            };

            onDeadline = (_, deadline) => pacer.DeadlineReported(deadline, Now());

            feedback.Presented += pacer.Presented;
            feedback.Discarded += pacer.Discarded;
            feedback.DeadlineReported += onDeadline;

            if (frameLog != null)
            {
                feedback.Presented += frameLog.Presented;
                feedback.Discarded += frameLog.Discarded;
            }
        }

        /// <summary>
        /// Call on the draw thread, with the GL context current.
        /// </summary>
        /// <param name="enabled">Whether to pace frames, and not only write their steps to the frame log.</param>
        /// <param name="display">The Wayland display.</param>
        /// <param name="surface">The Wayland surface of the window.</param>
        /// <param name="wakeUpdateThread">Ends the sleep of the update thread, so that it starts an update frame at once.</param>
        /// <param name="frameLog">Receives the steps of each frame, if any.</param>
        public static WaylandFramePacing? Create(bool enabled, IntPtr display, IntPtr surface, Action wakeUpdateThread, WaylandFrameLog? frameLog)
        {
            // Experimental, needs a compositor with xx_presentation_deadline_v1 (a niri fork for now).
            bool requestDeadlines = enabled && Environment.GetEnvironmentVariable("OSU_FRAMEWORK_FRAME_PACING_DEADLINE") == "1";

            var feedback = WaylandPresentationFeedback.Create(display, surface, requestDeadlines);
            if (feedback == null)
                return null;

            var readyWatcher = EglFrameReadyWatcher.Create(Now);

            if (enabled && readyWatcher == null)
                Logger.Log("Frame pacing cannot tell when the GPU finished each frame (no EGL fences), so its lead covers the GPU time too.");

            return new WaylandFramePacing(enabled, feedback, readyWatcher, wakeUpdateThread, frameLog);
        }

        /// <summary>
        /// Sleeps until the next frame should start drawing.
        /// Returns whether the frame is paced. If not, the frame limiter must limit the frame rate.
        /// </summary>
        /// <param name="maximumRate">The highest draw rate the frame limiter allows, in frames per second.</param>
        /// <param name="updateRunsInParallel">Whether update frames run on their own thread, so that one can finish during the sleep.</param>
        public bool WaitForNextFrame(double maximumRate, bool updateRunsInParallel)
        {
            pacer.MaximumRate = maximumRate;

            takeReports();

            long now = Now();
            if (Enabled)
                logStatistics(now);
            frameLog?.CloseLineIfDue(now);

            // Without a plan, the pacer treats the frame as not paced.
            long start = Enabled ? pacer.NextFrameStart(now) : now;
            var beforeSleep = frameLog != null ? ThreadTimes.Read() : null;

            // Only for the frame which is shown. The backups before it are rarely shown, and an update frame for each costs much more CPU time.
            if (updateWaker != null && updateRunsInParallel && pacer.NextIsPrimary)
            {
                long wake = start - updateWaker.Lead(now);
                if (wake > now)
                    sleepUntil(wake);

                updateWaker.Requested(Now());
                wakeUpdateThread();
            }

            if (start > now)
                sleepUntil(start);

            long started = Now();
            frameLog?.DrawStarted(started, pacer.NextIsPaced ? pacer.NextIsPrimary : null, pacer.NextPlan, beforeSleep, ThreadTimes.Read());

            // An update frame which finishes right after the draw took its buffer, such as one with a key press, would be shown a whole refresh later.
            long waited = updateWait != null && updateRunsInParallel ? updateWait.Wait(started, pacer.UpdateWaitEnd(started)) - started : 0;
            pacer.BeginFrame(started + waited, waited);
            return pacer.NextIsPaced;
        }

        /// <summary>
        /// Call on the draw thread for each frame which is not paced, such as while the window is not focused.
        /// Without it, the log would only get the last paced frames once frames are paced again.
        /// </summary>
        public void FrameNotPaced()
        {
            if (frameLog == null)
                return;

            takeReports();
            frameLog.CloseLineIfDue(Now());
        }

        /// <summary>
        /// Takes what the GPU and the compositor reported about earlier frames.
        /// </summary>
        private void takeReports()
        {
            if (readyWatcher != null)
            {
                while (readyWatcher.TryGetFinished(out ulong frame, out long ready))
                {
                    pacer.FrameReady(frame, ready);
                    frameLog?.GpuFinished(frame, ready);
                }
            }

            feedback.DispatchPending();
        }

        /// <summary>
        /// Call on the update thread when an update frame starts.
        /// </summary>
        public void UpdateFrameStarted() => updateWait?.FrameStarted();

        /// <summary>
        /// Call on the update thread when the draw thread can take the update frame.
        /// </summary>
        public void UpdateFrameAvailable() => updateWait?.FrameFinished();

        /// <summary>
        /// Call on the update thread when an update frame is finished, before the draw thread can take it.
        /// </summary>
        /// <param name="buffer">The index of its buffer in the triple buffer.</param>
        /// <param name="started">When the update frame started.</param>
        public void UpdateFrameFinished(int buffer, long started)
        {
            updateFrameStarts[buffer] = started;

            if (updateWaker == null && frameLog == null)
                return;

            long now = Now();
            updateFrameEnds[buffer] = now;
            updateThreadTimes[buffer] = frameLog?.UpdateThreadTimes();
            updateGameTimes[buffer] = frameLog?.GameTime;
            updateWaker?.FrameFinished(started, now);
        }

        /// <summary>
        /// Call on the draw thread when it took the update frame to draw.
        /// </summary>
        public void UpdateFrameTaken(int buffer)
        {
            if (pacer.NextIsPrimary && updateFrameStarts[buffer] > 0)
                pacer.Statistics.RecordUpdateAge(Now() - updateFrameStarts[buffer]);

            frameLog?.UpdateFrameTaken(updateFrameStarts[buffer], updateFrameEnds[buffer], updateThreadTimes[buffer], updateGameTimes[buffer]);
        }

        /// <summary>
        /// Call right before the buffer swap.
        /// </summary>
        public void BeforeSwap()
        {
            swappingFrame = pacer.BeforeSwap();
            feedback.RequestFeedback(swappingFrame);
            readyWatcher?.Watch(swappingFrame);
            frameLog?.SwapCalled(swappingFrame, Now(), ThreadTimes.Read());
        }

        /// <summary>
        /// Call right after the buffer swap.
        /// </summary>
        public void AfterSwap()
        {
            pacer.AfterSwap(swappingFrame, Now());
        }

        public static long Now()
        {
            UnixNativeSleep.TimeSpec time;
            clock_gettime(clock_monotonic, &time);
            return time.Seconds * 1_000_000_000L + time.NanoSeconds;
        }

        private static void sleepUntil(long time)
        {
            var request = new UnixNativeSleep.TimeSpec
            {
                Seconds = (nint)(time / 1_000_000_000),
                NanoSeconds = (nint)(time % 1_000_000_000),
            };

            while (clock_nanosleep(clock_monotonic, timer_abstime, &request, null) == eintr)
            {
            }
        }

        private void logStatistics(long now)
        {
            if (lastLog < 0)
            {
                lastLog = now;
                return;
            }

            if (now - lastLog < log_interval)
                return;

            lastLog = now;

            var stats = pacer.Statistics;
            pacer.Statistics = default;

            static string ms(long ns) => $"{ns / 1_000_000.0:0.00}";

            string age = stats.AgeCount > 0
                ? $"age min {ms(stats.AgeMin)} avg {ms(stats.AgeSum / stats.AgeCount)} max {ms(stats.AgeMax)} largest change {ms(stats.LargestAgeChange)} ms"
                : "nothing shown";

            string updateAge = stats.UpdateAgeCount > 0
                ? $" | update age min {ms(stats.UpdateAgeMin)} avg {ms(stats.UpdateAgeSum / stats.UpdateAgeCount)} max {ms(stats.UpdateAgeMax)} ms{(updateWaker != null ? " (woken)" : string.Empty)}"
                : string.Empty;

            string state = !pacer.Active ? "not pacing (no vblank timing)"
                : pacer.FramesPerRefresh == 0 ? $"not pacing (a frame takes {ms(pacer.CpuCost)} ms on the CPU and {ms(pacer.GpuCost)} ms on the GPU, too much for a refresh of {ms(pacer.RefreshInterval)} ms)"
                : $"{pacer.FramesPerRefresh} per refresh, lead {ms(pacer.Lead)} ms{(pacer.CompositorDeadline > 0 ? $" (compositor deadline {ms(pacer.CompositorDeadline)} ms)" : string.Empty)}, draw {ms(pacer.DrawTime)} + {ms(pacer.DrawMargin)} ms, frame cost CPU {ms(pacer.CpuCost)} GPU {ms(pacer.GpuCost)} ms, refresh {ms(pacer.RefreshInterval)} ms";

            string miss = stats.LastMiss is PacerMiss last
                ? $" | last miss: {(last.Spare < 0 ? $"ready {ms(-last.Spare)} ms after" : $"ready {ms(last.Spare)} ms before")} its vblank, started {ms(last.StartedLate)} ms late, drew in {ms(last.DrawTime)} ms"
                : string.Empty;

            Logger.Log($"Frame pacing: {state} | shown {stats.Shown}, primary made {stats.PrimaryMade} missed {stats.PrimaryMissed} (raised lead {stats.CountedMisses}, late {stats.LateFrames}, compositor slips {stats.Slips}, stretched {stats.Stretched}), shown early {stats.Early}, repeats {stats.Repeats}, discarded {stats.Discarded}, unpaced {stats.Unpaced} | {age}{updateAge}{miss}",
                LoggingTarget.Performance);
        }

        public void Dispose()
        {
            feedback.Presented -= pacer.Presented;
            feedback.Discarded -= pacer.Discarded;
            feedback.DeadlineReported -= onDeadline;

            if (frameLog != null)
            {
                feedback.Presented -= frameLog.Presented;
                feedback.Discarded -= frameLog.Discarded;
            }

            feedback.Dispose();
            readyWatcher?.Dispose();
            updateWait?.Dispose();
        }
    }
}
