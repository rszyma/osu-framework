// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;
using osu.Framework.Platform;
using osu.Framework.Timing;

namespace osu.Framework.Tests.Clocks
{
    [TestFixture]
    public class ThrottledFrameClockTest
    {
        [Test]
        public void TestFrameAfterWakeKeepsNormalInterval()
        {
            var sleep = new TestWakeableSleep();

            var clock = new ThrottledFrameClock
            {
                MaximumUpdateHz = 50,
                CustomSleep = sleep,
            };

            for (int i = 0; i < 3; i++)
                clock.ProcessFrame();

            clock.Wake();
            clock.ProcessFrame();

            Assert.That(sleep.Requested[^1], Is.GreaterThan(10), "the woken sleep should have been requested at about the normal interval");

            clock.ProcessFrame();

            // With the woken sleep counted as an error to make up for, this sleep would be about 40 ms.
            Assert.That(sleep.Requested[^1], Is.LessThan(25));
        }

        [Test]
        public void TestOversleepIsStillMadeUp()
        {
            var sleep = new TestWakeableSleep();

            var clock = new ThrottledFrameClock
            {
                MaximumUpdateHz = 50,
                CustomSleep = sleep,
            };

            clock.ProcessFrame();

            sleep.ExtraMilliseconds = 10;
            clock.ProcessFrame();
            sleep.ExtraMilliseconds = 0;

            clock.ProcessFrame();

            // The frame which slept 10 ms too long is made up for in the next one.
            Assert.That(sleep.Requested[^1], Is.LessThan(15));
        }

        private class TestWakeableSleep : IWakeableSleep
        {
            public readonly List<double> Requested = new List<double>();

            public double ExtraMilliseconds;

            private bool wakeRequested;

            public bool LastSleepWoken { get; private set; }

            public bool Sleep(TimeSpan duration)
            {
                Requested.Add(duration.TotalMilliseconds);

                LastSleepWoken = wakeRequested;
                wakeRequested = false;

                if (!LastSleepWoken)
                    Thread.Sleep(duration + TimeSpan.FromMilliseconds(ExtraMilliseconds));

                return true;
            }

            public void Wake() => wakeRequested = true;

            public void Dispose()
            {
            }
        }
    }
}
