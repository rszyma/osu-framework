// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Threading;
using NUnit.Framework;
using osu.Framework.Platform;
using osu.Framework.Platform.Linux.Native;
using osu.Framework.Platform.Linux.Wayland;
using osu.Framework.Timing;

namespace osu.Framework.Tests.Timing
{
    [TestFixture]
    public class UpdateFrameWaitTest
    {
        private const long us = 1_000;
        private const long ms = 1_000_000;

        [Test]
        public void TestWaitEndsWithTheUpdateFrame()
        {
            var sleep = new TestSleep();
            var wait = new UpdateFrameWait(sleep, () => sleep.Now);
            sleep.At(100 * us, wait.FrameFinished);

            wait.FrameStarted();
            Assert.That(wait.Wait(0, 300 * us), Is.EqualTo(100 * us));
        }

        [Test]
        public void TestWaitIsLimited()
        {
            var sleep = new TestSleep();
            var wait = new UpdateFrameWait(sleep, () => sleep.Now);

            wait.FrameStarted();
            Assert.That(wait.Wait(0, 300 * us), Is.EqualTo(300 * us));
        }

        [Test]
        public void TestNoWaitWithoutARunningUpdateFrame()
        {
            var sleep = new TestSleep();
            var wait = new UpdateFrameWait(sleep, () => sleep.Now);

            Assert.That(wait.Wait(0, 300 * us), Is.Zero);
            wait.FrameStarted();
            Assert.That(wait.Wait(0, 0), Is.Zero);
            wait.FrameFinished();
            Assert.That(wait.Wait(0, 300 * us), Is.Zero);
        }

        [Test]
        public void TestWaitIgnoresAnEarlierWake()
        {
            var sleep = new TestSleep();
            var wait = new UpdateFrameWait(sleep, () => sleep.Now);
            sleep.At(100 * us, wait.FrameFinished);

            sleep.Wake();
            wait.FrameStarted();
            Assert.That(wait.Wait(0, 300 * us), Is.EqualTo(100 * us));
        }

        [Test]
        public void TestWaitDoesNotGoOnForTheNextUpdateFrame()
        {
            var sleep = new TestSleep();
            var wait = new UpdateFrameWait(sleep, () => sleep.Now);

            sleep.At(100 * us, () =>
            {
                wait.FrameFinished();
                wait.FrameStarted();
            });

            wait.FrameStarted();
            Assert.That(wait.Wait(0, 300 * us), Is.EqualTo(100 * us));
        }

        [Test]
        [Platform("Linux")]
        public void TestNoWakeIsLostBetweenThreads()
        {
            using var wait = new UpdateFrameWait(WakeableNativeSleep.Create()!, WaylandFramePacing.Now);

            bool stop = false;

            var update = new Thread(() =>
            {
                var random = new Random(1);

                while (!Volatile.Read(ref stop))
                {
                    wait.FrameStarted();
                    Thread.SpinWait(random.Next(200));
                    wait.FrameFinished();
                    Thread.SpinWait(random.Next(20));
                }
            });

            update.Start();

            long longest = 0;
            long allocatedBefore = 0;

            for (int i = 0; i < 100_000; i++)
            {
                // The first ones compile the code.
                if (i == 1000)
                    allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

                long now = WaylandFramePacing.Now();
                longest = Math.Max(longest, wait.Wait(now, now + 5000 * ms) - now);
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            Volatile.Write(ref stop, true);
            update.Join();

            // A lost wake would wait for the whole 5 s.
            Assert.That(longest, Is.LessThan(4000 * ms));
            Assert.That(allocated, Is.LessThan(1000));
        }

        /// <summary>
        /// Moves its own time forward instead of sleeping, and runs an action of the update thread on the way.
        /// </summary>
        private class TestSleep : IWakeableSleep
        {
            public long Now { get; private set; }

            public bool LastSleepWoken { get; private set; }

            private bool wakeRequested;
            private long actionTime;
            private Action? action;

            public void At(long time, Action action)
            {
                actionTime = time;
                this.action = action;
            }

            public bool Sleep(TimeSpan duration)
            {
                long end = Now + duration.Ticks * 100;

                if (!wakeRequested && action != null && actionTime <= end)
                {
                    Now = actionTime;
                    action();
                    action = null;
                }

                LastSleepWoken = wakeRequested;
                wakeRequested = false;

                if (!LastSleepWoken)
                    Now = end;

                return true;
            }

            public void Wake() => wakeRequested = true;

            public void Dispose()
            {
            }
        }
    }
}
