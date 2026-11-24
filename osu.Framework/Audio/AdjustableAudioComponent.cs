// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Threading;
using osu.Framework.Bindables;

namespace osu.Framework.Audio
{
    /// <summary>
    /// An audio component which allows for basic bindable adjustments to be applied.
    /// </summary>
    public class AdjustableAudioComponent : AudioComponent, IAdjustableAudioComponent
    {
        private static readonly Lock adjustments_acquisition_lock = new Lock();

        private volatile AudioAdjustments? adjustments;

        protected internal AudioAdjustments Adjustments
        {
            get
            {
                if (adjustments != null)
                    return adjustments;

                lock (adjustments_acquisition_lock)
                {
                    if (adjustments != null)
                        return adjustments;

                    var adj = new AudioAdjustments();

                    adj.AggregateVolume.ValueChanged += InvalidateState;
                    adj.AggregateBalance.ValueChanged += InvalidateState;
                    adj.AggregateFrequency.ValueChanged += InvalidateState;
                    adj.AggregateTempo.ValueChanged += InvalidateState;

                    adjustments = adj;
                }

                return adjustments;
            }
        }

        /// <summary>
        /// Whether the adjustments of this component were accessed or changed through its public members.
        /// </summary>
        /// <remarks>
        /// Components which are reused can only be reset when this is <c>false</c>,
        /// because the adjustment bindables may have been bound or changed by their user.
        /// </remarks>
        internal bool AdjustmentsUsed { get; private set; }

        private AudioAdjustments usedAdjustments
        {
            get
            {
                AdjustmentsUsed = true;
                return Adjustments;
            }
        }

        /// <summary>
        /// The volume of this component.
        /// </summary>
        public BindableNumber<double> Volume => usedAdjustments.Volume;

        /// <summary>
        /// The playback balance of this sample (-1 .. 1 where 0 is centered)
        /// </summary>
        public BindableNumber<double> Balance => usedAdjustments.Balance;

        /// <summary>
        /// Rate at which the component is played back (affects pitch). 1 is 100% playback speed, or default frequency.
        /// </summary>
        public BindableNumber<double> Frequency => usedAdjustments.Frequency;

        /// <summary>
        /// Rate at which the component is played back (does not affect pitch). 1 is 100% playback speed.
        /// </summary>
        public BindableNumber<double> Tempo => usedAdjustments.Tempo;

        public void AddAdjustment(AdjustableProperty type, IBindable<double> adjustBindable) =>
            usedAdjustments.AddAdjustment(type, adjustBindable);

        public void RemoveAdjustment(AdjustableProperty type, IBindable<double> adjustBindable) =>
            usedAdjustments.RemoveAdjustment(type, adjustBindable);

        public void RemoveAllAdjustments(AdjustableProperty type) => usedAdjustments.RemoveAllAdjustments(type);

        private bool invalidationPending;

        internal void InvalidateState(ValueChangedEvent<double> valueChangedEvent = default)
        {
            if (CanPerformInline)
                OnStateChanged();
            else
                invalidationPending = true;
        }

        internal virtual void OnStateChanged()
        {
        }

        protected override void UpdateState()
        {
            base.UpdateState();

            if (invalidationPending)
            {
                invalidationPending = false;
                OnStateChanged();
            }
        }

        public void BindAdjustments(IAggregateAudioAdjustment component)
        {
            usedAdjustments.BindAdjustments(component);
        }

        public void UnbindAdjustments(IAggregateAudioAdjustment component)
        {
            AdjustmentsUsed = true;
            adjustments?.UnbindAdjustments(component);
        }

        public IBindable<double> AggregateVolume => Adjustments.AggregateVolume;

        public IBindable<double> AggregateBalance => Adjustments.AggregateBalance;

        public IBindable<double> AggregateFrequency => Adjustments.AggregateFrequency;

        public IBindable<double> AggregateTempo => Adjustments.AggregateTempo;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);

            AggregateVolume.UnbindAll();
            AggregateBalance.UnbindAll();
            AggregateFrequency.UnbindAll();
            AggregateTempo.UnbindAll();
        }
    }

    public enum AdjustableProperty
    {
        Volume,
        Balance,
        Frequency,
        Tempo
    }
}
