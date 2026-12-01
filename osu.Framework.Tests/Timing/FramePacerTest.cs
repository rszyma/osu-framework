// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using NUnit.Framework;
using osu.Framework.Timing;

namespace osu.Framework.Tests.Timing
{
    [TestFixture]
    public class FramePacerTest
    {
        private const long ms = 1_000_000;
        private const long second = 1000 * ms;

        /// <summary>
        /// A compositor which takes the newest ready frame <paramref name="latchLead"/> before each vblank.
        /// </summary>
        private class Simulation
        {
            public readonly FramePacer Pacer = new FramePacer();

            public int Frames, Missed, OnTarget;
            public readonly List<long> Leads = new List<long>();

            private readonly long refresh, latchLead, gpuTime, drawTime;

            /// <summary>
            /// The chance of each frame to slip a refresh however early it was ready (like a driver hitch).
            /// </summary>
            public double SlipChance;
            private readonly Random random = new Random(1);
            /// <summary>
            /// The frame each coming vblank will show. A newer frame ready for the same vblank replaces the older one.
            /// </summary>
            private readonly SortedList<long, ulong> pending = new SortedList<long, ulong>();

            private long now;

            public Simulation(double hz, long latchLead, long gpuTime, long drawTime)
            {
                refresh = (long)(second / hz);
                this.latchLead = latchLead;
                this.gpuTime = gpuTime;
                this.drawTime = drawTime;
                now = refresh / 3;
            }

            public void Run(long duration, long countFrom = 0)
            {
                long end = now + duration;

                while (now < end)
                {
                    deliver();

                    long start = Pacer.NextFrameStart(now);
                    now = Math.Max(now, start);
                    deliver();
                    Pacer.BeginFrame(now);

                    // Occasional slow frames, which are the frame's own fault.
                    now += drawTime + (random.Next(1000) == 0 ? 2 * ms : random.Next(200_000));

                    ulong frame = Pacer.BeforeSwap();
                    Pacer.AfterSwap(frame, now);

                    long ready = now + gpuTime;
                    long vblank = (ready + latchLead + refresh - 1) / refresh * refresh;
                    if (random.NextDouble() < SlipChance)
                        vblank += refresh;

                    if (pending.TryGetValue(vblank, out ulong replaced))
                        Pacer.Discarded(replaced);
                    pending[vblank] = frame;

                    if (now >= countFrom)
                    {
                        Frames++;
                        Leads.Add(Pacer.Lead);
                    }
                }

                deliver();
            }

            private int missedBefore;

            private void deliver()
            {
                while (pending.Count > 0 && pending.Keys[0] <= now)
                {
                    long presented = pending.Keys[0];
                    ulong frame = pending.Values[0];
                    pending.RemoveAt(0);

                    missedBefore = Pacer.Statistics.Missed;
                    Pacer.Presented(frame, presented, refresh, true);
                    if (Pacer.Statistics.Missed > missedBefore)
                        Missed++;
                }
            }
        }

        [TestCase(180)]
        [TestCase(60)]
        [TestCase(144)]
        public void TestConvergesForLateCompositor(double hz)
        {
            // Needs about 1.2 + 0.8 = 2 ms between the swap and the vblank.
            var sim = new Simulation(hz, 1200_000, 800_000, 500_000);
            sim.Run(5 * second);
            Assert.That(sim.Missed, Is.LessThan(30), "misses while learning");

            sim.Run(55 * second);

            // About the 2 ms which frames need between their swap and the vblank, less the margin in the planned draw time.
            Assert.That(sim.Pacer.Floor, Is.InRange(1600_000, 2400_000), "floor");

            int missedBefore = sim.Missed;
            sim.Run(60 * second);

            Assert.That(sim.Missed - missedBefore, Is.LessThan(sim.Frames / 200), "misses after settling");
        }

        [Test]
        public void TestConvergesForCompositorWhichCompositesRightAfterVBlank()
        {
            // Latches 0.3 ms after the previous vblank, so frames need more than a refresh.
            const double hz = 180;
            long refresh = (long)(second / hz);
            var sim = new Simulation(hz, refresh - 300_000, 800_000, 500_000);
            sim.Run(30 * second);

            Assert.That(sim.Pacer.Floor, Is.InRange(refresh + 300_000, refresh + 900_000), "floor");

            int missedBefore = sim.Missed;
            sim.Run(60 * second);
            Assert.That(sim.Missed - missedBefore, Is.LessThan(100), "misses after settling");
        }

        [Test]
        public void TestSlipsWhichDoNotDependOnTheLeadDoNotRaiseIt()
        {
            // About one slip per minute at 180 Hz, as the GPU fence caused under patched niri.
            var sim = new Simulation(180, 1200_000, 800_000, 500_000) { SlipChance = 1.0 / 10800 };
            sim.Run(20 * 60 * second);

            Assert.That(sim.Pacer.Floor, Is.InRange(1900_000, 2400_000), "floor");
        }

        [Test]
        public void TestOutlierMissDoesNotKeepTheFloorHigh()
        {
            var floor = new PacerFloor();

            // A loading hitch at startup, before any frame made its vblank: frames miss although swapped long before their vblank.
            floor.OnMiss(1 * second, 10 * ms);
            Assert.That(floor.Value, Is.EqualTo(10100_000));

            // Down by 0.1 ms every 2 s while nothing misses.
            for (long t = 1 * second; t <= 61 * second; t += 10 * ms)
                floor.OnHit(t, 11 * ms);
            Assert.That(floor.Value, Is.InRange(7000_000, 7200_000));
        }

        [Test]
        public void TestDescentSlowsDownWithEachEpisodeOfMisses()
        {
            var floor = new PacerFloor();
            floor.OnMiss(0, 2 * ms);
            Assert.That(floor.DescentInterval, Is.EqualTo(2 * second));

            // Misses of one episode count once.
            floor.OnMiss(1 * second, 2 * ms);
            floor.OnMiss(20 * second, 2 * ms);
            floor.OnMiss(21 * second, 2 * ms);
            Assert.That(floor.DescentInterval, Is.EqualTo(4 * second));
        }

        [Test]
        public void TestNotPacedWithoutTiming()
        {
            var pacer = new FramePacer();
            Assert.That(pacer.NextFrameStart(123), Is.EqualTo(123));
            Assert.That(pacer.Active, Is.False);
        }

        [Test]
        public void TestStopsPacingWhenTearing()
        {
            var pacer = new FramePacer();
            ulong frame = pacer.BeforeSwap();
            pacer.AfterSwap(frame, 1 * ms);
            pacer.Presented(frame, 5 * ms, 5_556_000, true);
            Assert.That(pacer.Active, Is.True);

            frame = pacer.BeforeSwap();
            pacer.AfterSwap(frame, 7 * ms);
            pacer.Presented(frame, 8 * ms, 0, false);
            Assert.That(pacer.Active, Is.False);
            Assert.That(pacer.NextFrameStart(9 * ms), Is.EqualTo(9 * ms));
        }
    }
}
