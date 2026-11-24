// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using osu.Framework.Audio.Mixing;
using osu.Framework.Bindables;

namespace osu.Framework.Audio.Sample
{
    public abstract class Sample : AudioCollectionManager<SampleChannel>, ISample
    {
        public const int DEFAULT_CONCURRENCY = 2;

        public string Name { get; }

        /// <summary>
        /// The most channels which are kept for reuse after they finished playing.
        /// </summary>
        private const int max_reused_channels = 8;

        /// <summary>
        /// Channels which finished playing, to be returned by <see cref="GetChannel"/> again.
        /// Only accessed under a lock of itself.
        /// </summary>
        private readonly Stack<SampleChannel> reusableChannels = new Stack<SampleChannel>(max_reused_channels);

        private readonly Action<SampleChannel> onChannelPlay;

        protected Sample(string name)
        {
            Name = name;
            onChannelPlay = onPlay;
        }

        public abstract double Length { get; }

        public Bindable<int> PlaybackConcurrency { get; } = new Bindable<int>(DEFAULT_CONCURRENCY);

        internal Action<Sample> OnPlay;

        public SampleChannel Play()
        {
            var channel = GetChannel();
            channel.Play();
            return channel;
        }

        /// <summary>
        /// Retrieves a channel for a unique playback of this <see cref="Sample"/>.
        /// </summary>
        /// <remarks>
        /// A channel which is not <see cref="SampleChannel.ManualFree"/> may be returned again by a later call once it stops playing.
        /// Do not use such a channel after it stops playing.
        /// </remarks>
        public SampleChannel GetChannel()
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            SampleChannel channel;

            lock (reusableChannels)
                reusableChannels.TryPop(out channel);

            if (channel == null)
                channel = CreateChannel();
            else
            {
                channel.WaitingForReuse = false;

                if (((IAudioChannel)channel).Mixer?.IsDisposed != false)
                    OnChannelReused(channel);
            }

            channel.OnPlay = onChannelPlay;
            return channel;
        }

        private void onPlay(SampleChannel channel)
        {
            AddItem(channel);
            OnPlay?.Invoke(this);
        }

        public override bool IsAlive => base.IsAlive && (HasPendingActions || Items.Count > 0);

        /// <summary>
        /// Creates a unique playback of this <see cref="Sample"/>.
        /// </summary>
        /// <returns>The <see cref="SampleChannel"/> for the playback.</returns>
        protected abstract SampleChannel CreateChannel();

        /// <summary>
        /// Prepares a channel which is reused while its mixer is gone.
        /// </summary>
        protected virtual void OnChannelReused(SampleChannel channel)
        {
        }

        protected override void ItemRemoved(SampleChannel item)
        {
            base.ItemRemoved(item);

            // SampleChannels are removed when they're no longer playing (see SampleChannel.IsAlive).
            // They need to be disposed or reused at this point when automatic cleanup is requested (the default).

            if (item.IsDisposed || item.ManualFree)
                return;

            // The channel is no longer updated as an item, so perform actions which were enqueued after it stopped
            // (such as a Stop()) before it can play again.
            item.Update();

            if (!IsDisposed && !item.IsDisposed && !item.IsAlive && item.Reset())
            {
                lock (reusableChannels)
                {
                    if (reusableChannels.Count < max_reused_channels)
                    {
                        item.WaitingForReuse = true;
                        reusableChannels.Push(item);
                        return;
                    }
                }
            }

            if (!item.IsDisposed)
            {
                item.Dispose();
                item.Update();
            }
        }

        protected override void Dispose(bool disposing)
        {
            lock (reusableChannels)
            {
                while (reusableChannels.TryPop(out var channel))
                {
                    channel.Dispose();
                    channel.Update();
                }
            }

            base.Dispose(disposing);
        }
    }
}
