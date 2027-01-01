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
        /// A game drawing paced frames, a GPU which works through them in order,
        /// and a compositor which shows the newest frame that was ready <c>latchLead</c> before each vblank.
        /// </summary>
        private class Simulation
        {
            public readonly FramePacer Pacer;

            /// <summary>
            /// The chance of each vblank to show nothing new, however early the frames were ready (like a driver hitch).
            /// </summary>
            public double SlipChance;

            /// <summary>
            /// Up to how much longer than <c>gpuTime</c> each frame takes on the GPU (evenly spread).
            /// </summary>
            public long GpuJitter;

            /// <summary>
            /// How much longer than <c>gpuTime</c> frames take on the GPU on average, where few take much longer (exponentially spread).
            /// </summary>
            public long GpuTail;

            /// <summary>
            /// Up to how much later than asked the draw thread wakes up for each frame (evenly spread), as on a CPU in a deep idle state.
            /// </summary>
            public long WakeJitter;

            /// <summary>
            /// Returns how long after the planned start of the next frame an update frame finishes which is running then, or 0 when none is.
            /// </summary>
            public Func<long>? RunningUpdate;

            /// <summary>
            /// How many of the <see cref="RunningUpdate"/>s finished before the draw started, after its wait for them.
            /// </summary>
            public int UpdatesTaken, UpdatesNotTaken;
            public long LongestUpdateWait;

            /// <summary>
            /// Added to the CPU time of every frame, for example to simulate loading.
            /// </summary>
            public long ExtraDrawTime;

            /// <summary>
            /// Added to the GPU time of every frame, for example for a heavier scene.
            /// </summary>
            public long ExtraGpuTime;

            /// <summary>
            /// Shown frames whose age differs from the one before by more than 0.5 ms.
            /// </summary>
            public int AgeSteps;

            /// <summary>
            /// How long before each vblank the compositor takes the newest ready frame.
            /// </summary>
            public long LatchLead;

            /// <summary>
            /// Whether the compositor shows every frame, one per vblank, instead of only the newest.
            /// </summary>
            public bool ShowsEveryFrame;

            /// <summary>
            /// Whether the compositor reports <see cref="LatchLead"/> as its deadline with each shown frame.
            /// </summary>
            public bool ReportDeadline;

            /// <summary>
            /// The deadline to report instead of <see cref="LatchLead"/>, or 0.
            /// </summary>
            public long ReportedDeadline;

            public PacerStatistics Total;

            /// <summary>
            /// How long before its vblank the last shown frame started.
            /// </summary>
            public long LastAge => lastAge;

            private readonly long refresh, gpuTime, drawTime;
            private readonly bool readyReported;
            private readonly Random random = new Random(1);

            /// <summary>
            /// The frame each coming vblank will show. A newer frame ready for the same vblank replaces the older one.
            /// </summary>
            private readonly SortedList<long, ulong> pending = new SortedList<long, ulong>();

            private readonly List<(long At, ulong Frame)> readyReports = new List<(long, ulong)>();
            private readonly Dictionary<ulong, long> starts = new Dictionary<ulong, long>();
            private readonly Queue<long> gpuQueue = new Queue<long>();

            /// <summary>
            /// Vblanks taken by a frame which slipped to them.
            /// </summary>
            private readonly HashSet<long> taken = new HashSet<long>();

            private long now;
            private long gpuFree;
            private long lastAge = -1;

            public Simulation(double hz, long latchLead, long gpuTime, long drawTime, bool readyReported = true, long initialLead = 1_000_000)
            {
                refresh = (long)(second / hz);
                LatchLead = latchLead;
                this.gpuTime = gpuTime;
                this.drawTime = drawTime;
                this.readyReported = readyReported;
                Pacer = new FramePacer(readyReported, initialLead);
                now = refresh / 3;
            }

            public void Run(long duration)
            {
                long end = now + duration;

                while (now < end)
                {
                    deliver();

                    long start = Pacer.NextFrameStart(now);
                    if (start > now && WakeJitter > 0)
                        start += (long)(random.NextDouble() * WakeJitter);
                    long updateEnd = Pacer.NextPlan.Start + (RunningUpdate?.Invoke() ?? 0);
                    now = Math.Max(now, start);

                    long updateWait = 0;

                    if (RunningUpdate != null && updateEnd > now)
                    {
                        updateWait = Math.Min(updateEnd, Pacer.UpdateWaitEnd(now)) - now;
                        now += updateWait;

                        LongestUpdateWait = Math.Max(LongestUpdateWait, updateWait);

                        if (updateEnd > now)
                            UpdatesNotTaken++;
                        else
                            UpdatesTaken++;
                    }

                    Pacer.BeginFrame(now, updateWait);
                    long frameStart = now;

                    // Occasional slow frames, which are the frame's own fault.
                    now += drawTime + ExtraDrawTime + (random.Next(1000) == 0 ? 2 * ms : random.Next(200_000));

                    ulong frame = Pacer.BeforeSwap();

                    // Like a driver with two frames in flight: the swap waits until the GPU finished the frame before the previous one.
                    if (gpuQueue.Count == 2)
                        now = Math.Max(now, gpuQueue.Dequeue());

                    Pacer.AfterSwap(frame, now);
                    starts[frame] = frameStart;

                    long ready = Math.Max(now, gpuFree) + gpuTime + ExtraGpuTime + (GpuJitter > 0 ? (long)(random.NextDouble() * GpuJitter) : 0)
                                                                       - (GpuTail > 0 ? (long)(Math.Log(1 - random.NextDouble()) * GpuTail) : 0);
                    gpuFree = ready;
                    gpuQueue.Enqueue(ready);

                    if (readyReported)
                        readyReports.Add((ready, frame));

                    long vblank = (ready + LatchLead + refresh - 1) / refresh * refresh;
                    while (taken.Contains(vblank) || (ShowsEveryFrame && pending.Count > 0 && pending.Keys[^1] >= vblank))
                        vblank += refresh;

                    if (pending.TryGetValue(vblank, out ulong replaced))
                        discard(replaced);
                    pending[vblank] = frame;
                }

                deliver();
                collect();
            }

            /// <summary>
            /// Draws nothing for <paramref name="duration"/>, like an unfocused window.
            /// </summary>
            public void Pause(long duration)
            {
                now += duration;
                deliver();
            }

            private void discard(ulong frame)
            {
                Pacer.Discarded(frame);
                starts.Remove(frame);
            }

            private void deliver()
            {
                for (int i = 0; i < readyReports.Count; i++)
                {
                    if (readyReports[i].At > now)
                        continue;

                    Pacer.FrameReady(readyReports[i].Frame, readyReports[i].At);
                    readyReports.RemoveAt(i--);
                }

                while (pending.Count > 0 && pending.Keys[0] <= now)
                {
                    long vblank = pending.Keys[0];
                    ulong frame = pending.Values[0];
                    pending.RemoveAt(0);

                    if (random.NextDouble() < SlipChance)
                    {
                        // Like niri's direct scanout: the flip for this vblank completes a refresh late, so nothing new is shown at it,
                        // the frame takes the next vblank, and frames ready for that one wait for the one after.
                        if (pending.TryGetValue(vblank + refresh, out ulong next))
                        {
                            pending.Remove(vblank + refresh);
                            pending[vblank + 2 * refresh] = next;
                        }

                        pending[vblank + refresh] = frame;
                        taken.Add(vblank + refresh);
                        continue;
                    }

                    taken.Remove(vblank);

                    long age = vblank - starts[frame];
                    if (lastAge >= 0 && Math.Abs(age - lastAge) > ms / 2)
                        AgeSteps++;
                    lastAge = age;
                    starts.Remove(frame);

                    if (ReportDeadline)
                        Pacer.DeadlineReported(ReportedDeadline > 0 ? ReportedDeadline : LatchLead, vblank);
                    Pacer.Presented(frame, vblank, refresh, true);
                }

                collect();
            }

            private void collect()
            {
                var s = Pacer.Statistics;
                Pacer.Statistics = default;

                Total.Shown += s.Shown;
                Total.Made += s.Made;
                Total.Missed += s.Missed;
                Total.Early += s.Early;
                Total.CountedMisses += s.CountedMisses;
                Total.LateFrames += s.LateFrames;
                Total.Slips += s.Slips;
                Total.Repeats += s.Repeats;
                Total.SkippedRefreshes += s.SkippedRefreshes;
                Total.Discarded += s.Discarded;
            }
        }

        /// <summary>
        /// The frames which the simulation makes 2 ms slower (1 in 1000), one miss per 10 s by which the lead finds its limit, and a few more.
        /// </summary>
        private static double expectedRepeats(double hz, int seconds) => hz * seconds / 1000 + seconds / 10.0 + 10;

        [TestCase(180)]
        [TestCase(60)]
        [TestCase(144)]
        public void TestConvergesForLateCompositor(double hz)
        {
            // Takes frames 1.2 ms before the vblank.
            var sim = new Simulation(hz, 1200_000, 800_000, 500_000);
            sim.Run(30 * second);

            var before = sim.Total;
            sim.Run(5 * 60 * second);

            Assert.That(sim.Pacer.Lead, Is.InRange(1200_000, 2000_000), "lead");
            Assert.That(sim.Total.CountedMisses - before.CountedMisses, Is.LessThanOrEqualTo(60), "misses which raised the lead");
            Assert.That(sim.Total.Repeats - before.Repeats, Is.LessThan(expectedRepeats(hz, 5 * 60)), "repeats");
        }

        [TestCase(60)]
        [TestCase(180)]
        public void TestLateWakeUpsAreCovered(double hz)
        {
            // The draw thread wakes up to 0.7 ms late. The draw time counts from the planned start, so it covers that,
            // and frames are not late although the lead stays at the deadline.
            var sim = new Simulation(hz, 2 * ms, 800_000, 500_000) { WakeJitter = 700_000, ReportDeadline = true };
            sim.Run(30 * second);

            var before = sim.Total;
            sim.Run(5 * 60 * second);

            // The simulation makes 1 in 1000 frames 2 ms slower, which are late anyway. Measured from the actual start, 41% were late.
            long frames = (long)(hz * 5 * 60);
            Assert.That(sim.Total.LateFrames - before.LateFrames, Is.LessThanOrEqualTo(frames / 400), "late frames");
        }

        // With fewer frames per second, the draw time comes down more from frame to frame, which leaves less time to wait.
        [TestCase(180, 1, 0.7)]
        [TestCase(180, 10, 0.7)]
        [TestCase(60, 1, 0.4)]
        [TestCase(60, 10, 0.4)]
        public void TestFrameWaitsForARunningUpdateFrame(double hz, int framesPerPress, double expectedShare)
        {
            // Update frames which handle a press take 0.33 ms, and start 0.2 to 0.3 ms before the draw.
            var random = new Random(2);
            var sim = runWithUpdates(hz, () => random.Next(framesPerPress) == 0 ? 330_000 - random.NextInt64(200_000, 300_000) : 0);

            // Without the wait, none of them.
            Assert.That(sim.UpdatesTaken / (double)(sim.UpdatesTaken + sim.UpdatesNotTaken), Is.GreaterThan(expectedShare), "updates taken");
        }

        [TestCase(60)]
        [TestCase(180)]
        public void TestWaitForAnUpdateFrameWithAHitchIsShort(double hz)
        {
            var random = new Random(2);
            var sim = runWithUpdates(hz, () => random.Next(10) == 0 ? 5 * ms : 0);

            Assert.That(sim.UpdatesTaken, Is.Zero);
            Assert.That(sim.LongestUpdateWait, Is.InRange(1, 300_000), "wait");
        }

        /// <summary>
        /// Runs a simulation with update frames which are running when the draw should start,
        /// and checks that the waits for them do not make the pacer start frames earlier than without any.
        /// </summary>
        private static Simulation runWithUpdates(double hz, Func<long> runningUpdate)
        {
            var (free, freeDrawTime, freeLead) = run(null);
            var (waiting, waitingDrawTime, waitingLead) = run(runningUpdate);

            TestContext.WriteLine($"updates taken {waiting.UpdatesTaken}, not taken {waiting.UpdatesNotTaken}, late frames {free.Total.LateFrames} -> {waiting.Total.LateFrames}, "
                                  + $"repeats {free.Total.Repeats} -> {waiting.Total.Repeats}, draw time and margin {freeDrawTime / 1e6:0.000} -> {waitingDrawTime / 1e6:0.000} ms, "
                                  + $"lead {freeLead / 1e6:0.000} -> {waitingLead / 1e6:0.000} ms");

            Assert.That(waitingDrawTime, Is.LessThanOrEqualTo(freeDrawTime + 20_000), "draw time and margin");
            Assert.That(waitingLead, Is.LessThanOrEqualTo(freeLead + 20_000), "lead");

            return waiting;

            (Simulation sim, long drawTime, long lead) run(Func<long>? update)
            {
                var sim = new Simulation(hz, 1400_000, 100_000, 100_000)
                {
                    GpuTail = 30_000, WakeJitter = 60_000, ReportDeadline = true, RunningUpdate = update,
                };

                const int seconds = 10 * 60;
                long drawTime = 0, lead = 0;

                // Averages, as both go up and down all the time.
                for (int i = 0; i < seconds; i++)
                {
                    sim.Run(second);
                    drawTime += sim.Pacer.DrawTime + sim.Pacer.DrawMargin;
                    lead += sim.Pacer.Lead;
                }

                return (sim, drawTime / seconds, lead / seconds);
            }
        }

        [TestCase(45)]
        [TestCase(60)]
        [TestCase(180)]
        public void TestFramesSlightlySlowerThanTheRecentOnesAreRarelyLate(double hz)
        {
            // Each new slowest frame of the last seconds is late, as the draw time only follows it afterwards.
            var sim = new Simulation(hz, 1800_000, 600_000, 1000_000) { GpuTail = 150_000, ReportDeadline = true };
            sim.Run(60 * second);

            var before = sim.Total;
            sim.Run(10 * 60 * second);

            // The simulation makes 1 in 1000 frames 2 ms slower, which no reasonable margin covers.
            // The margin aims at one repeat per 60 s, and the lead at one per 10 s.
            double hitches = hz * 10 * 60 / 1000;
            Assert.That(sim.Total.Repeats - before.Repeats, Is.LessThan(hitches + 10 + 60), "repeats");
        }

        [Test]
        public void TestMarginComesDownWhenFramesGetEven()
        {
            var sim = new Simulation(60, 1800_000, 600_000, 1000_000) { GpuTail = 150_000, ReportDeadline = true };
            sim.Run(5 * 60 * second);
            long before = sim.Pacer.DrawMargin;
            Assert.That(before, Is.GreaterThan(250_000), "margin");

            sim.Pause(5 * 60 * second);
            sim.Run(1 * second);
            Assert.That(sim.Pacer.DrawMargin, Is.InRange(before - 100_000, before + 250_000), "margin after a break");

            sim.GpuTail = 0;
            sim.Run(5 * 60 * second);
            Assert.That(sim.Pacer.DrawMargin, Is.LessThan(before / 2), "margin with even frames");
        }

        [TestCase(45)]
        [TestCase(60)]
        public void TestMarginFollowsALighterScene(double hz)
        {
            // Like a map after the song select: the frames take less time, and vary less.
            var sim = new Simulation(hz, 1800_000, 600_000, 1000_000) { ExtraGpuTime = 4 * ms, GpuTail = 500_000, ReportDeadline = true };
            sim.Run(5 * 60 * second);
            long heavy = sim.Pacer.DrawMargin;
            Assert.That(heavy, Is.GreaterThan(1500_000), "margin in the heavy scene");

            sim.ExtraGpuTime = 0;
            sim.GpuTail = 100_000;
            sim.Run(5 * second);
            Assert.That(sim.Pacer.DrawMargin, Is.LessThan(heavy / 2), "margin in the light scene");

            var before = sim.Total;
            sim.Run(60 * second);
            Assert.That(sim.Total.Repeats - before.Repeats, Is.LessThan(hz * 60 / 1000 + 10), "repeats");
        }

        [Test]
        public void TestVaryingGpuTime()
        {
            // The GPU takes 0.8-2.3 ms per frame. The draw time covers that, and the lead and the margin only the compositor's 1.2 ms.
            var sim = new Simulation(180, 1200_000, 800_000, 500_000) { GpuJitter = 1500_000 };
            sim.Run(30 * second);

            var before = sim.Total;
            sim.Run(5 * 60 * second);

            Assert.That(sim.Pacer.Lead + sim.Pacer.DrawMargin, Is.InRange(1200_000, 2250_000), "lead and margin");
            Assert.That(sim.Total.CountedMisses - before.CountedMisses, Is.LessThanOrEqualTo(60), "misses which raised the lead");
            Assert.That(sim.Total.Repeats - before.Repeats, Is.LessThan(expectedRepeats(180, 5 * 60)), "repeats");
        }

        [Test]
        public void TestWithoutReadyTimesTheLeadCoversTheGpu()
        {
            // Frames count as ready when their swap returned, so the lead learns the GPU's 0.8 ms as well.
            var sim = new Simulation(180, 1200_000, 800_000, 500_000, readyReported: false);
            sim.Run(2 * 60 * second);
            Assert.That(sim.Pacer.Lead, Is.InRange(2000_000, 3000_000), "lead");
        }

        [Test]
        public void TestConvergesForCompositorWhichCompositesRightAfterVBlank()
        {
            // Takes frames 0.3 ms after the previous vblank.
            const double hz = 180;
            long refresh = (long)(second / hz);
            var sim = new Simulation(hz, refresh - 300_000, 800_000, 500_000);
            sim.Run(30 * second);

            var before = sim.Total;
            sim.Run(2 * 60 * second);

            Assert.That(sim.Pacer.Lead, Is.InRange(refresh - 500_000, refresh), "lead");
            Assert.That(sim.Total.Repeats - before.Repeats, Is.LessThan(expectedRepeats(hz, 2 * 60)), "repeats");
        }

        [Test]
        public void TestSlipsWhichDoNotDependOnTheLeadDoNotRaiseIt()
        {
            // About one slip per minute at 180 Hz, as seen with patched niri.
            var sim = new Simulation(180, 1200_000, 800_000, 500_000) { SlipChance = 1.0 / 10800 };
            sim.Run(20 * 60 * second);

            Assert.That(sim.Pacer.Lead, Is.InRange(1200_000, 2000_000), "lead");
        }

        [Test]
        public void TestSlowAndVaryingFramesDoNotPushTheLeadUp()
        {
            // Like an integrated GPU at 180 Hz: 2.7-3.7 ms per frame leave little room,
            // and frames which finish early must not land a refresh early.
            var sim = new Simulation(180, 1100_000, 2700_000, 500_000) { GpuJitter = 1000_000 };
            sim.Run(30 * second);
            Assert.That(sim.Pacer.KeepsUp, Is.True);

            var before = sim.Total;
            sim.Run(2 * 60 * second);

            Assert.That(sim.Pacer.Lead, Is.LessThan(2500_000), "lead");
            Assert.That(sim.Total.Early - before.Early, Is.Zero, "frames a refresh early");
            Assert.That(sim.Total.Repeats - before.Repeats, Is.LessThan(120), "repeats (only from frames slower than planned)");
        }

        [TestCase(180)]
        [TestCase(60)]
        public void TestReportedDeadlineSetsTheLeadWithoutMisses(double hz)
        {
            var reported = new Simulation(hz, 1600_000, 800_000, 500_000) { ReportDeadline = true };
            var learned = new Simulation(hz, 1600_000, 800_000, 500_000);
            reported.Run(10 * second);
            learned.Run(10 * second);

            // Without the deadline, the lead learns it from misses, from 1 ms.
            Assert.That(reported.Pacer.CompositorDeadline, Is.EqualTo(1600_000));
            Assert.That(reported.Pacer.Lead, Is.GreaterThanOrEqualTo(1600_000), "lead");
            Assert.That(reported.Total.Missed, Is.LessThanOrEqualTo(7), "missed frames");
            Assert.That(learned.Total.Missed, Is.GreaterThan(3 * reported.Total.Missed), "missed frames without the deadline");

            // Above the deadline, the lead still learns how late the frames are ready, at the usual rate of misses.
            reported.Run(5 * 60 * second);
            Assert.That(reported.Pacer.Lead, Is.InRange(1600_000, 2000_000), "lead");
            Assert.That(reported.Total.CountedMisses, Is.LessThanOrEqualTo(40), "misses which raised the lead");
        }

        [Test]
        public void TestMissesOfFramesReadyBeforeTheDeadlineDoNotRaiseTheLead()
        {
            // Many slips, too many to tell from recent hits.
            var sim = new Simulation(180, 1600_000, 800_000, 500_000) { ReportDeadline = true, SlipChance = 0.05 };
            sim.Run(60 * second);

            Assert.That(sim.Total.Slips, Is.GreaterThan(100), "slips");
            Assert.That(sim.Pacer.Lead, Is.InRange(1600_000, 2000_000), "lead");
        }

        [Test]
        public void TestLeadFollowsALowerDeadline()
        {
            var sim = new Simulation(180, 2500_000, 800_000, 500_000) { ReportDeadline = true };
            sim.Run(10 * second);
            Assert.That(sim.Pacer.Lead, Is.GreaterThanOrEqualTo(2500_000));

            // Like niri lowering its headroom: the deadline is followed at once, and what the lead learned above it comes down at its own pace.
            sim.LatchLead = 1200_000;
            sim.Run(2 * second);
            Assert.That(sim.Pacer.CompositorDeadline, Is.EqualTo(1200_000));
            sim.Run(30 * second);
            Assert.That(sim.Pacer.Lead, Is.LessThan(2000_000));
        }

        [TestCase(60)]
        [TestCase(180)]
        public void TestCatchesUpWithACompositorWhichShowsEveryFrame(double hz)
        {
            var simulation = new Simulation(hz, 700_000, 1_500_000, 200_000) { ShowsEveryFrame = true };
            simulation.Run(10 * second);

            for (int i = 0; i < 10; i++)
            {
                // A single frame far too late.
                simulation.ExtraGpuTime = (long)(second / hz);
                simulation.Run((long)(second / hz) / 2);
                simulation.ExtraGpuTime = 0;
                simulation.Run(5 * second);

                Assert.That(simulation.Pacer.Lead, Is.LessThan(3 * ms));
                Assert.That(simulation.LastAge, Is.LessThan(6 * ms * 60 / hz + 3 * ms));
            }

            Assert.That(simulation.Total.SkippedRefreshes, Is.InRange(1, 40));
        }

        [Test]
        public void TestOnlySlowFramesInARowStartFramesEarlier()
        {
            const long refresh = 5_555_556;
            var pacer = new FramePacer(readyTimesReported: true);
            long vblank = 100 * ms;
            ulong shown = 0;

            for (int i = 0; i < 400; i++)
                draw(ms);

            long usual = pacer.DrawTime;

            draw(1600_000);
            Assert.That(pacer.DrawTime, Is.LessThanOrEqualTo(usual), "after one slow frame");

            draw(ms);
            Assert.That(pacer.DrawTime, Is.LessThanOrEqualTo(usual), "after the next usual frame");

            draw(1600_000);
            draw(1400_000);
            Assert.That(pacer.DrawTime, Is.EqualTo(1400_000).Within(20_000), "after two slow frames");

            void draw(long time)
            {
                pacer.Presented(shown, vblank, refresh, true);
                long start = pacer.NextFrameStart(vblank + ms / 10);
                pacer.BeginFrame(start);
                shown = pacer.BeforeSwap();
                pacer.AfterSwap(shown, start + ms / 2);
                pacer.FrameReady(shown, start + time);
                vblank += refresh;
            }
        }

        [Test]
        public void TestTooLongLeadComesDown()
        {
            var sim = new Simulation(180, 1100_000, 800_000, 500_000, initialLead: 5 * ms);
            sim.Run(90 * second);
            Assert.That(sim.Pacer.Lead, Is.LessThan(1800_000));
        }

        [Test]
        public void TestKeepsPacingAfterAPause()
        {
            var sim = new Simulation(180, 1100_000, 1600_000, 150_000);
            sim.Run(5 * second);
            Assert.That(sim.Pacer.KeepsUp, Is.True);

            // A pause, after which nothing was measured for a while.
            sim.Pause(10 * second);
            sim.Run(150 * ms);
            Assert.That(sim.Pacer.KeepsUp, Is.True, "nothing measured");

            sim.Run(5 * second);
            Assert.That(sim.Pacer.KeepsUp, Is.True);
        }

        [Test]
        public void TestMissesAfterAPauseDoNotRaiseTheLead()
        {
            var pacer = new FramePacer(readyTimesReported: true);

            ulong first = pacer.BeforeSwap();
            pacer.AfterSwap(first, 1 * ms);
            pacer.FrameReady(first, 2 * ms);
            pacer.Presented(first, 5_556_000, 5_556_000, true);
            long lead = pacer.Lead;

            // The window was not focused, so nothing was paced for 20 s. The first paced frame after that misses.
            const long later = 20 * second;
            pacer.BeginFrame(pacer.NextFrameStart(later));
            ulong paced = pacer.BeforeSwap();
            pacer.AfterSwap(paced, later + 1 * ms);
            pacer.FrameReady(paced, later + 2 * ms);
            pacer.Presented(paced + 1, later + 50 * ms, 5_556_000, true);

            Assert.That(pacer.Statistics.Missed, Is.EqualTo(1));
            Assert.That(pacer.Lead, Is.EqualTo(lead));
        }

        [Test]
        public void TestFrequentCompositorSlipsDoNotRaiseTheLead()
        {
            // One slip every 5 s at 180 Hz, more often than the lead aims to miss, as niri's direct scanout did.
            var sim = new Simulation(180, 1100_000, 800_000, 500_000) { SlipChance = 1.0 / 900 };
            sim.Run(5 * 60 * second);

            Assert.That(sim.Pacer.Lead, Is.LessThan(1800_000), "lead");
            Assert.That(sim.Total.Slips, Is.GreaterThan(30), "slips recognised");
            Assert.That(sim.Total.CountedMisses, Is.LessThan(sim.Total.Slips), "misses which raised the lead");
        }

        [Test]
        public void TestLoadingHitchDoesNotRaiseTheLead()
        {
            var sim = new Simulation(180, 1200_000, 800_000, 500_000);
            sim.Run(60 * second);
            long leadBefore = sim.Pacer.Lead;

            sim.ExtraDrawTime = 50 * ms;
            sim.Run(1 * second);
            sim.ExtraDrawTime = 0;

            Assert.That(sim.Pacer.Lead, Is.LessThanOrEqualTo(leadBefore + 250_000), "lead");

            // Frames are ready long before planned while the draw time comes back down, and some land a refresh early.
            // That is the draw time's error, not the lead's.
            sim.Run(5 * second);
            Assert.That(sim.Pacer.Lead, Is.GreaterThanOrEqualTo(leadBefore - 500_000), "lead");
            Assert.That(sim.Pacer.DrawTime, Is.LessThan(2500_000), "draw time back down");
            Assert.That(sim.Pacer.KeepsUp, Is.True);
        }

        [TestCase(180)]
        [TestCase(60)]
        public void TestShortDeadlineJumpRaisesTheLeadOnlyBriefly(double hz)
        {
            // Like niri compositing for a moment when the scene changes: its deadline jumps from 1.2 ms to 5 ms before the vblank,
            // and comes back over 2 s.
            var sim = new Simulation(hz, 1200_000, 800_000, 500_000);
            sim.Run(60 * second);
            long leadBefore = sim.Pacer.Lead;

            sim.LatchLead = 5 * ms;
            sim.Run(1 * second);
            Assert.That(sim.Pacer.Lead, Is.GreaterThan(3 * ms), "lead follows the deadline");

            sim.LatchLead = 3 * ms;
            sim.Run(1 * second);
            sim.LatchLead = 1800_000;
            sim.Run(1 * second);
            sim.LatchLead = 1200_000;
            sim.Run(10 * second);

            Assert.That(sim.Pacer.Lead, Is.LessThan(leadBefore + 500_000), "lead back down");
        }

        [TestCase(180)]
        [TestCase(60)]
        public void TestLeadFollowsADeadlineWhichComesBackGradually(double hz)
        {
            // The deadline jumps to 5 ms, then comes back to 1.2 ms by 0.25 ms per second. Misses on the way pause the return but do not end it.
            var sim = new Simulation(hz, 1200_000, 800_000, 500_000);
            sim.Run(60 * second);
            long leadBefore = sim.Pacer.Lead;

            sim.LatchLead = 5 * ms;
            sim.Run(1 * second);

            var before = sim.Total;

            for (int i = 1; i <= 30; i++)
            {
                sim.LatchLead = Math.Max(1200_000, 5 * ms - i * 250_000);
                sim.Run(1 * second);
            }

            Assert.That(sim.Pacer.Lead, Is.LessThan(leadBefore + 500_000), "lead");
            Assert.That(sim.Total.CountedMisses - before.CountedMisses, Is.LessThanOrEqualTo(8), "misses which raised the lead");
        }

        [TestCase(180)]
        [TestCase(60)]
        public void TestLastingDeadlineJumpKeepsTheLead(double hz)
        {
            var sim = new Simulation(hz, 1200_000, 800_000, 500_000);
            sim.Run(60 * second);

            // Like a compositor which composites from now on instead of scanning out directly.
            sim.LatchLead = 3500_000;
            sim.Run(2 * second);

            var before = sim.Total;
            sim.Run(60 * second);

            Assert.That(sim.Pacer.Lead, Is.InRange(3500_000, 4300_000), "lead");
            Assert.That(sim.Total.CountedMisses - before.CountedMisses, Is.LessThanOrEqualTo(12), "misses which raised the lead");
        }

        [Test]
        public void TestHeavierSceneKeepsPacing()
        {
            // A light loading screen, then a song select which takes 4.2 ms per frame on the GPU.
            var sim = new Simulation(180, 1100_000, 700_000, 150_000);
            sim.Run(5 * second);
            Assert.That(sim.Pacer.KeepsUp, Is.True);

            sim.ExtraGpuTime = 3500_000;
            sim.Run(400 * ms);
            Assert.That(sim.Pacer.KeepsUp, Is.True, "a frame still fits into a refresh");

            var before = sim.Total;
            sim.Run(10 * second);
            Assert.That(sim.Pacer.KeepsUp, Is.True);
            Assert.That(sim.Total.Repeats - before.Repeats, Is.LessThan(20), "repeats");
        }

        [Test]
        public void TestFramesSlowerThanARefreshAreNotPaced()
        {
            // 6 ms on the GPU per frame at 180 Hz: waiting for a vblank would only drop frames.
            var sim = new Simulation(180, 1200_000, 6 * ms, 500_000);
            sim.Run(5 * second);
            Assert.That(sim.Pacer.KeepsUp, Is.False);
            Assert.That(sim.Pacer.NextIsPaced, Is.False);

            // Lighter frames are paced again.
            sim.ExtraGpuTime = -4 * ms;
            sim.Run(2 * second);
            Assert.That(sim.Pacer.KeepsUp, Is.True);
        }

        [Test]
        public void TestFrameNotShownAtItsVblankCountsAsMiss()
        {
            var pacer = new FramePacer(readyTimesReported: true);

            ulong first = pacer.BeforeSwap();
            pacer.AfterSwap(first, 1 * ms);
            pacer.FrameReady(first, 2 * ms);
            pacer.Presented(first, 5_556_000, 5_556_000, true);

            pacer.BeginFrame(pacer.NextFrameStart(6 * ms));
            ulong paced = pacer.BeforeSwap();
            pacer.AfterSwap(paced, 7 * ms);
            pacer.FrameReady(paced, 8 * ms);

            // Replaced by a newer frame, which was shown a refresh after the frame's vblank.
            pacer.Discarded(paced);
            Assert.That(pacer.Statistics.Missed, Is.Zero, "not known until a later vblank was shown");

            pacer.Presented(paced + 1, 16_668_000, 5_556_000, true);
            Assert.That(pacer.Statistics.Missed, Is.EqualTo(1));
            Assert.That(pacer.Statistics.Repeats, Is.EqualTo(1));
        }

        [Test]
        public void TestFrameShownARefreshEarlyLowersTheLead()
        {
            var pacer = new FramePacer(readyTimesReported: true);

            ulong first = pacer.BeforeSwap();
            pacer.AfterSwap(first, 1 * ms);
            pacer.FrameReady(first, 2 * ms);
            pacer.Presented(first, 5_556_000, 5_556_000, true);
            long lead = pacer.Lead;

            long start = pacer.NextFrameStart(6 * ms);
            pacer.BeginFrame(start);
            ulong paced = pacer.BeforeSwap();
            pacer.AfterSwap(paced, start + 100_000);
            pacer.FrameReady(paced, start + pacer.DrawTime);

            // Ready when planned for 11.1 ms, but the compositor took it a refresh before. Nothing new is shown at 11.1 ms.
            pacer.Presented(paced, 5_556_000, 5_556_000, true);
            pacer.Presented(paced + 1, 16_668_000, 5_556_000, true);

            Assert.That(pacer.Statistics.Early, Is.EqualTo(1));
            Assert.That(pacer.Statistics.Missed, Is.Zero);
            Assert.That(pacer.Lead, Is.LessThan(lead));
        }

        // The tolerance is 3% of the refresh, and at least 0.25 ms.
        [TestCase(5_556_000, 400_000, 1)]
        [TestCase(5_556_000, 100_000, 0)]
        [TestCase(16_668_000, 600_000, 1)]
        [TestCase(16_668_000, 400_000, 0)]
        public void TestFrameWhichDelaysItsVblankCountsAsMiss(long refresh, long late, int expected)
        {
            var pacer = new FramePacer(readyTimesReported: true);

            ulong first = pacer.BeforeSwap();
            pacer.AfterSwap(first, 1 * ms);
            pacer.FrameReady(first, 2 * ms);
            pacer.Presented(first, refresh, refresh, true);

            long start = pacer.NextFrameStart(refresh + 1 * ms);
            pacer.BeginFrame(start);
            ulong paced = pacer.BeforeSwap();
            pacer.AfterSwap(paced, start + 100_000);
            pacer.FrameReady(paced, start + pacer.DrawTime);

            // With VRR, the display waited for the frame instead of showing the previous one again.
            pacer.Presented(paced, 2 * refresh + late, refresh, true);

            Assert.That(pacer.Statistics.Missed, Is.EqualTo(expected));
            Assert.That(pacer.Statistics.Stretched, Is.EqualTo(expected));
            Assert.That(pacer.Statistics.Repeats, Is.Zero);
        }

        [Test]
        public void TestOutcomeWaitsForTheReadyTime()
        {
            var pacer = new FramePacer(readyTimesReported: true);

            ulong first = pacer.BeforeSwap();
            pacer.AfterSwap(first, 1 * ms);
            pacer.FrameReady(first, 2 * ms);
            pacer.Presented(first, 5_556_000, 5_556_000, true);

            pacer.BeginFrame(pacer.NextFrameStart(6 * ms));
            ulong paced = pacer.BeforeSwap();
            pacer.AfterSwap(paced, 7 * ms);

            // The presentation can be handled before the fence thread reported the frame.
            pacer.Presented(paced, 11_112_000, 5_556_000, true);
            Assert.That(pacer.Statistics.Made, Is.Zero);

            pacer.FrameReady(paced, 8 * ms);
            Assert.That(pacer.Statistics.Made, Is.EqualTo(1));
        }

        [Test]
        public void TestOldHitsAreForgottenWithoutMisses()
        {
            var sim = new Simulation(180, 1200_000, 800_000, 500_000) { ReportDeadline = true };
            sim.Run(60 * second);
            Assert.That(sim.Pacer.RememberedHits, Is.InRange(1, 181));
        }

        [TestCase(180, 2500, 3500)]
        [TestCase(180, 3500, 4000)]
        [TestCase(60, 9000, 11000)]
        public void TestFramesWhoseCpuAndGpuTimeTogetherExceedARefresh(double hz, long cpuMicroseconds, long gpuMicroseconds)
        {
            // Each fits into a refresh, so the frames keep up, but they must start more than a refresh before they are ready.
            var sim = new Simulation(hz, 1200_000, gpuMicroseconds * 1000, cpuMicroseconds * 1000);
            sim.Run(20 * second);
            var before = sim.Total;
            sim.Run(10 * second);

            Assert.That(sim.Pacer.KeepsUp, Is.True);
            Assert.That(sim.Total.Missed - before.Missed, Is.LessThan(hz * 10 / 50), "missed frames");
            Assert.That(sim.Total.Repeats - before.Repeats, Is.LessThan(hz * 10 / 50), "repeats");
            Assert.That(sim.LastAge, Is.LessThan((cpuMicroseconds + gpuMicroseconds) * 1000 + 3 * ms), "age of the shown frame");
        }

        [Test]
        public void TestLeadLearnsPastATooShortReportedDeadline([Values(60, 180)] double hz, [Values(1500_000, 2500_000)] long needed)
        {
            var sim = new Simulation(hz, needed, 800_000, 500_000) { ReportDeadline = true, ReportedDeadline = 1000_000 };
            sim.Run(20 * second);
            Assert.That(sim.Pacer.Lead, Is.GreaterThan(needed - 250_000), "lead");

            var before = sim.Total;
            sim.Run(60 * second);
            Assert.That(sim.Total.Missed - before.Missed, Is.LessThan(hz * 60 / 50), "missed frames");

            // Once the reported deadline is enough, the lead comes back down to it.
            sim.LatchLead = 1000_000;
            sim.Run(3 * 60 * second);
            Assert.That(sim.Pacer.Lead, Is.LessThan(1500_000), "lead after the deadline was enough");
        }

        [Test]
        public void TestNotPacedWithoutTiming()
        {
            var pacer = new FramePacer();
            Assert.That(pacer.NextFrameStart(123), Is.EqualTo(123));
            Assert.That(pacer.NextIsPaced, Is.False);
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
            pacer.NextFrameStart(6 * ms);
            Assert.That(pacer.NextIsPaced, Is.True);

            for (int i = 0; i < 4; i++)
            {
                Assert.That(pacer.IsTearing, Is.False);
                frame = pacer.BeforeSwap();
                pacer.AfterSwap(frame, (7 + i) * ms);
                pacer.Presented(frame, (8 + i) * ms, 0, false);
            }

            Assert.That(pacer.IsTearing, Is.True);
            Assert.That(pacer.Active, Is.False);
            Assert.That(pacer.NextFrameStart(12 * ms), Is.EqualTo(12 * ms));
            Assert.That(pacer.NextIsPaced, Is.False);

            frame = pacer.BeforeSwap();
            pacer.AfterSwap(frame, 13 * ms);
            pacer.Presented(frame, 16 * ms, 5_556_000, true);
            Assert.That(pacer.IsTearing, Is.False);
            Assert.That(pacer.Active, Is.True);
        }

        [Test]
        public void TestKeepsPacingWhenOnlyLateFramesTear()
        {
            const long refresh = 10 * ms;
            var pacer = new FramePacer();
            ulong frame = pacer.BeforeSwap();
            pacer.AfterSwap(frame, 1 * ms);
            pacer.Presented(frame, refresh, refresh, true);

            for (int i = 2; i < 20; i++)
            {
                bool late = i % 3 != 0;
                long start = pacer.NextFrameStart((i - 1) * refresh + 1 * ms);
                Assert.That(pacer.NextIsPaced, Is.True);
                Assert.That(pacer.NextPlan.Vblank, Is.EqualTo(i * refresh));

                pacer.BeginFrame(start);
                frame = pacer.BeforeSwap();
                pacer.AfterSwap(frame, late ? i * refresh + 1 * ms : start + 1 * ms);
                pacer.Presented(frame, late ? i * refresh + 2 * ms : i * refresh, late ? 0 : refresh, !late);

                if (late)
                    Assert.That(pacer.Statistics.Missed, Is.GreaterThan(0));
                Assert.That(pacer.IsTearing, Is.False);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TestLateFramesWhichTearDoNotStartFramesEarlier(bool tears)
        {
            const long refresh = 10 * ms;
            const long deadline = 1500_000;
            var pacer = new FramePacer();
            ulong frame = pacer.BeforeSwap();
            pacer.AfterSwap(frame, 1 * ms);
            pacer.FrameReady(frame, 1 * ms);
            pacer.Presented(frame, refresh, refresh, true);

            for (int i = 2; i < 1000; i++)
            {
                long vblank = i * refresh;
                pacer.DeadlineReported(deadline, vblank - refresh);
                long start = pacer.NextFrameStart(vblank - refresh + 1 * ms);
                pacer.BeginFrame(start);
                frame = pacer.BeforeSwap();

                bool late = i > 200 && i % 20 == 0;
                long ready = late ? pacer.NextPlan.Vblank - deadline + 300_000 : start + 2 * ms;
                pacer.AfterSwap(frame, ready);
                pacer.FrameReady(frame, ready);

                if (!late)
                    pacer.Presented(frame, vblank, refresh, true);
                else if (tears)
                    pacer.Presented(frame, vblank + 100_000, 0, false);
                else
                {
                    pacer.Presented(frame, vblank + refresh, refresh, true);
                    i++;
                }
            }

            Assert.That(pacer.Statistics.Missed, Is.GreaterThan(20));
            Assert.That(pacer.Lead, Is.EqualTo(deadline));
            Assert.That(pacer.DrawMargin, tears ? Is.Zero : Is.GreaterThan(0));
        }

        [Test]
        [Explicit]
        public void Trace()
        {
            var sim = new Simulation(180, 1100_000, 2700_000, 500_000) { GpuJitter = 1000_000 };

            for (int i = 0; i < 20; i++)
            {
                var before = sim.Total;
                int steps = sim.AgeSteps;
                sim.Run(15 * second);
                var t = sim.Total;
                TestContext.Out.WriteLine($"{(i + 1) * 15,4}s {(sim.Pacer.KeepsUp ? "paced" : "not paced")} lead {sim.Pacer.Lead / 1000,5} draw {sim.Pacer.DrawTime / 1000,5} "
                                          + $"missed {t.Missed - before.Missed,3} (raised {t.CountedMisses - before.CountedMisses,2}, late {t.LateFrames - before.LateFrames,2}) "
                                          + $"repeats {t.Repeats - before.Repeats} age steps {sim.AgeSteps - steps}");
            }
        }
    }
}
