// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;

namespace osu.Framework.Graphics.Transforms
{
    /// <summary>
    /// The sequence which the next transform goes into, set by <see cref="TransformSequence{T}.BeginAppend"/>.
    /// </summary>
    internal static class TransformSequenceAppendTarget
    {
        [ThreadStatic]
        internal static ITransformSequence? Current;
    }
}
