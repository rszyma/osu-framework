// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;

namespace osu.Framework.Timing
{
    /// <summary>
    /// Times draw frames so that each one is swapped a learned time before the display's next vblank.
    /// </summary>
    /// <remarks>
    /// Without pacing, a game drawing faster than the display refreshes shows whichever frame was newest at the compositor's deadline,
    /// which was drawn anywhere up to one draw frame earlier. In fast movement that changing age shows as uneven steps.
    /// With pacing, there is one frame per refresh, drawn at the same time before each vblank, so every shown frame has the same age.
    ///
    /// Each frame is measured from its start until the GPU finished it (the draw time), and the slowest of the recent ones is planned for.
    /// The time a finished frame needs before the vblank (the lead) depends on the compositor, so it is learned
    /// from presentation feedback: whether each frame reached the vblank it was drawn for.
    /// All times are in nanoseconds of one monotonic clock, the one the presentation feedback uses.
    /// </remarks>
    internal sealed class FramePacer
    {
        /// <summary>
        /// The extra lead added for each missed vblank. It decays with <see cref="miss_extra_half_life"/>.
        /// </summary>
        private const long miss_step = 500_000;

        private const long max_miss_extra = 3_000_000;
        private const long miss_extra_half_life = 4_000_000_000;

        private const int max_draw_samples = 256;

        /// <summary>
        /// The draw time assumed before any was measured.
        /// </summary>
        private const long initial_draw_time = 1_000_000;

        private readonly Queue<long> drawTimes = new Queue<long>();
        private readonly Dictionary<ulong, PacedFrame> inFlight = new Dictionary<ulong, PacedFrame>();
        private readonly PacerFloor floor = new PacerFloor();

        private long lastVblank = -1;
        private long refreshInterval;
        private long missExtra;
        private long missExtraUpdated;

        private ulong nextFrame;
        private long lastTarget = long.MinValue;
        private long frameStart = -1;
        private long frameTarget = -1;
        private bool framePaced;

        /// <summary>
        /// Whether the vblank timing is known, so that frames are paced.
        /// </summary>
        public bool Active => lastVblank >= 0 && refreshInterval > 0;

        public long RefreshInterval => refreshInterval;

        /// <summary>
        /// How long before the targeted vblank frames should be finished.
        /// </summary>
        public long Lead => Math.Clamp(floor.Value + missExtra, 0, 2 * refreshInterval);

        public long Floor => floor.Value;
        public long MissExtra => missExtra;

        /// <summary>
        /// The slowest of the recent draw times (from the start of a frame until the GPU finished it).
        /// </summary>
        public long DrawTime => drawTimes.Count > 0 ? drawTimes.Max() : initial_draw_time;

        public PacerStatistics Statistics;

        /// <summary>
        /// Returns when the next frame should start. Before the vblank timing is known, this is <paramref name="now"/>.
        /// </summary>
        public long NextFrameStart(long now)
        {
            framePaced = false;

            if (!Active)
                return now;

            long drawTime = DrawTime;
            long lead = Lead;

            // The earliest vblank which can still be reached when the frame starts now.
            long earliest = now + drawTime + lead;
            long periods = Math.Max(0, divideRoundingUp(earliest - lastVblank, refreshInterval));
            long target = lastVblank + periods * refreshInterval;

            // Never two frames for one vblank.
            if (target <= lastTarget + refreshInterval / 2)
                target = lastTarget + refreshInterval;

            frameTarget = target;
            framePaced = true;
            return target - lead - drawTime;
        }

        /// <summary>
        /// The frame started drawing at <paramref name="now"/>.
        /// </summary>
        public void BeginFrame(long now) => frameStart = now;

        /// <summary>
        /// The frame is about to be swapped. Returns its number for the presentation feedback.
        /// </summary>
        public ulong BeforeSwap() => nextFrame++;

        /// <summary>
        /// <paramref name="frame"/> was swapped, and the GPU finished it at <paramref name="now"/>.
        /// </summary>
        public void AfterSwap(ulong frame, long now)
        {
            if (frameStart >= 0)
                recordDrawTime(now - frameStart);

            inFlight[frame] = new PacedFrame(framePaced ? frameTarget : -1, now);

            if (framePaced)
                lastTarget = frameTarget;

            frameStart = -1;
            framePaced = false;

            // Feedback can be lost, for example when the window is hidden.
            if (inFlight.Count > 64)
                inFlight.Remove(inFlight.Keys.Min());
        }

        /// <summary>
        /// The compositor showed <paramref name="frame"/> at <paramref name="presentationTime"/>.
        /// </summary>
        /// <param name="frame">The frame number from <see cref="BeforeSwap"/>.</param>
        /// <param name="presentationTime">When the frame was shown.</param>
        /// <param name="refresh">The refresh interval of the output, or 0 when it is unknown or variable.</param>
        /// <param name="vsync">Whether the frame was shown in step with the vblank (not torn).</param>
        public void Presented(ulong frame, long presentationTime, long refresh, bool vsync)
        {
            if (!vsync || refresh <= 0)
            {
                // Tearing or a variable refresh rate: there is no vblank to pace to.
                refreshInterval = 0;
                inFlight.Remove(frame);
                Statistics.Unpaced++;
                return;
            }

            refreshInterval = refresh;
            if (presentationTime > lastVblank)
                lastVblank = presentationTime;

            floor.Max = 2 * refresh;

            decayMissExtra(presentationTime);

            if (!inFlight.Remove(frame, out var paced) || paced.Target < 0)
            {
                Statistics.Unpaced++;
                return;
            }

            long late = presentationTime - paced.Target;
            long spare = paced.Target - paced.Ready;
            Statistics.RecordAge(presentationTime - paced.Ready);

            if (late > refresh / 2)
            {
                missExtra = Math.Min(missExtra + miss_step, max_miss_extra);

                if (!floor.OnMiss(presentationTime, spare))
                    Statistics.Slipped++;

                Statistics.Missed++;
                Statistics.LastMiss = new PacerMiss(late, spare, drawTimes.Count > 0 ? drawTimes.Last() : 0);
            }
            else
            {
                floor.OnHit(presentationTime, spare);
                Statistics.Presented++;
            }
        }

