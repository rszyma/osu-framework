// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Input.StateChanges.Events;
using osu.Framework.Input.States;
using osuTK;

namespace osu.Framework.Input.StateChanges
{
    /// <summary>
    /// Denotes a relative change of mouse position.
    /// Pointing devices such as mice provide relative positional input.
    /// </summary>
    public class MousePositionRelativeInput : IInput, IPooledInput
    {
        private bool pooled;

        /// <summary>
        /// Rents an input from a pool. The <see cref="InputManager"/> which applies it returns it to the pool.
        /// </summary>
        internal static MousePositionRelativeInput Rent(Vector2 delta)
        {
            var input = InputPool<MousePositionRelativeInput>.Get();
            input.pooled = true;
            input.Delta = delta;
            return input;
        }

        void IPooledInput.Release()
        {
            if (pooled)
                InputPool<MousePositionRelativeInput>.Return(this);
        }

        /// <summary>
        /// The change in position. This will be added to the current position.
        /// When the current position is not valid, no changes will be made.
        /// </summary>
        public Vector2 Delta;

        public void Apply(InputState state, IInputStateChangeHandler handler)
        {
            var mouse = state.Mouse;

            if (mouse.IsPositionValid && Delta != Vector2.Zero)
            {
                var lastPosition = mouse.Position;
                mouse.Position += Delta;
                mouse.LastSource = this;
                handler.HandleInputStateChange(getChangeEvent(state, lastPosition));
            }
        }

        private MousePositionChangeEvent? changeEvent;

        /// <summary>
        /// Reuses one event per input instance, so applying the input does not allocate.
        /// </summary>
        private MousePositionChangeEvent getChangeEvent(InputState state, Vector2 lastPosition)
        {
            if (changeEvent == null || changeEvent.State != state)
                return changeEvent = new MousePositionChangeEvent(state, this, lastPosition);

            return changeEvent.Reset(lastPosition);
        }
    }
}
