// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Audio.Sample;
using osu.Framework.Platform;
using osu.Framework.Threading;

namespace osu.Framework.Tests.Visual.Audio
{
    public partial class TestSceneSampleChannels : FrameworkTestScene
    {
        [Resolved]
        private ISampleStore sampleStore { get; set; }

        [Resolved]
        private GameHost host { get; set; }

        private Sample sample;

        [BackgroundDependencyLoader]
        private void load()
        {
            sample = sampleStore.Get("long.mp3");
        }

        [Test]
        public void TestPlay()
        {
            AddStep("play sample", () => sample.Play());
        }

        [Test]
        public void TestDoesNotRestart()
        {
            SampleChannel channel = null;

            AddStep("play channel 1 sample", () => channel = sample.Play());
            AddUntilStep("wait for channel 1 to end", () => !channel.Playing);
            AddStep("play channel 1 again", () =>
            {
                try
                {
                    channel.Play();
                }
                catch (ObjectDisposedException)
                {
                }
            });

            int audioFrames = 0;
            AddStep("begin tracking audio frames", () =>
            {
                audioFrames = 0;

                ScheduledDelegate del = null;
                del = host.AudioThread.Scheduler.AddDelayed(() =>
                {
                    // ReSharper disable once AccessToModifiedClosure
                    if (++audioFrames >= 2)
                        del?.Cancel();
                }, 0, true);
            });

            AddUntilStep("wait for two audio frames", () => audioFrames >= 2);
            AddAssert("channel 1 not playing", () => !channel.Playing);
        }

        [Test]
        public void TestChannelReusedAfterPlaybackFinished()
        {
            SampleChannel channel = null;

            AddStep("play channel 1 sample", () => channel = sample.Play());
            AddUntilStep("wait for channel 1 to end", () => !channel.Playing);

            int audioFrames = 0;
            AddStep("begin tracking audio frames", () =>
            {
                audioFrames = 0;

                ScheduledDelegate del = null;
                del = host.AudioThread.Scheduler.AddDelayed(() =>
                {
                    // ReSharper disable once AccessToModifiedClosure
                    if (++audioFrames >= 2)
                        del?.Cancel();
                }, 0, true);
            });

            AddUntilStep("wait for two audio frames", () => audioFrames >= 2);
            AddAssert("channel 1 not disposed", () => !channel.IsDisposed);
            AddAssert("channel 1 returned again", () => sample.GetChannel(), () => Is.SameAs(channel));
            AddAssert("channel 1 not played", () => !channel.Played);

            AddStep("play channel 1 again", () => channel.Play());
            AddAssert("channel 1 playing", () => channel.Playing);
            AddStep("stop channel 1", () => channel.Stop());
        }

        [Test]
        public void TestChannelWithAdjustmentsNotReused()
        {
            SampleChannel channel = null;

            AddStep("play channel 1 sample", () =>
            {
                channel = sample.GetChannel();
                channel.Frequency.Value = 2;
                channel.Play();
            });
            AddUntilStep("wait for channel 1 to end", () => !channel.Playing);
            AddUntilStep("channel 1 disposed", () => channel.IsDisposed);
            AddAssert("new channel returned", () => sample.GetChannel(), () => Is.Not.SameAs(channel));
        }

        [Test]
        public void TestPlayLoopingSample()
        {
            SampleChannel channel = null;
            AddStep("play sample", () =>
            {
                channel = sample.GetChannel();
                channel.Looping = true;
                channel.Play();
            });

            AddWaitStep("wait for loop", 20);
            AddAssert("still playing", () => channel.Playing);
            AddStep("stop playing", () => channel.Stop());
        }

        [Test]
        public void TestTogglePlayingManualFree()
        {
            SampleChannel channel = null;
            AddStep("play sample", () =>
            {
                channel = sample.GetChannel();
                channel.ManualFree = true;
                channel.Play();
            });

            AddStep("stop channel", () => channel.Stop());
            AddStep("start channel", () => channel.Play());
            AddAssert("still playing", () => channel.Playing);
            AddStep("dispose channel", () => channel.Dispose());
        }

        [Test]
        public void TestManualFreeChannelNotReused()
        {
            SampleChannel channel = null;

            AddStep("play sample", () =>
            {
                channel = sample.GetChannel();
                channel.ManualFree = true;
                channel.Play();
            });
            AddUntilStep("wait for channel to end", () => !channel.Playing);
            AddAssert("new channel returned", () => sample.GetChannel(), () => Is.Not.SameAs(channel));
            AddStep("dispose channel", () => channel.Dispose());
        }

        [Test]
        public void TestSampleWithNoReferenceDisposedAfterPlaybackFinished()
        {
            var sampleRef = new WeakReference<Sample>(null);

            AddStep("play sample", () =>
            {
                var sample2 = sampleStore.Get("long.mp3");

                sampleRef.SetTarget(sample2);
                sample2.Play();
            });

            AddUntilStep("reference lost", () =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                return !sampleRef.TryGetTarget(out _);
            });
        }
    }
}
