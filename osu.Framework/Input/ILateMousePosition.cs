// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osuTK;

namespace osu.Framework.Input
{
    /// <summary>
    /// Provides the mouse position including the movement which the update thread did not handle yet,
    /// so that a cursor can be drawn where the mouse is at the time of drawing.
    /// </summary>
    /// <remarks>
    /// Cached by the host when the environment variable OSU_FRAMEWORK_LATE_CURSOR is 1.
    /// </remarks>
    public interface ILateMousePosition
    {
        /// <summary>
        /// The screen-space mouse position after the inputs of the current update frame.
        /// <c>null</c> when something else than the mouse controls the position, such as a tablet or touch.
        /// </summary>
        /// <remarks>Only for the update thread.</remarks>
        Vector2? Applied { get; }

        /// <summary>
        /// The screen-space mouse position which the update thread would arrive at if it handled all received movement now.
        /// <c>null</c> when something else than the mouse controls the position, such as a tablet or touch.
        /// </summary>
        /// <remarks>Can be read from any thread.</remarks>
        Vector2? Latest { get; }
    }
}
