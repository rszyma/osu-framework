// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using JetBrains.Annotations;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Audio.Mixing;
using osu.Framework.Bindables;
using osu.Framework.Graphics.Containers;
using osu.Framework.Layout;

namespace osu.Framework.Graphics.Audio
{
    /// <summary>
    /// A wrapper which allows audio components (or adjustments) to exist in the draw hierarchy.
    /// </summary>
    [Cached(typeof(IAggregateAudioAdjustment))]
    public abstract partial class DrawableAudioWrapper : CompositeDrawable, IAdjustableAudioComponent
    {
        /// <summary>
        /// The volume of this component.
        /// </summary>
        public BindableNumber<double> Volume => adjustments.Volume;

        /// <summary>
        /// The playback balance of this sample (-1 .. 1 where 0 is centered)
        /// </summary>
        public BindableNumber<double> Balance => adjustments.Balance;

        /// <summary>
        /// Rate at which the component is played back (affects pitch). 1 is 100% playback speed, or default frequency.
        /// </summary>
        public BindableNumber<double> Frequency => adjustments.Frequency;

        /// <summary>
        /// Rate at which the component is played back (does not affect pitch). 1 is 100% playback speed.
        /// </summary>
        public BindableNumber<double> Tempo => adjustments.Tempo;

        public void BindAdjustments(IAggregateAudioAdjustment component) => adjustments.BindAdjustments(component);

        public void UnbindAdjustments(IAggregateAudioAdjustment component) => adjustments.UnbindAdjustments(component);

        private readonly IAdjustableAudioComponent component;

        private readonly bool disposeUnderlyingComponentOnDispose;

        private readonly AudioAdjustments adjustments = new AudioAdjustments();

        // The aggregate adjustments of the parent, as sources of adjustments.
        // These are bound to the parent instead of adding the parent's aggregates as sources,
        // so that a change of parent (as for pooled drawables) does not allocate.
        private readonly BindableNumber<double> parentVolume = new BindableDouble(1);
        private readonly BindableNumber<double> parentBalance = new BindableDouble();
        private readonly BindableNumber<double> parentFrequency = new BindableDouble(1);
        private readonly BindableNumber<double> parentTempo = new BindableDouble(1);

        private IAggregateAudioAdjustment parentAdjustment;
        private IAudioMixer parentMixer;

        private readonly LayoutValue fromParentLayout = new LayoutValue(Invalidation.Parent);

        private DrawableAudioWrapper()
        {
            AddLayout(fromParentLayout);

            adjustments.AddAdjustment(AdjustableProperty.Volume, parentVolume);
            adjustments.AddAdjustment(AdjustableProperty.Balance, parentBalance);
            adjustments.AddAdjustment(AdjustableProperty.Frequency, parentFrequency);
            adjustments.AddAdjustment(AdjustableProperty.Tempo, parentTempo);
        }

        /// <summary>
        /// Creates a <see cref="DrawableAudioWrapper"/> that will contain a drawable child.
        /// Generally used to add adjustments to a hierarchy without adding an audio component.
        /// </summary>
        /// <param name="content">The <see cref="Drawable"/> to be wrapped.</param>
        protected DrawableAudioWrapper(Drawable content)
            : this()
        {
            AddInternal(content);
        }

        /// <summary>
        /// Creates a <see cref="DrawableAudioWrapper"/> that will wrap an audio component (and contain no drawable content).
        /// </summary>
        /// <param name="component">The audio component to wrap.</param>
        /// <param name="disposeUnderlyingComponentOnDispose">Whether the component should be automatically disposed on drawable disposal/expiry.</param>
        protected DrawableAudioWrapper([NotNull] IAdjustableAudioComponent component, bool disposeUnderlyingComponentOnDispose = true)
            : this()
        {
            this.component = component ?? throw new ArgumentNullException(nameof(component));
            this.disposeUnderlyingComponentOnDispose = disposeUnderlyingComponentOnDispose;

            component.BindAdjustments(adjustments);
        }

