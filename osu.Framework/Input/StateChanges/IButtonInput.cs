// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Framework.Input.StateChanges
{
    /// <summary>
    /// Marks an <see cref="IInput"/> which presses or releases buttons, such as keys or mouse buttons.
    /// </summary>
    internal interface IButtonInput
    {
        /// <summary>
        /// Whether this presses at least one button.
        /// </summary>
        bool HasPress { get; }
    }
}
