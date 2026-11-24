// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using osu.Framework.Utils;

namespace osu.Framework.Graphics.Transforms
{
    /// <summary>
    /// A sequence started by <see cref="ITransformable.BeginDelayedSequence"/> or <see cref="ITransformable.BeginAbsoluteSequence"/>,
    /// to be ended by disposing it in a using() statement.
    /// </summary>
    /// <remarks>
    /// This is a struct, so that starting a sequence does not allocate.
    /// </remarks>
    public readonly struct TransformSequenceScope : IDisposable
    {
        private readonly Kind kind;
        private readonly Transformable? transformable;
        private readonly double delay;
        private readonly double newTransformDelay;
        private readonly bool recursive;
        private readonly Transformable.AbsoluteSequenceSender sender;
        private readonly List<Transformable.AbsoluteSequenceSender>? senders;
        private readonly int sendersLength;

        private TransformSequenceScope(Kind kind, Transformable? transformable = null, double delay = 0, double newTransformDelay = 0, bool recursive = false,
                                       Transformable.AbsoluteSequenceSender sender = default, List<Transformable.AbsoluteSequenceSender>? senders = null, int sendersLength = 0)
        {
            this.kind = kind;
            this.transformable = transformable;
            this.delay = delay;
            this.newTransformDelay = newTransformDelay;
            this.recursive = recursive;
            this.sender = sender;
            this.senders = senders;
            this.sendersLength = sendersLength;
        }

        internal static TransformSequenceScope Delayed(Transformable transformable, double delay, bool recursive, double newTransformDelay)
            => new TransformSequenceScope(Kind.Delayed, transformable, delay, newTransformDelay, recursive);

        internal static TransformSequenceScope Absolute(Transformable.AbsoluteSequenceSender sender)
            => new TransformSequenceScope(Kind.Absolute, sender: sender);

        internal static TransformSequenceScope AbsoluteRange(List<Transformable.AbsoluteSequenceSender> senders, int length)
            => new TransformSequenceScope(Kind.AbsoluteRange, senders: senders, sendersLength: length);

        public void Dispose()
        {
            switch (kind)
            {
                case Kind.Delayed:
                    Debug.Assert(transformable != null);

                    if (!Precision.AlmostEquals(newTransformDelay, transformable.TransformDelay))
                    {
                        throw new InvalidOperationException(
                            $"{nameof(transformable.TransformStartTime)} at the end of delayed sequence is not the same as at the beginning, but should be. " +
                            $"(begin={newTransformDelay} end={transformable.TransformDelay})");
                    }

                    transformable.AddDelay(-delay, recursive);
                    break;

                case Kind.Absolute:
                    sender.Dispose();
                    break;

                case Kind.AbsoluteRange:
                    Debug.Assert(senders != null);

                    int startIndex = senders.Count - sendersLength;

                    for (int i = startIndex; i < senders.Count; i++)
                        senders[i].Dispose();

                    senders.RemoveRange(startIndex, sendersLength);
                    break;
            }
        }

        private enum Kind : byte
        {
            None,
            Delayed,
            Absolute,
            AbsoluteRange,
        }
    }
}
