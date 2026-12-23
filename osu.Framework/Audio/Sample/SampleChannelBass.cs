// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Threading;
using ManagedBass;
using osu.Framework.Audio.Mixing.Bass;
using osu.Framework.Audio.Track;
using osu.Framework.Extensions.ObjectExtensions;
using osu.Framework.Threading;

namespace osu.Framework.Audio.Sample
{
    internal sealed class SampleChannelBass : SampleChannel, IBassAudioChannel
    {
        private readonly SampleBass sample;
        private volatile int channel;

        /// <summary>
        /// Whether the channel is currently playing.
        /// </summary>
        /// <remarks>
        /// This is set to <c>true</c> immediately upon <see cref="Play"/>, but the channel may not be audibly playing yet.
        /// </remarks>
        public override bool Playing
        {
            get
            {
                // When short samples loop (especially within mixers), there's a small window where the ChannelIsActive state could be Stopped.
                // In order to not provide a "stale" value here, we'll not trust the internal playing state from BASS.
                if (Looping && userRequestedPlay)
                    return true;

                return playing || enqueuedPlaybackStart;
            }
        }

        private volatile bool playing;

        /// <summary>
        /// <c>true</c> if the user last called <see cref="Play"/>.
        /// <c>false</c> if the user last called <see cref="Stop"/>.
        /// </summary>
        private volatile bool userRequestedPlay;

        /// <summary>
        /// Whether the playback start has been enqueued.
        /// </summary>
        private volatile bool enqueuedPlaybackStart;

        /// <summary>
        /// The update frame which played this channel last, for <see cref="AudioThread.SampleStartLog"/>. 0 when unknown.
        /// </summary>
        private long playedInUpdateFrame;

        private long playedAt;

        public override bool Looping
        {
            get => base.Looping;
            set
            {
                base.Looping = value;
                EnqueueAction(applyLoopFlag);
            }
        }

        private bool hasChannel => channel != 0;

        public override ChannelAmplitudes CurrentAmplitudes => (bassAmplitudeProcessor ??= new BassAmplitudeProcessor(this)).CurrentAmplitudes;

        private readonly BassRelativeFrequencyHandler relativeFrequencyHandler;
        private BassAmplitudeProcessor? bassAmplitudeProcessor;

        // Cached, so that playing a reused channel does not allocate.
        private readonly Action playAction;
        private readonly Action stopAction;
        private readonly Action applyLoopFlag;
        private readonly Action ensureChannelAction;

        /// <summary>
        /// Creates a new <see cref="SampleChannelBass"/>.
        /// </summary>
        /// <param name="sample">The <see cref="SampleBass"/> to create the channel from.</param>
        public SampleChannelBass(SampleBass sample)
            : base(sample.Name)
        {
            this.sample = sample;

            playAction = () =>
            {
                long updateFrame = Interlocked.Exchange(ref playedInUpdateFrame, 0);

                if (playInternal())
                {
                    playing = true;

                    if (updateFrame > 0)
                        AudioThread.SampleStartLog?.SampleStarted(updateFrame, Volatile.Read(ref playedAt));
                }

                enqueuedPlaybackStart = false;
            };

            stopAction = () =>
            {
                stopInternal();
                playing = false;
            };

            applyLoopFlag = () =>
            {
                if (hasChannel)
                    Bass.ChannelFlags(channel, Looping ? BassFlags.Loop : BassFlags.Default, BassFlags.Loop);
            };

            ensureChannelAction = createChannel;

            relativeFrequencyHandler = new BassRelativeFrequencyHandler
            {
                FrequencyChangedToZero = stopInternal,
                FrequencyChangedFromZero = () =>
                {
                    // Only unpause if the channel has been played by the user.
                    if (userRequestedPlay)
                        playInternal();
                },
            };

            ensureChannel();
        }

        protected override void UpdateState()
        {
            if (hasChannel)
            {
                switch (bassMixer.ChannelIsActive(this))
                {
                    case PlaybackState.Playing:
                    // Stalled counts as playing, as playback will continue once more data has streamed in.
                    case PlaybackState.Stalled:
                    // The channel is in a "paused" state via zero-frequency. It should be marked as playing even if it's in a paused state internally.
                    case PlaybackState.Paused when userRequestedPlay:
                        playing = true;
                        break;

                    default:
                        playing = false;
                        break;
                }
            }
            else
            {
                // Channel doesn't exist - a rare case occurring as a result of device updates.
                playing = false;
            }

            base.UpdateState();

            bassAmplitudeProcessor?.Update();
        }

