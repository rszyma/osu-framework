// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers;
using System.Runtime.InteropServices;
using ManagedBass;
using osu.Framework.Extensions.EnumExtensions;

namespace osu.Framework.Audio.Sample
{
    /// <summary>
    /// How long it takes until a sample can be heard, in milliseconds from its first sound frame.
    /// </summary>
    /// <param name="Silence">Until it is no longer silent.</param>
    /// <param name="Start">Until it is loud.</param>
    internal readonly record struct SampleOnset(double Silence, double Start)
    {
        // Shares of the loudest amplitude: -40 dB and -12 dB.
        private const float silent = 0.01f;
        private const float loud = 0.25f;

        /// <summary>
        /// Skins mute sounds with samples below this amplitude.
        /// </summary>
        private const float muted = 0.001f;

        /// <summary>
        /// Measures a loaded sample as BASS decoded it. Returns null when it cannot, or when the sample is muted.
        /// </summary>
        public static SampleOnset? Measure(int sampleId)
        {
            var info = new SampleInfo();
            if (!Bass.SampleGetInfo(sampleId, info) || info.Length <= 0 || info.Channels <= 0 || info.Frequency <= 0)
                return null;

            byte[] data = ArrayPool<byte>.Shared.Rent(info.Length);

            try
            {
                if (!Bass.SampleGetData(sampleId, data))
                    return null;

                var bytes = data.AsSpan(0, info.Length);

                if (info.Flags.HasFlagFast(BassFlags.Float))
                    return measure(MemoryMarshal.Cast<byte, float>(bytes), static value => value, info);

                if (info.Flags.HasFlagFast(BassFlags.Byte))
                    return measure<byte>(bytes, static value => (value - 128) / 128f, info);

                return measure(MemoryMarshal.Cast<byte, short>(bytes), static value => value / 32768f, info);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(data);
            }
        }

        private static SampleOnset? measure<T>(ReadOnlySpan<T> values, Func<T, float> toAmplitude, SampleInfo info)
        {
            float peak = 0;

            foreach (var value in values)
                peak = Math.Max(peak, Math.Abs(toAmplitude(value)));

            if (peak < muted)
                return null;

            return new SampleOnset(reaches(values, peak * silent), reaches(values, peak * loud));

            double reaches(ReadOnlySpan<T> values, float amplitude)
            {
                int i = 0;
                while (Math.Abs(toAmplitude(values[i])) < amplitude)
                    i++;

                return i / info.Channels * 1000.0 / info.Frequency;
            }
        }
    }
}
