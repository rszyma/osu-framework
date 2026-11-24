// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Threading;
using NUnit.Framework;
using osu.Framework.Platform.Linux.Native;

namespace osu.Framework.Tests.Platform
{
    [TestFixture]
    [Platform("Linux")]
    public class SchedulerSliceTest
    {
        [Test]
        public void TestSliceAppliesToCallingThreadOnly()
        {
            TimeSpan? before = SchedulerSlice.GetForCurrentThread();
            TimeSpan? inThread = null;
            bool accepted = false;

            TimeSpan? inChildThread = null;

            var thread = new Thread(() =>
            {
                accepted = SchedulerSlice.TrySetForCurrentThread(TimeSpan.FromMilliseconds(0.5));
                inThread = SchedulerSlice.GetForCurrentThread();

                // Threads created afterwards must not inherit the slice.
                var child = new Thread(() => inChildThread = SchedulerSlice.GetForCurrentThread());
                child.Start();
                child.Join();
            });

            thread.Start();
            thread.Join();

            Assert.That(accepted, Is.True);
            Assert.That(inThread, Is.EqualTo(TimeSpan.FromMilliseconds(0.5)));
            // The child gets the default slice, which is longer than 0.5 ms (and may differ from the slice of this test's thread).
            Assert.That(inChildThread, Is.Not.EqualTo(TimeSpan.FromMilliseconds(0.5)));
            Assert.That(SchedulerSlice.GetForCurrentThread(), Is.EqualTo(before));
        }

        [Test]
        public void TestInheritableSliceAppliesToChildThreads()
        {
            TimeSpan? inChildThread = null;
            bool accepted = false;

            var thread = new Thread(() =>
            {
                accepted = SchedulerSlice.TrySetForCurrentThread(TimeSpan.FromMilliseconds(0.5), inheritable: true);

                var child = new Thread(() => inChildThread = SchedulerSlice.GetForCurrentThread());
                child.Start();
                child.Join();
            });

            thread.Start();
            thread.Join();

            Assert.That(accepted, Is.True);
            Assert.That(inChildThread, Is.EqualTo(TimeSpan.FromMilliseconds(0.5)));
        }
    }
}
