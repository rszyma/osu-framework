// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using osu.Framework.Audio.Mixing;
using osu.Framework.Audio.Sample;
using osu.Framework.Bindables;

namespace osu.Framework.Graphics.Audio
{
    /// <summary>
    /// A <see cref="SampleChannel"/> wrapper to allow insertion in the draw hierarchy to allow transforms, lifetime management etc.
    /// </summary>
    public partial class DrawableSample : DrawableAudioWrapper, ISample
    {
        /// <summary>
        /// The channels which this sample returned and which are not disposed.
        /// </summary>
        /// <remarks>
        /// <see cref="Sample"/> reuses its channels, so this stays small.
        /// It holds strong references, as a weak reference would allocate for each playback.
        /// </remarks>
        private readonly List<SampleChannel> channels = new List<SampleChannel>();

        private readonly ISample sample;

        /// <summary>
        /// Construct a new drawable sample instance.
        /// </summary>
        /// <param name="sample">The audio sample to wrap.</param>
        /// <param name="disposeSampleOnDisposal">Whether the sample should be automatically disposed on drawable disposal/expiry.</param>
        public DrawableSample(ISample sample, bool disposeSampleOnDisposal = true)
            : base(sample, disposeSampleOnDisposal)
        {
            this.sample = sample;

            Name = sample.Name;

            PlaybackConcurrency.BindTo(sample.PlaybackConcurrency);
        }

        public SampleChannel Play()
        {
            var channel = GetChannel();
            channel.Play();
            return channel;
        }

        public SampleChannel GetChannel()
        {
            var channel = sample.GetChannel();

            if (!channels.Contains(channel))
            {
                channels.RemoveAll(static c => c.IsDisposed);
                channels.Add(channel);
            }

            mixer?.Add(channel);

            return channel;
        }

        string ISample.Name => sample.Name;

        public double Length => sample.Length;

        public Bindable<int> PlaybackConcurrency { get; } = new Bindable<int>(Sample.DEFAULT_CONCURRENCY);

        private IAudioMixer? mixer;

        protected override void OnMixerChanged(ValueChangedEvent<IAudioMixer> mixer)
        {
            base.OnMixerChanged(mixer);

            this.mixer = mixer.NewValue;

            foreach (var channel in channels)
            {
                mixer.OldValue?.Remove(channel);
                mixer.NewValue?.Add(channel);
            }
        }
    }
}
