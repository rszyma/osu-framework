// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Input.States;
using osuTK;

namespace osu.Framework.Input.StateChanges.Events
{
    public class MousePositionChangeEvent : InputStateChangeEvent
    {
        /// <summary>
        /// The last mouse position.
        /// </summary>
        public Vector2 LastPosition { get; private set; }

        public MousePositionChangeEvent(InputState state, IInput input, Vector2 lastPosition)
            : base(state, input)
        {
            LastPosition = lastPosition;
        }

        /// <summary>
        /// Prepares this event to be raised again for the same state and input.
        /// </summary>
        internal MousePositionChangeEvent Reset(Vector2 lastPosition)
        {
            LastPosition = lastPosition;
            return this;
        }
    }
}
