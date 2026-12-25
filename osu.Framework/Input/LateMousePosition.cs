// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Threading;
using osu.Framework.Input.Handlers;
using osu.Framework.Input.StateChanges;
using osuTK;

namespace osu.Framework.Input
{
    /// <summary>
    /// Tracks the mouse movement between <see cref="Handlers.Mouse.MouseHandler"/> and <see cref="UserInputManager"/>.
    /// </summary>
    /// <remarks>
    /// Each update frame replaces the base position with the one it arrived at, so the two can not drift apart.
    /// </remarks>
    internal class LateMousePosition : ILateMousePosition
    {
        private readonly Func<Vector2, Vector2> confine;

        private readonly Lock movementLock = new Lock();

        private Vector2? applied;

        /// <summary>
        /// Movement which the update thread collected, but did not finish applying.
        /// </summary>
        private Movement collected;

        /// <summary>
        /// Movement which the update thread did not collect.
        /// </summary>
        private Movement pending;

        /// <param name="confine">Limits a changed position in the same way as <see cref="UserInputManager"/>. Called from any thread.</param>
        public LateMousePosition(Func<Vector2, Vector2> confine)
        {
            this.confine = confine;
        }

        // only the update thread writes this, so it can read it without the lock.
        public Vector2? Applied => applied;

        public Vector2? Latest
        {
            get
            {
                Vector2 position;
                Movement first, second;

                lock (movementLock)
                {
                    if (applied == null)
                        return null;

                    position = applied.Value;
                    first = collected;
                    second = pending;
                }

                return second.ApplyTo(first.ApplyTo(position, confine), confine);
            }
        }

        public void Enqueue(PendingInputQueue queue, MousePositionAbsoluteInput input)
        {
            lock (movementLock)
            {
                pending = new Movement { Absolute = input.Position };
                queue.Enqueue(input);
            }
        }

        public void Enqueue(PendingInputQueue queue, MousePositionRelativeInput input)
        {
            lock (movementLock)
            {
                pending.Delta += input.Delta;
                queue.Enqueue(input);
            }
        }

        /// <summary>
        /// Collects all inputs of the mouse. <see cref="Commit"/> has to follow once they are applied.
        /// </summary>
        public void Collect(Action<List<IInput>> collect, List<IInput> inputs)
        {
            lock (movementLock)
            {
                collect(inputs);
                collected = pending;
                pending = default;
            }
        }

        /// <param name="position">The position after applying the collected inputs, or <c>null</c> if the mouse does not control it.</param>
        public void Commit(Vector2? position)
        {
            lock (movementLock)
            {
                applied = position;
                collected = default;
            }
        }

        /// <summary>
        /// Movement in the form to which <see cref="InputManager"/> merges it: at most one absolute position, then a sum of relative movement.
        /// </summary>
        private struct Movement
        {
            public Vector2? Absolute;
            public Vector2 Delta;

            public readonly Vector2 ApplyTo(Vector2 position, Func<Vector2, Vector2> confine)
            {
                // inputs which do not change the position do not confine it either.
                if (Absolute != null && Absolute != position)
                    position = confine(Absolute.Value);

                if (Delta != Vector2.Zero)
                    position = confine(position + Delta);

                return position;
            }
        }
    }
}
