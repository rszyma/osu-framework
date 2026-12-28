// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Threading;
using osu.Framework.Platform;

namespace osu.Framework.Timing
{
    /// <summary>
    /// Lets the draw thread wait a limited time for the update frame which is running, so that it can draw that one.
    /// </summary>
    /// <remarks>
    /// <see cref="Wait"/> is for the draw thread, <see cref="FrameStarted"/> and <see cref="FrameFinished"/> are for the update thread.
    /// All times are in nanoseconds of one monotonic clock.
    /// </remarks>
    internal sealed class UpdateFrameWait : IDisposable
    {
        private readonly IWakeableSleep sleep;
        private readonly Func<long> getTime;

        private long lastFrame;

        /// <summary>
        /// The number of the update frame which is running, or 0.
        /// </summary>
        private long runningFrame;

        private int waiting;

        /// <param name="sleep">Only used by this wait, which disposes it.</param>
        /// <param name="getTime">Returns the current time.</param>
        public UpdateFrameWait(IWakeableSleep sleep, Func<long> getTime)
        {
            this.sleep = sleep;
            this.getTime = getTime;
        }

        public void FrameStarted() => Volatile.Write(ref runningFrame, ++lastFrame);

        /// <summary>
        /// The update frame is finished, and the draw thread can take it.
        /// </summary>
        public void FrameFinished()
        {
            // Full fences here and in Wait: either this sees that the draw thread waits, or the draw thread sees that the frame is finished.
            Interlocked.Exchange(ref runningFrame, 0);

            if (Volatile.Read(ref waiting) != 0)
                sleep.Wake();
        }

        /// <summary>
        /// Waits until the running update frame is finished, but not longer than until <paramref name="end"/>.
        /// Returns when the wait ended, which is <paramref name="now"/> when there was nothing to wait for.
        /// </summary>
        public long Wait(long now, long end)
        {
            if (end <= now || Volatile.Read(ref runningFrame) == 0)
                return now;

            Interlocked.Exchange(ref waiting, 1);
            long frame = Volatile.Read(ref runningFrame);

            // The sleep can also end at once, because of a wake which came after the wait before.
            while (frame != 0 && now < end && Volatile.Read(ref runningFrame) == frame)
            {
                if (!sleep.Sleep(TimeSpan.FromMicroseconds((end - now) / 1000.0)))
                    break;

                now = getTime();
            }

            Volatile.Write(ref waiting, 0);
            return now;
        }

        public void Dispose() => sleep.Dispose();
    }
}
