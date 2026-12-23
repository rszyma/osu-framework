// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;
using osu.Framework.Input.Handlers;
using osu.Framework.Input.StateChanges;
using osuTK.Input;

namespace osu.Framework.Tests.Input
{
    [TestFixture]
    public class PendingInputQueueTest
    {
        [Test]
        public void TestWithoutDelay()
        {
            int wakes = 0;
            var queue = new PendingInputQueue { ButtonInputEnqueued = _ => wakes++ };
            var press = new KeyboardKeyInput(Key.Z, true);

            Assert.That(queue.TryDequeue(out _), Is.False);

            queue.Enqueue(press);

            Assert.That(wakes, Is.EqualTo(1));
            Assert.That(queue.TryDequeue(out var input), Is.True);
            Assert.That(input, Is.SameAs(press));
            Assert.That(queue.TryDequeue(out _), Is.False);
        }

        [Test]
        public void TestDelayHoldsInputsInOrder()
        {
            var delay = TimeSpan.FromMilliseconds(200);
            var queue = new PendingInputQueue { Delay = delay };
            var press = new KeyboardKeyInput(Key.Z, true);
            var release = new KeyboardKeyInput(Key.Z, false);

            long start = Stopwatch.GetTimestamp();
            queue.Enqueue(press);
            queue.Enqueue(release);

            Assert.That(queue.TryDequeue(out _), Is.False);
            Assert.That(queue.Count, Is.EqualTo(2));

            Assert.That(dequeue(queue), Is.SameAs(press));
            Assert.That(Stopwatch.GetElapsedTime(start), Is.GreaterThanOrEqualTo(delay));
            Assert.That(dequeue(queue), Is.SameAs(release));
            Assert.That(queue.IsEmpty, Is.True);
        }

        [Test]
        public void TestDelayedInputCanBeDequeuedAtTheReportedTime()
        {
            var delay = TimeSpan.FromMilliseconds(50);
            long dueTime = 0;
            var queue = new PendingInputQueue { Delay = delay, ButtonInputEnqueued = time => dueTime = time };

            long start = Stopwatch.GetTimestamp();
            queue.Enqueue(new KeyboardKeyInput(Key.Z, true));

            Assert.That(Stopwatch.GetElapsedTime(start, dueTime), Is.GreaterThanOrEqualTo(delay));

            SpinWait.SpinUntil(() => Stopwatch.GetTimestamp() >= dueTime);
            Assert.That(queue.TryDequeue(out _), Is.True);
        }

        [Test]
        public void TestReportsWhenDequeuedPressesWereEnqueued([Values(0, 50)] int delay)
        {
            var arrivals = new List<long>();
            var queue = new PendingInputQueue { Delay = TimeSpan.FromMilliseconds(delay), ButtonPressDequeued = arrivals.Add };

            long before = Stopwatch.GetTimestamp();
            queue.Enqueue(new KeyboardKeyInput(Key.Z, true));
            long after = Stopwatch.GetTimestamp();
            queue.Enqueue(new KeyboardKeyInput(Key.Z, false));
            queue.Enqueue(new MousePositionAbsoluteInput());

            Assert.That(arrivals, Is.Empty);

            for (int i = 0; i < 3; i++)
                dequeue(queue);

            Assert.That(arrivals, Has.Count.EqualTo(1));
            Assert.That(arrivals[0], Is.InRange(before, after));
        }

        private static IInput? dequeue(PendingInputQueue queue)
        {
            IInput? input = null;
            SpinWait.SpinUntil(() => queue.TryDequeue(out input), 5000);
            return input;
        }
    }
}
