// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Framework.Platform
{
    /// <summary>
    /// An <see cref="INativeSleep"/> which another thread can end early.
    /// </summary>
    internal interface IWakeableSleep : INativeSleep
    {
        /// <summary>
        /// Ends the current sleep, or the next one if no sleep is in progress.
        /// </summary>
        void Wake();

        /// <summary>
        /// Whether <see cref="Wake"/> ended the last sleep.
        /// </summary>
        bool LastSleepWoken { get; }
    }
}