        protected override void Update()
        {
            base.Update();

            if (!fromParentLayout.IsValid)
            {
                refreshLayoutFromParent();
                fromParentLayout.Validate();
            }
        }

        private void refreshLayoutFromParent()
        {
            // because these components may be pooled, relying on DI is not feasible.
            // in the majority of cases the traversal should be quite short. may require later attention if a use case comes up which this is not true for.
            Drawable cursor = this;
            IAggregateAudioAdjustment newAdjustments = null;
            IAudioMixer newMixer = null;

            bool hasParent = Parent != null;

            while ((cursor = cursor.Parent) != null)
            {
                if (newAdjustments == null && cursor is IAggregateAudioAdjustment candidateAdjustment)
                {
                    // components may be delegating the aggregates of a contained child.
                    // to avoid binding to one's self, check reference equality on an arbitrary bindable.
                    if (candidateAdjustment.AggregateVolume != adjustments.AggregateVolume)
                        newAdjustments = candidateAdjustment;
                }

                if (newMixer == null && cursor is IAudioMixer candidateMixer)
                    newMixer = candidateMixer;

                if (newAdjustments != null && newMixer != null)
                    break;
            }

            if (newAdjustments != parentAdjustment)
            {
                if (parentAdjustment != null)
                {
                    parentVolume.UnbindFrom(parentAdjustment.AggregateVolume);
                    parentBalance.UnbindFrom(parentAdjustment.AggregateBalance);
                    parentFrequency.UnbindFrom(parentAdjustment.AggregateFrequency);
                    parentTempo.UnbindFrom(parentAdjustment.AggregateTempo);
                }

                parentAdjustment = newAdjustments;

                if (parentAdjustment != null)
                {
                    ((IBindable<double>)parentVolume).BindTo(parentAdjustment.AggregateVolume);
                    ((IBindable<double>)parentBalance).BindTo(parentAdjustment.AggregateBalance);
                    ((IBindable<double>)parentFrequency).BindTo(parentAdjustment.AggregateFrequency);
                    ((IBindable<double>)parentTempo).BindTo(parentAdjustment.AggregateTempo);
                }
                else
                {
                    parentVolume.Value = 1;
                    parentBalance.Value = 0;
                    parentFrequency.Value = 1;
                    parentTempo.Value = 1;
                }
            }

            if (parentMixer != newMixer)
                OnMixerChanged(new ValueChangedEvent<IAudioMixer>(parentMixer, newMixer));

            if (!hasParent)
                OnParentLost();

            parentMixer = newMixer;
        }

        protected virtual void OnMixerChanged(ValueChangedEvent<IAudioMixer> mixer)
        {
        }

        internal virtual void OnParentLost()
        {
        }

        internal override void UnbindAllBindables()
        {
            base.UnbindAllBindables();

            if (!disposeUnderlyingComponentOnDispose)
                component?.UnbindAdjustments(adjustments);

            // Running this as early as we can seems beneficial for the case a mixer is present.
            refreshLayoutFromParent();
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);
            if (disposeUnderlyingComponentOnDispose)
                (component as IDisposable)?.Dispose();

            parentAdjustment = null;
            parentMixer = null;
        }

        public void AddAdjustment(AdjustableProperty type, IBindable<double> adjustBindable)
            => adjustments.AddAdjustment(type, adjustBindable);

        public void RemoveAdjustment(AdjustableProperty type, IBindable<double> adjustBindable)
            => adjustments.RemoveAdjustment(type, adjustBindable);

        public void RemoveAllAdjustments(AdjustableProperty type) => adjustments.RemoveAllAdjustments(type);

        public IBindable<double> AggregateVolume => adjustments.AggregateVolume;

        public IBindable<double> AggregateBalance => adjustments.AggregateBalance;

        public IBindable<double> AggregateFrequency => adjustments.AggregateFrequency;

        public IBindable<double> AggregateTempo => adjustments.AggregateTempo;
    }
}