        public override void Play()
        {
            // Check if this channel is disposed first to not set enqueuedPlaybackStart to true, as it makes Playing true.
            EnsureAvailable();

            userRequestedPlay = true;

            // Pin Playing and IsAlive to true so that the channel isn't killed by the next update. This is only reset after playback is started.
            enqueuedPlaybackStart = true;

            // Bring this channel alive, allowing it to receive updates.
            base.Play();

            if (AudioThread.SampleStartLog is ISampleStartLog log)
            {
                Volatile.Write(ref playedAt, Stopwatch.GetTimestamp());
                Volatile.Write(ref playedInUpdateFrame, log.CurrentUpdateFrame);
            }

            EnqueueAction(playAction);

            // Start the playback in the next frame of the audio thread at once, rather than up to a frame later.
            AudioThread.RequestFrame();
        }

        public override void Stop()
        {
            userRequestedPlay = false;

            base.Stop();

            EnqueueAction(stopAction);
        }

        internal override bool Reset()
        {
            // The amplitude processor reads from the channel handle.
            if (bassAmplitudeProcessor != null || !ResetPlaybackState())
                return false;

            // The next playback gets a new handle (see playInternal()).
            if (hasChannel)
            {
                if (Mixer is BassAudioMixer mixer)
                    mixer.FreeStream(this);
                else
                    Bass.StreamFree(channel);

                channel = 0;
            }

            playing = false;
            userRequestedPlay = false;
            enqueuedPlaybackStart = false;
            ((IBassAudioChannel)this).MixerChannelPaused = true;
            return true;
        }

        internal override void OnStateChanged()
        {
            base.OnStateChanged();

            if (!hasChannel)
                return;

            Bass.ChannelSetAttribute(channel, ChannelAttribute.Volume, AggregateVolume.Value);
            Bass.ChannelSetAttribute(channel, ChannelAttribute.Pan, AggregateBalance.Value);
            relativeFrequencyHandler.SetFrequency(AggregateFrequency.Value);
        }

        private bool playInternal()
        {
            // Channel may have been freed via UpdateDevice().
            ensureChannel();

            if (!hasChannel)
                return false;

            // Ensure state is correct before starting.
            InvalidateState();

            // Bass will restart the sample if it has reached its end. This behavior isn't desirable so block locally.
            // Unlike TrackBass, sample channels can't have sync callbacks attached, so the stopped state is used instead
            // to indicate the natural stoppage of a sample as a result of having reaching the end.
            if (Played && bassMixer.ChannelIsActive(this) == PlaybackState.Stopped)
                return false;

            if (relativeFrequencyHandler.IsFrequencyZero)
                return true;

            return bassMixer.ChannelPlay(this);
        }

        private void stopInternal()
        {
            if (hasChannel)
                bassMixer.ChannelPause(this);
        }

        private void ensureChannel() => EnqueueAction(ensureChannelAction);

        private void createChannel()
        {
            if (hasChannel)
                return;

            BassFlags flags = BassFlags.SampleChannelStream | BassFlags.Decode;

            // While this shouldn't cause issues, we've had a small subset of users reporting issues on windows.
            // To keep things working let's only apply to other platforms until we know more.
            // See https://github.com/ppy/osu/issues/18652.
            if (RuntimeInfo.OS != RuntimeInfo.Platform.Windows)
                flags |= BassFlags.AsyncFile;

            channel = Bass.SampleGetChannel(sample.SampleId, flags);

            if (!hasChannel)
                return;

            EnqueueAction(applyLoopFlag);

            relativeFrequencyHandler.SetChannel(channel);
        }

        #region Mixing

        private BassAudioMixer bassMixer => (BassAudioMixer)Mixer.AsNonNull();

        bool IBassAudioChannel.IsActive => IsAlive;

        int IBassAudioChannel.Handle => channel;

        bool IBassAudioChannel.MixerChannelPaused { get; set; } = true;

        BassAudioMixer IBassAudioChannel.Mixer => bassMixer;

        #endregion

        protected override void Dispose(bool disposing)
        {
            if (IsDisposed)
                return;

            if (hasChannel)
            {
                bassMixer.StreamFree(this);
                channel = 0;
            }

            playing = false;

            base.Dispose(disposing);
        }
    }
}
