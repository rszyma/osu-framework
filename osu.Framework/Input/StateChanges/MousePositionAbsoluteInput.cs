// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Input.StateChanges.Events;
using osu.Framework.Input.States;
using osuTK;

namespace osu.Framework.Input.StateChanges
{
    /// <summary>
    /// Denotes an absolute change of mouse position.
    /// Pointing devices such as tablets provide absolute input.
    /// </summary>
    /// <remarks>
    /// This is the first input received from any pointing device.
    /// </remarks>
    public class MousePositionAbsoluteInput : IInput, IPooledInput
    {
        private bool pooled;

        /// <summary>
        /// Rents an input from a pool. The <see cref="InputManager"/> which applies it returns it to the pool.
        /// </summary>
        internal static MousePositionAbsoluteInput Rent(Vector2 position)
        {
            var input = InputPool<MousePositionAbsoluteInput>.Get();
            input.pooled = true;
            input.Position = position;
            return input;
        }

        void IPooledInput.Release()
        {
            if (pooled)
                InputPool<MousePositionAbsoluteInput>.Return(this);
        }

        /// <summary>
        /// The position which will be assigned to the current position.
        /// </summary>
        public Vector2 Position;

        public void Apply(InputState state, IInputStateChangeHandler handler)
        {
            var mouse = state.Mouse;

            if (!mouse.IsPositionValid || mouse.Position != Position)
            {
                var lastPosition = mouse.IsPositionValid ? mouse.Position : Position;
                mouse.IsPositionValid = true;
                mouse.LastSource = this;
                mouse.Position = Position;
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
