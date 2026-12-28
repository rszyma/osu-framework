// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Threading;

namespace osu.Framework.Timing
{
    /// <summary>
    /// Learns how long before a paced draw frame the update thread must be woken, so that a new update frame is finished just when the draw starts.
    /// </summary>
    /// <remarks>
    /// The update thread runs on its own limiter, so without this the update frame which a draw takes is anywhere up to one update interval old.
    ///
    /// The draw only waits shortly for an update frame which takes longer than usual (see <see cref="UpdateFrameWait"/>), and then takes the one before it,
    /// as it does without a wake. The lead therefore only covers 9 of 10 recent update frames, as a longer one makes all the others older.
    ///
    /// <see cref="Lead"/> and <see cref="Requested"/> are for the draw thread, <see cref="FrameFinished"/> is for the update thread.
    /// All times are in nanoseconds of one monotonic clock.
    /// </remarks>
    internal sealed class UpdateFrameWaker
    {
        private const double covered_frames = 0.9;
        private const long window = 1_000_000_000;
        private const long lead_update_interval = 100_000_000;
        private const int max_samples = 1024;

        private readonly Queue<(long At, long Time)> samples = new Queue<(long, long)>();
        private readonly long[] sorted = new long[max_samples];

        private long lead;
        private long leadUpdated;

        /// <summary>
        /// When the update frame which has not finished yet was requested, or 0.
        /// </summary>
        private long requestedAt;

        /// <summary>
        /// How long the latest requested update frame took from its request, or 0 when the draw thread already took it.
        /// </summary>
        private long finishedTime;

        /// <summary>
        /// How long before the draw starts the update thread should be woken.
        /// </summary>
        public long Lead(long now)
        {
            long time = Interlocked.Exchange(ref finishedTime, 0);

            if (time <= 0)
                return lead;

            bool first = samples.Count == 0;

            samples.Enqueue((now, time));

            while (samples.Count > max_samples || now - samples.Peek().At > window)
                samples.Dequeue();

            if (first || now - leadUpdated >= lead_update_interval)
            {
                leadUpdated = now;

                int count = 0;
                foreach (var sample in samples)
                    sorted[count++] = sample.Time;

                Array.Sort(sorted, 0, count);
                lead = sorted[Math.Min(count - 1, (int)(covered_frames * count))];
            }

            return lead;
        }

        /// <summary>
        /// The update thread is about to be woken at <paramref name="now"/>.
        /// </summary>
        public void Requested(long now) => Volatile.Write(ref requestedAt, now);

        /// <summary>
        /// An update frame which started at <paramref name="started"/> finished at <paramref name="now"/>.
        /// </summary>
        public void FrameFinished(long started, long now)
        {
            long requested = Volatile.Read(ref requestedAt);

            // A frame which was already running when the update thread was woken is not the requested one.
            if (requested == 0 || started < requested)
                return;

            if (Interlocked.CompareExchange(ref requestedAt, 0, requested) == requested)
                Volatile.Write(ref finishedTime, now - requested);
        }
    }
}