        public void Discarded(ulong frame)
        {
            inFlight.Remove(frame);
            Statistics.Discarded++;
        }

        private void recordDrawTime(long time)
        {
            drawTimes.Enqueue(time);
            while (drawTimes.Count > max_draw_samples)
                drawTimes.Dequeue();
        }

        private void decayMissExtra(long now)
        {
            if (missExtra > 0 && now > missExtraUpdated)
                missExtra = (long)(missExtra * Math.Pow(0.5, (now - missExtraUpdated) / (double)miss_extra_half_life));

            missExtraUpdated = now;
        }

        private static long divideRoundingUp(long value, long divisor) => value <= 0 ? -(-value / divisor) : (value + divisor - 1) / divisor;

        private readonly record struct PacedFrame(long Target, long Ready);
    }

    internal readonly record struct PacerMiss(long Late, long Spare, long DrawTime);

    internal struct PacerStatistics
    {
        public int Presented;
        public int Missed;

        /// <summary>
        /// Misses which did not count for the lead, as frames with less spare time made their vblank.
        /// </summary>
        public int Slipped;
        public int Discarded;
        public int Unpaced;
        public PacerMiss? LastMiss;

        /// <summary>
        /// Time from the GPU finishing a frame to the frame on screen.
        /// </summary>
        public long AgeMin, AgeMax, AgeSum;

        public int AgeCount;

        public long LargestAgeChange;
        private long lastAge;

        public void RecordAge(long age)
        {
            if (AgeCount == 0 || age < AgeMin) AgeMin = age;
            if (AgeCount == 0 || age > AgeMax) AgeMax = age;
            if (AgeCount > 0) LargestAgeChange = Math.Max(LargestAgeChange, Math.Abs(age - lastAge));

            AgeSum += age;
            AgeCount++;
            lastAge = age;
        }
    }

    /// <summary>
    /// The lower bound of the lead, learned from the frames which missed their vblank.
    /// </summary>
    /// <remarks>
    /// A frame finished <c>spare</c> time before its vblank which missed it shows that frames need more than <c>spare</c>.
    /// The floor is just above the largest such spare time of the last <see cref="memory"/>.
    /// A miss is not counted when a frame with clearly less spare time made its vblank in that time:
    /// such a miss does not come from too short a lead (for example a hitch in the driver), and raising the lead would not prevent it.
    /// When the misses which set the floor are forgotten, it comes down slowly, so that a single miss finds the need again.
    /// </remarks>
    internal sealed class PacerFloor
    {
        private const long min = 250_000;
        private const long step = 100_000;

        /// <summary>
        /// How much less spare time a frame which made its vblank must have had for a miss to count as unrelated to the lead.
        /// This covers the variation in GPU time from frame to frame.
        /// </summary>
        private const long slip_tolerance = 300_000;

        /// <summary>
        /// How long misses and hits are remembered.
        /// </summary>
        private const long memory = 30L * 60 * 1_000_000_000;

        /// <summary>
        /// How fast the floor comes down once the misses which set it are forgotten: 0.1 ms per minute.
        /// </summary>
        private const long descent_step = 100_000;

        private const long descent_interval = 60_000_000_000;

        public long Value { get; private set; } = min;

        public long Max = 33_000_000;

        /// <summary>
        /// Misses which count, as a queue whose first entry has the largest spare time.
        /// </summary>
        private readonly LinkedList<(long At, long Spare)> misses = new LinkedList<(long, long)>();

        /// <summary>
        /// Hits, at most one per second, as a queue whose first entry has the smallest spare time.
        /// </summary>
        private readonly LinkedList<(long At, long Spare)> hits = new LinkedList<(long, long)>();

        private long lastUpdate = -1;

        public void OnHit(long now, long spare)
        {
            if (hits.Last is { } last && last.Value.Spare <= spare && now - last.Value.At < 1_000_000_000)
            {
                // A hit with less spare time this second is enough.
            }
            else
            {
                while (hits.Last != null && hits.Last.Value.Spare >= spare)
                    hits.RemoveLast();
                hits.AddLast((now, spare));
            }

            update(now);
        }

        /// <summary>
        /// Records a miss of a frame which was finished <paramref name="spare"/> before its vblank.
        /// Returns whether it counts (otherwise frames with less spare time made their vblank recently).
        /// </summary>
        public bool OnMiss(long now, long spare)
        {
            forget(now);

            if (hits.First != null && hits.First.Value.Spare <= spare - slip_tolerance)
            {
                update(now);
                return false;
            }

            while (misses.Last != null && misses.Last.Value.Spare <= spare)
                misses.RemoveLast();
            misses.AddLast((now, spare));

            update(now);
            return true;
        }

        private void forget(long now)
        {
            while (misses.First != null && now - misses.First.Value.At > memory)
                misses.RemoveFirst();
            while (hits.First != null && now - hits.First.Value.At > memory)
                hits.RemoveFirst();
        }

        private void update(long now)
        {
            forget(now);

            long target = Math.Clamp(misses.First != null ? misses.First.Value.Spare + step : min, min, Max);
            long elapsed = lastUpdate >= 0 ? now - lastUpdate : 0;
            lastUpdate = now;

            if (target >= Value)
                Value = target;
            else
                Value = Math.Max(target, Value - elapsed * descent_step / descent_interval);
        }
    }
}
