// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using osu.Framework.Audio.Mixing;
using osu.Framework.Statistics;
using osu.Framework.Audio.Track;

namespace osu.Framework.Audio.Sample
{
    public abstract class SampleChannel : AdjustableAudioComponent, ISampleChannel, IAudioChannel
    {
        internal Action<SampleChannel>? OnPlay;

        public string Name { get; }

        protected SampleChannel(string name)
        {
            Name = name;
        }

        public virtual void Play()
        {
            EnsureAvailable();

            Played = true;
            OnPlay?.Invoke(this);
        }

        public virtual void Stop()
        {
        }

        protected override void UpdateState()
        {
            FrameStatistics.Increment(StatisticsCounterType.SChannels);
            base.UpdateState();
        }

        public bool Played { get; private set; }

        public abstract bool Playing { get; }

        private bool looping;

        public virtual bool Looping
        {
            get => looping;
            set => looping = value;
        }

        /// <summary>
        /// Resets this channel after it stopped playing, so that it can be played again as a new playback.
        /// Always called on the audio thread.
        /// </summary>
        /// <returns>Whether the channel was reset. If <c>false</c>, it cannot be reused and is disposed instead.</returns>
        internal virtual bool Reset() => false;

        /// <summary>
        /// Whether this channel was reset and waits for its sample to return it again.
        /// </summary>
        internal volatile bool WaitingForReuse;

        /// <summary>
        /// Throws if this channel is disposed, or stopped and waits for reuse.
        /// A channel which stopped playing is not restarted.
        /// </summary>
        protected void EnsureAvailable() => ObjectDisposedException.ThrowIf(IsDisposed || WaitingForReuse, this);

        /// <summary>
        /// Resets the state of <see cref="SampleChannel"/> for <see cref="Reset"/>.
        /// </summary>
        /// <returns>Whether the state could be reset.</returns>
        protected bool ResetPlaybackState()
        {
            // The adjustment bindables may have been bound or changed by the user of the channel.
            if (AdjustmentsUsed)
                return false;

            Played = false;
            OnPlay = null;
            looping = false;
            return true;
        }

        public override bool IsAlive => ManualFree ? base.IsAlive : base.IsAlive && Playing;

        public virtual ChannelAmplitudes CurrentAmplitudes { get; } = ChannelAmplitudes.Empty;

        #region Mixing

        protected virtual AudioMixer? Mixer { get; set; }

        AudioMixer? IAudioChannel.Mixer
        {
            get => Mixer;
            set => Mixer = value;
        }

        void IAudioChannel.EnqueueAction(Action<object> action, object state) => EnqueueAction(action, state);

        #endregion

        public bool ManualFree { get; set; }

        protected override void Dispose(bool disposing)
        {
            if (!IsDisposed)
                Stop();

            base.Dispose(disposing);
        }
    }
}
