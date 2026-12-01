// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Runtime.InteropServices;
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
        private readonly FramePacer pacer = new FramePacer();

        private ulong swappingFrame;
        private long lastLog = -1;

        private WaylandFramePacing(WaylandPresentationFeedback feedback)
        {
            this.feedback = feedback;

            feedback.Presented += pacer.Presented;
            feedback.Discarded += pacer.Discarded;
        }

        public static WaylandFramePacing? Create(IntPtr display, IntPtr surface)
        {
            var feedback = WaylandPresentationFeedback.Create(display, surface);
            return feedback == null ? null : new WaylandFramePacing(feedback);
        }

        /// <summary>
        /// Sleeps until the next frame should start drawing.
        /// </summary>
        public void WaitForNextFrame()
        {
            feedback.DispatchPending();

            long now = Now();
            logStatistics(now);

            long start = pacer.NextFrameStart(now);
            if (start > now)
                sleepUntil(start);

            pacer.BeginFrame(Now());
        }

        /// <summary>
        /// Call right before the buffer swap.
        /// </summary>
        public void BeforeSwap()
        {
            swappingFrame = pacer.BeforeSwap();
            feedback.RequestFeedback(swappingFrame);
        }

        /// <summary>
        /// Call after the buffer swap, once the GPU finished the frame.
        /// </summary>
        public void AfterSwap()
        {
            pacer.AfterSwap(swappingFrame, Now());
            feedback.DispatchPending();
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
                ? $"ready to screen min {ms(stats.AgeMin)} avg {ms(stats.AgeSum / stats.AgeCount)} max {ms(stats.AgeMax)} largest change {ms(stats.LargestAgeChange)} ms"
                : "no paced frames";

            string state = pacer.Active
                ? $"lead {ms(pacer.Lead)} ms (floor {ms(pacer.Floor)}, miss extra {ms(pacer.MissExtra)}), draw {ms(pacer.DrawTime)} ms, refresh {ms(pacer.RefreshInterval)} ms"
                : "not pacing (no vblank timing)";

            string miss = stats.LastMiss is PacerMiss last
                ? $" | last miss: {ms(last.Late)} ms late, ready {ms(last.Spare)} ms before its vblank, drew in {ms(last.DrawTime)} ms"
                : string.Empty;

            Logger.Log($"Frame pacing: {state} | presented {stats.Presented} missed {stats.Missed} (not from the lead {stats.Slipped}) discarded {stats.Discarded} unpaced {stats.Unpaced} | {age}{miss}",
                LoggingTarget.Performance);
        }

        public void Dispose()
        {
            feedback.Presented -= pacer.Presented;
            feedback.Discarded -= pacer.Discarded;
            feedback.Dispose();
        }
    }
}
