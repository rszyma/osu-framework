// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Extensions;
using osu.Framework.Platform.Linux.Native;

namespace osu.Framework.Tests.Platform
{
    [TestFixture]
    [Platform("Linux")]
    public class WakeableNativeSleepTest
    {
        [Test]
        public void TestSleepWithoutWakeTakesFullDuration()
        {
            using var sleep = WakeableNativeSleep.Create();
            Assert.That(sleep, Is.Not.Null);

            var stopwatch = Stopwatch.StartNew();
            Assert.That(sleep!.Sleep(TimeSpan.FromMilliseconds(20)), Is.True);

            Assert.That(stopwatch.Elapsed.TotalMilliseconds, Is.GreaterThanOrEqualTo(20));
        }

        [Test]
        public void TestWakeEndsSleepEarly()
        {
            using var sleep = WakeableNativeSleep.Create();
            Assert.That(sleep, Is.Not.Null);

            var stopwatch = Stopwatch.StartNew();
            var wake = Task.Delay(50).ContinueWith(_ => sleep!.Wake());

            Assert.That(sleep!.Sleep(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(stopwatch.Elapsed.TotalSeconds, Is.LessThan(5));

            wake.WaitSafely();
        }

        [Test]
        public void TestWakeBeforeSleepEndsNextSleepOnly()
        {
            using var sleep = WakeableNativeSleep.Create();
            Assert.That(sleep, Is.Not.Null);

            sleep!.Wake();
            sleep.Wake();

            var stopwatch = Stopwatch.StartNew();
            sleep.Sleep(TimeSpan.FromSeconds(10));
            Assert.That(stopwatch.Elapsed.TotalSeconds, Is.LessThan(5));

            stopwatch.Restart();
            sleep.Sleep(TimeSpan.FromMilliseconds(20));
            Assert.That(stopwatch.Elapsed.TotalMilliseconds, Is.GreaterThanOrEqualTo(20));
        }

        [Test]
        public void TestWakeAtEndsSleepAtThatTime([Values] bool whileSleeping)
        {
            using var sleep = WakeableNativeSleep.Create();
            Assert.That(sleep, Is.Not.Null);

            long due = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 5;
            var wake = Task.Delay(whileSleeping ? 50 : 0).ContinueWith(_ => sleep!.WakeAt(due));

            if (!whileSleeping)
                wake.WaitSafely();

            var stopwatch = Stopwatch.StartNew();
            Assert.That(sleep!.Sleep(TimeSpan.FromSeconds(10)), Is.True);

            Assert.That(Stopwatch.GetTimestamp(), Is.GreaterThanOrEqualTo(due));
            Assert.That(stopwatch.Elapsed.TotalSeconds, Is.LessThan(5));
            Assert.That(sleep.LastSleepWoken, Is.True);

            wake.WaitSafely();
        }

        [Test]
        public void TestEachWakeAtEndsASleep()
        {
            using var sleep = WakeableNativeSleep.Create();
            Assert.That(sleep, Is.Not.Null);

            long first = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10;
            long second = first + Stopwatch.Frequency / 10;

            sleep!.WakeAt(first);
            sleep.WakeAt(second);

            foreach (long due in new[] { first, second })
            {
                sleep.Sleep(TimeSpan.FromSeconds(10));
                Assert.That(Stopwatch.GetTimestamp(), Is.GreaterThanOrEqualTo(due));
                Assert.That(sleep.LastSleepWoken, Is.True);
            }

            sleep.Sleep(TimeSpan.FromMilliseconds(20));
            Assert.That(sleep.LastSleepWoken, Is.False);
        }

        [Test]
        public void TestWakeAtAfterTheSleepDoesNotEndItEarly()
        {
            using var sleep = WakeableNativeSleep.Create();
            Assert.That(sleep, Is.Not.Null);

            sleep!.WakeAt(Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10);

            var stopwatch = Stopwatch.StartNew();
            sleep.Sleep(TimeSpan.FromMilliseconds(20));

            Assert.That(stopwatch.Elapsed.TotalMilliseconds, Is.GreaterThanOrEqualTo(20));
            Assert.That(sleep.LastSleepWoken, Is.False);
        }

        [Test]
        public void TestWakeAfterDisposeDoesNothing()
        {
            var sleep = WakeableNativeSleep.Create();
            Assert.That(sleep, Is.Not.Null);

            sleep!.Dispose();
            Assert.DoesNotThrow(() => sleep.Wake());
        }
    }
}
