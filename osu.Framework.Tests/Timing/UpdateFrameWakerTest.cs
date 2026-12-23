// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using NUnit.Framework;
using osu.Framework.Timing;

namespace osu.Framework.Tests.Timing
{
    [TestFixture]
    public class UpdateFrameWakerTest
    {
        private const long us = 1_000;
        private const long ms = 1_000_000;
        private const long second = 1000 * ms;

        [Test]
        public void TestLeadCoversMostUpdateFrames()
        {
            var waker = new UpdateFrameWaker();
            long now = second;

            for (int i = 0; i < 200; i++, now += 5 * ms)
            {
                waker.Lead(now);
                waker.Requested(now);
                // Every 20th frame is a hitch, which must not make all others start earlier.
                waker.FrameFinished(now + 10 * us, now + (i % 20 == 19 ? 5 * ms : 300 * us));
            }

            Assert.That(waker.Lead(now), Is.EqualTo(300 * us));
        }

        [Test]
        public void TestLeadFollowsLongerAndShorterUpdateFrames()
        {
            var waker = new UpdateFrameWaker();
            long now = second;

            foreach (long duration in new[] { 200 * us, 900 * us, 100 * us })
            {
                for (int i = 0; i < 300; i++, now += 5 * ms)
                {
                    waker.Lead(now);
                    waker.Requested(now);
                    waker.FrameFinished(now, now + duration);
                }

                Assert.That(waker.Lead(now), Is.EqualTo(duration));
            }
        }

        [Test]
        public void TestFrameRunningAtTheRequestIsIgnored()
        {
            var waker = new UpdateFrameWaker();

            waker.Requested(second);
            waker.FrameFinished(second - 100 * us, second + 100 * us);
            Assert.That(waker.Lead(second + ms), Is.Zero);

            // The requested one had to wait for it, so its time counts from the request.
            waker.FrameFinished(second + 100 * us, second + 300 * us);
            Assert.That(waker.Lead(second + ms), Is.EqualTo(300 * us));

            // Further frames were not requested.
            waker.FrameFinished(second + ms, second + 4 * ms);
            Assert.That(waker.Lead(second + 5 * ms), Is.EqualTo(300 * us));
        }

        /// <summary>
        /// Runs an update thread with its own limiter next to a paced draw thread, and checks how old the update frames are which it draws.
        /// </summary>
        [Test]
        public void TestDrawsTakeNewerUpdateFrames([Values(60, 144, 180)] int refreshRate, [Values(500, 1000)] int updateRate)
        {
            var (freeAverage, freeMax) = simulate(refreshRate, updateRate, false);
            var (wokenAverage, wokenMax) = simulate(refreshRate, updateRate, true);

            TestContext.WriteLine($"free: avg {freeAverage / 1e6:0.00} max {freeMax / 1e6:0.00} ms, woken: avg {wokenAverage / 1e6:0.00} max {wokenMax / 1e6:0.00} ms");

            long interval = second / updateRate;

            Assert.That(wokenAverage, Is.LessThan(freeAverage - interval / 4));
            Assert.That(wokenMax, Is.LessThanOrEqualTo(freeMax + 50 * us));
        }

        private static (double average, long max) simulate(int refreshRate, int updateRate, bool wake)
        {
            var random = new Random(1);
            var waker = new UpdateFrameWaker();

            long interval = second / updateRate;
            // Displays do not run at exactly their nominal rate, so the draws drift through the update interval.
            long refresh = second / refreshRate + 7 * us;

            long nextUpdate = 0;
            long updateThreadFree = 0;
            long newestStart = 0, newestEnd = 0;
            long sum = 0, max = 0;
            int count = 0;

            // Runs all update frames starting before the time, and remembers the newest one finished by then.
            void runUpdatesUntil(long time, ref (long start, long end) pending)
            {
                while (true)
                {
                    if (pending.end > 0)
                    {
                        if (pending.end > time)
                            return;

                        (newestStart, newestEnd) = pending;
                        waker.FrameFinished(newestStart, newestEnd);
                        pending = default;
                    }

                    long start = Math.Max(nextUpdate, updateThreadFree);
                    if (start > time)
                        return;

                    long duration = 150 * us + random.NextInt64(150 * us);
                    pending = (start, start + duration);
                    updateThreadFree = start + duration;
                    nextUpdate = start + interval;
                }
            }

            (long start, long end) current = default;
            long now = 0;

            for (long draw = refresh; draw < 20 * second; draw += refresh)
            {
                if (wake)
                {
                    long wakeAt = Math.Max(now, draw - waker.Lead(now));
                    runUpdatesUntil(wakeAt, ref current);
                    waker.Requested(wakeAt);
                    // The wake itself takes a moment.
                    nextUpdate = Math.Min(nextUpdate, wakeAt + 10 * us + random.NextInt64(40 * us));
                }

                runUpdatesUntil(draw, ref current);
                long age = draw - newestStart;

                // The draw thread plans its next frame after it drew this one.
                now = draw + ms;
                runUpdatesUntil(now, ref current);

                if (draw < second)
                    continue;

                sum += age;
                max = Math.Max(max, age);
                count++;
            }

            return (sum / (double)count, max);
        }
    }
}
