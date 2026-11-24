// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Threading.Tasks;

namespace osu.Framework.Audio.Mixing
{
    /// <summary>
    /// An audio channel which plays audio. Audio channels can be routed into different mixers via <see cref="IAudioMixer.Add"/>.
    /// </summary>
    public interface IAudioChannel
    {
        /// <summary>
        /// A name identifying this sample internally.
        /// </summary>
        string Name { get; }

        /// <summary>
        /// The mixer in which all audio produced by this channel should be routed into.
        /// </summary>
        internal AudioMixer? Mixer { get; set; }

        /// <summary>
        /// Enqueues an action with a state object to be performed on the audio thread as part of this channel.
        /// </summary>
        /// <param name="action">The action to perform.</param>
        /// <param name="state">The object to pass to <paramref name="action"/>.</param>
        internal void EnqueueAction(Action<object> action, object state);
    }
}
