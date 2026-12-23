// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using osu.Framework.Audio.Sample;
using osu.Framework.Threading;

namespace osu.Framework.Tests.Audio
{
    [TestFixture]
    [NonParallelizable]
    public class SampleStartLogTest
    {
        private BassTestComponents bass = null!;
        private TestLog log = null!;

        [SetUp]
        public void SetUp()
        {
            bass = new BassTestComponents();
            AudioThread.SampleStartLog = log = new TestLog();
        }

        [TearDown]
        public void TearDown()
        {
            AudioThread.SampleStartLog = null;
            bass.Dispose();
        }

        [Test]
        public void TestEachPlaybackIsLoggedOnceItStarts()
        {
            var sample = bass.GetSample();
            bass.Update();

            long before = Stopwatch.GetTimestamp();
            log.CurrentUpdateFrame = 5;
            sample.Play();
            log.CurrentUpdateFrame = 6;
            sample.Play();
            // Not played in an update frame.
            log.CurrentUpdateFrame = 0;
            sample.Play();
            long after = Stopwatch.GetTimestamp();
            bass.Update();

            Assert.That(log.Started, Is.EqualTo(new[] { 5, 6 }));
            Assert.That(log.Played, Is.Ordered.And.All.InRange(before, after));

            bass.Update();
            Assert.That(log.Started, Has.Count.EqualTo(2));
        }

        private class TestLog : ISampleStartLog
        {
            public readonly List<long> Started = new List<long>();
            public readonly List<long> Played = new List<long>();

            public long CurrentUpdateFrame { get; set; }

            public void SampleStarted(long updateFrame, long played)
            {
                Started.Add(updateFrame);
                Played.Add(played);
            }
        }
    }
}
