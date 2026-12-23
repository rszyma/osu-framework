// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

namespace osu.Framework.Audio.Sample
{
    /// <summary>
    /// Records how long it takes from the update frame which plays a sample until the audio thread starts it.
    /// </summary>
    internal interface ISampleStartLog
    {
        /// <summary>
        /// When the current update frame started, or 0 when it is not known or this is not the update thread.
        /// </summary>
        long CurrentUpdateFrame { get; }

        /// <summary>
        /// The audio thread started a sample. The next write to the sound card has it.
        /// </summary>
        /// <param name="updateFrame">The <see cref="CurrentUpdateFrame"/> in which it was played.</param>
        /// <param name="played">The <see cref="System.Diagnostics.Stopwatch"/> timestamp at which it was played.</param>
        void SampleStarted(long updateFrame, long played);
    }
}
