// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using osu.Framework.Audio.Sample;
using osu.Framework.IO.Stores;

namespace osu.Framework.Tests.Audio
{
    [TestFixture]
    public class SampleOnsetTest
    {
        private const int frequency = 44100;

        private BassTestComponents bass = null!;

        [SetUp]
        public void SetUp() => bass = new BassTestComponents();

        [TearDown]
        public void TearDown() => bass.Dispose();

        [TestCase(8)]
        [TestCase(16)]
        public void TestSilenceAndSlowStart(int bits)
        {
            // Silent for 10 ms, then quiet for 5 ms, then loud.
            var played = play(wave(bits, ms => ms < 10 ? 0 : ms < 15 ? 0.1 : 0.9), 3);

            Assert.That(played, Has.Count.EqualTo(1));
            Assert.That(played[0].name, Is.EqualTo("hit.wav"));
            Assert.That(played[0].onset.Silence, Is.EqualTo(10).Within(0.05));
            Assert.That(played[0].onset.Start, Is.EqualTo(15).Within(0.05));
        }

        [Test]
        public void TestLoudAtOnce()
        {
            var played = play(wave(16, _ => 0.9), 1);

            Assert.That(played[0].onset, Is.EqualTo(new SampleOnset(0, 0)));
        }

        [Test]
        public void TestMutedAndLongSamplesAreSkipped()
        {
            Assert.That(play(wave(16, _ => 0), 1), Is.Empty);
            Assert.That(play(wave(16, _ => 0.9, 6000), 1), Is.Empty);
        }

        private List<(string name, SampleOnset onset)> play(byte[] data, int times)
        {
            var played = new List<(string, SampleOnset)>();
            var store = new SampleStore(new SingleStore(data), bass.Mixer) { SampleFirstPlayed = (name, onset) => played.Add((name, onset)) };
            bass.Add(store);

            var sample = store.Get("hit.wav");
            bass.Update();

            for (int i = 0; i < times; i++)
                sample.Play();

            return played;
        }

        /// <summary>
        /// A stereo square wave.
        /// </summary>
        private static byte[] wave(int bits, Func<double, double> amplitudeAt, int length = 50)
        {
            var samples = new MemoryStream();
            var writer = new BinaryWriter(samples);

            for (int i = 0; i < frequency * length / 1000; i++)
            {
                double value = amplitudeAt(i * 1000.0 / frequency) * (i % 2 == 0 ? 1 : -1);

                for (int channel = 0; channel < 2; channel++)
                {
                    if (bits == 8)
                        writer.Write((byte)(128 + value * 127));
                    else
                        writer.Write((short)(value * short.MaxValue));
                }
            }

            var file = new MemoryStream();
            writer = new BinaryWriter(file);
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write((int)(36 + samples.Length));
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)2);
            writer.Write(frequency);
            writer.Write(frequency * 2 * bits / 8);
            writer.Write((short)(2 * bits / 8));
            writer.Write((short)bits);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write((int)samples.Length);
            writer.Write(samples.ToArray());
            return file.ToArray();
        }

        private class SingleStore : ResourceStore<byte[]>
        {
            private readonly byte[] data;

            public SingleStore(byte[] data)
            {
                this.data = data;
            }

            public override byte[] Get(string name) => data;
        }
    }
}
