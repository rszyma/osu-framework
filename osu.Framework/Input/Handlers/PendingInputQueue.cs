// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using osu.Framework.Input.StateChanges;

namespace osu.Framework.Input.Handlers
{
    /// <summary>
    /// The inputs which an <see cref="InputHandler"/> received and the input manager did not collect yet.
    /// </summary>
    public class PendingInputQueue
    {
        private readonly ConcurrentQueue<(IInput input, long dueTime)> queue = new ConcurrentQueue<(IInput input, long dueTime)>();

        /// <summary>
        /// The least time between enqueueing an input and dequeueing it.
        /// </summary>
        public TimeSpan Delay { get; init; }

        /// <summary>
        /// Invoked after a button input (such as a key or a mouse button) is enqueued, on the thread which enqueued it.
        /// Receives the <see cref="Stopwatch"/> timestamp from which on the input can be dequeued.
        /// </summary>
        internal Action<long>? ButtonInputEnqueued;

        public int Count => queue.Count;

        public bool IsEmpty => queue.IsEmpty;

        public void Enqueue(IInput input)
        {
            long dueTime = Stopwatch.GetTimestamp() + (long)(Delay.TotalSeconds * Stopwatch.Frequency);

            queue.Enqueue((input, dueTime));

            if (input is IButtonInput)
                ButtonInputEnqueued?.Invoke(dueTime);
        }

        public bool TryDequeue([MaybeNullWhen(false)] out IInput input)
        {
            if (Delay > TimeSpan.Zero && (!queue.TryPeek(out var next) || Stopwatch.GetTimestamp() < next.dueTime))
            {
                input = null;
                return false;
            }

            bool dequeued = queue.TryDequeue(out var item);
            input = item.input;
            return dequeued;
        }
    }
}
