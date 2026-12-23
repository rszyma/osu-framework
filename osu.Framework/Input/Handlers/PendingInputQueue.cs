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
        private readonly ConcurrentQueue<(IInput input, long enqueueTime)> queue = new ConcurrentQueue<(IInput input, long enqueueTime)>();

        /// <summary>
        /// The least time between enqueueing an input and dequeueing it.
        /// </summary>
        public TimeSpan Delay { get; init; }

        /// <summary>
        /// Invoked after a button input (such as a key or a mouse button) is enqueued, on the thread which enqueued it.
        /// Not invoked with a <see cref="Delay"/>, as the input cannot be dequeued yet.
        /// </summary>
        internal Action? ButtonInputEnqueued;

        public int Count => queue.Count;

        public bool IsEmpty => queue.IsEmpty;

        public void Enqueue(IInput input)
        {
            queue.Enqueue((input, Stopwatch.GetTimestamp()));

            if (input is IButtonInput && Delay == TimeSpan.Zero)
                ButtonInputEnqueued?.Invoke();
        }

        public bool TryDequeue([MaybeNullWhen(false)] out IInput input)
        {
            if (Delay > TimeSpan.Zero && (!queue.TryPeek(out var next) || Stopwatch.GetElapsedTime(next.enqueueTime) < Delay))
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
