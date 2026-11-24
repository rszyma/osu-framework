// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using osu.Framework.Input.StateChanges;

namespace osu.Framework.Input.Handlers
{
    /// <summary>
    /// The inputs which an <see cref="InputHandler"/> received and the input manager did not collect yet.
    /// </summary>
    public class PendingInputQueue
    {
        private readonly ConcurrentQueue<IInput> queue = new ConcurrentQueue<IInput>();

        /// <summary>
        /// Invoked after a button input (such as a key or a mouse button) is enqueued, on the thread which enqueued it.
        /// </summary>
        internal Action? ButtonInputEnqueued;

        public int Count => queue.Count;

        public bool IsEmpty => queue.IsEmpty;

        public void Enqueue(IInput input)
        {
            queue.Enqueue(input);

            if (input is IButtonInput)
                ButtonInputEnqueued?.Invoke();
        }

        public bool TryDequeue([MaybeNullWhen(false)] out IInput input) => queue.TryDequeue(out input);
    }
}
