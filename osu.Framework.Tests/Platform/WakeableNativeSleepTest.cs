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
        public void TestWakeAfterDisposeDoesNothing()
        {
            var sleep = WakeableNativeSleep.Create();
            Assert.That(sleep, Is.Not.Null);

            sleep!.Dispose();
            Assert.DoesNotThrow(() => sleep.Wake());
        }
    }
}
