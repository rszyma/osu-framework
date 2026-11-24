// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Threading;
using NUnit.Framework;
using osu.Framework.Audio;
using osu.Framework.Audio.Track;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Audio;
using osu.Framework.Graphics.Containers;
using osu.Framework.Testing;
using osu.Framework.Tests.Visual;

namespace osu.Framework.Tests.Audio
{
    [HeadlessTest]
    public partial class DrawableAudioWrapperTest : FrameworkTestScene
    {
        [Test]
        public void TestAdjustmentsPreservedOnOwnedComponentAfterRemoval()
        {
            TrackVirtual track = null!;
            SlowDisposingDrawableAudioWrapper wrapper = null!;

            AddStep("add slow disposing wrapper for owned track",
                () => Child = wrapper = new SlowDisposingDrawableAudioWrapper(track = new TrackVirtual(1000)));
            AddStep("mute wrapper", () => wrapper.AddAdjustment(AdjustableProperty.Volume, new BindableDouble()));
            AddStep("expire wrapper", () => wrapper.Expire());
            AddAssert("component still muted", () => track.AggregateVolume.Value, () => Is.EqualTo(0));
            AddStep("allow disposal to complete", () => wrapper.AllowDisposal.Set());
        }

        [Test]
        public void TestAdjustmentsRevertedOnOwnedComponentAfterRemoval()
        {
            TrackVirtual track = null!;
            SlowDisposingDrawableAudioWrapper wrapper = null!;

            AddStep("add slow disposing wrapper for non-owned track",
                () => Child = wrapper = new SlowDisposingDrawableAudioWrapper(track = new TrackVirtual(1000), false));
            AddStep("mute wrapper", () => wrapper.AddAdjustment(AdjustableProperty.Volume, new BindableDouble()));
            AddStep("expire wrapper", () => wrapper.Expire());
            AddAssert("component unmuted", () => track.AggregateVolume.Value, () => Is.EqualTo(1));
            AddStep("allow disposal to complete", () => wrapper.AllowDisposal.Set());
        }

        [Test]
        public void TestParentAdjustmentsFollowedAfterParentChange()
        {
            TrackVirtual track = null!;
            DrawableTrack wrapper = null!;
            AudioContainer first = null!;
            AudioContainer second = null!;

            AddStep("add containers", () =>
            {
                Children = new Drawable[]
                {
                    first = new AudioContainer { Volume = { Value = 0.5 } },
                    second = new AudioContainer { Volume = { Value = 0.25 } },
                };

                first.Add(wrapper = new DrawableTrack(track = new TrackVirtual(1000)));
            });
            AddUntilStep("volume of first container", () => track.AggregateVolume.Value, () => Is.EqualTo(0.5));

            AddStep("move to second container", () =>
            {
                first.Remove(wrapper, false);
                second.Add(wrapper);
            });
            AddUntilStep("volume of second container", () => track.AggregateVolume.Value, () => Is.EqualTo(0.25));

            AddStep("change volume of first container", () => first.Volume.Value = 0);
            AddAssert("volume of second container", () => track.AggregateVolume.Value, () => Is.EqualTo(0.25));

            AddStep("change volume of second container", () => second.Volume.Value = 0.75);
            AddAssert("volume follows", () => track.AggregateVolume.Value, () => Is.EqualTo(0.75));
        }

        private partial class SlowDisposingDrawableAudioWrapper : DrawableAudioWrapper
        {
            public ManualResetEvent AllowDisposal { get; private set; } = new ManualResetEvent(false);

            public SlowDisposingDrawableAudioWrapper(IAdjustableAudioComponent component, bool disposeUnderlyingComponentOnDispose = true)
                : base(component, disposeUnderlyingComponentOnDispose)
            {
            }

            protected override void Dispose(bool isDisposing)
            {
                AllowDisposal.WaitOne(10_000);

                base.Dispose(isDisposing);
            }
        }
    }
}
