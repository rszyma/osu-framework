// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;
using osu.Framework.Platform.Linux.Native;

namespace osu.Framework.Tests.Platform
{
    [TestFixture]
    [Platform("Linux")]
    public class ThreadTimesTest
    {
        [Test]
        public void TestSleepIsNeither()
        {
            var start = read();
            Thread.Sleep(100);
            var times = read() - start;

            Assert.That(times.Cpu + times.Waited, Is.LessThan(50_000_000));
        }

        [Test]
        public void TestWorkIsCpuOrWaiting()
        {
            var start = read();
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 100)
                Thread.SpinWait(100);

            var times = read() - start;

            Assert.That(times.Cpu, Is.GreaterThan(0));
            Assert.That(times.Cpu + times.Waited, Is.InRange(80_000_000, watch.Elapsed.TotalNanoseconds + 5_000_000));
        }

        [Test]
        public void TestGarbageCollection()
        {
            var start = read();
            GC.Collect();

            Assert.That((read() - start).Collected, Is.GreaterThan(0));
        }

        [Test]
        public void TestDoesNotAllocate()
        {
            read();

            var watch = Stopwatch.StartNew();
            long before = GC.GetAllocatedBytesForCurrentThread();

            for (int i = 0; i < 10000; i++)
                ThreadTimes.Read();

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            watch.Stop();

            Assert.That(allocated, Is.Zero);
            TestContext.Out.WriteLine($"{watch.Elapsed.TotalMicroseconds / 10000:0.00} us per reading");
        }

        private static ThreadTimes read()
        {
            var times = ThreadTimes.Read();
            Assert.That(times, Is.Not.Null);
            return times!.Value;
        }
    }
}
