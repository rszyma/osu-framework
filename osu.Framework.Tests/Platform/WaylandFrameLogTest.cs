// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using osu.Framework.Audio.Sample;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Platform.Linux.Native;
using osu.Framework.Platform.Linux.Wayland;
using osu.Framework.Timing;

namespace osu.Framework.Tests.Platform
{
    [TestFixture]
    [Platform("Linux")]
    public class WaylandFrameLogTest
    {
        private const string variable = "OSU_FRAMEWORK_FRAME_LOG";
        private const long second = 1_000_000_000;
        private const long refresh = 5_000_000;

        /// <summary>
        /// Large enough that a double would round it.
        /// </summary>
        private const long start = 90_071_992_547_409_931;

        /// <summary>
        /// How frames look when the kernel does not tell what the threads did.
        /// </summary>
        private const string no_times = "\"update_cpu\":null,\"update_wait\":null,\"update_gc\":null,\"draw_cpu\":null,\"draw_wait\":null,\"draw_gc\":null,\"start_wait\":null,\"game_time\":null";

        private string? previousVariable;
        private string directory = null!;
        private string path = null!;

        [SetUp]
        public void SetUp()
        {
            previousVariable = Environment.GetEnvironmentVariable(variable);
            directory = Directory.CreateTempSubdirectory("frame-log-test").FullName;
            path = Path.Combine(directory, "frames.jsonl");
        }

        [TearDown]
        public void TearDown()
        {
            Environment.SetEnvironmentVariable(variable, previousVariable);
            Directory.Delete(directory, true);
        }

        [TestCase(null)]
        [TestCase("")]
        public void TestOffByDefault(string? value)
        {
            Environment.SetEnvironmentVariable(variable, value);

            Assert.That(WaylandFrameLog.Create(), Is.Null);
            Assert.That(Directory.EnumerateFileSystemEntries(directory), Is.Empty);
        }

        [Test]
        public void TestHeader()
        {
            File.WriteAllText(path, "from the last run\n");

            long before = WaylandFramePacing.Now();
            create(path).Dispose();
            long after = WaylandFramePacing.Now();

            var header = readLines().Single();

            Assert.That((int)header["version"]!, Is.EqualTo(1));
            Assert.That((int)header["pid"]!, Is.EqualTo(Environment.ProcessId));
            Assert.That((string?)header["unit"], Is.EqualTo("ns"));
            Assert.That((long)header["monotonic"]!, Is.InRange(before, after));
            Assert.That(DateTimeOffset.FromUnixTimeMilliseconds((long)header["unix"]! / 1_000_000), Is.EqualTo(DateTimeOffset.UtcNow).Within(TimeSpan.FromMinutes(1)));
        }

        [Test]
        public void TestFramesAndPresses()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);

                log.UpdateFrameStarted(start + 10);
                log.PressHandled(start + 1);

                draw(log, 0, start, true);
                log.GpuFinished(0, start + 60);
                log.Presented(0, start + 70, refresh, true);

                draw(log, 1, start + 100, false);
                log.GpuFinished(1, start + 160);
                log.Presented(1, start + 170, refresh, true);

                draw(log, 2, start + 200, null, updateKnown: false);
                log.GpuFinished(2, start + 260);
                log.Presented(2, start + 270, refresh, true);

                // Not a second yet.
                log.CloseLineIfDue(start + second - 1);
                closeLine(log, start + second, 2);
            }

            var lines = readLines();
            var line = lines[1];

            Assert.That((long)line["time"]!, Is.EqualTo(start + second));
            assertCounts(line, 3, 0, 0);
            Assert.That((long?)line["refresh"], Is.EqualTo(refresh));

            Assert.That(line["frames"]!.Select(f => f.ToString(Newtonsoft.Json.Formatting.None)), Is.EqualTo(new[]
            {
                $"{{\"update\":{start + 10},\"update_end\":{start + 20},\"draw\":{start + 30},\"swap\":{start + 50},\"gpu\":{start + 60},{no_times},\"shown\":{start + 70},\"primary\":true}}",
                $"{{\"update\":{start + 110},\"update_end\":{start + 120},\"draw\":{start + 130},\"swap\":{start + 150},\"gpu\":{start + 160},{no_times},\"shown\":{start + 170},\"primary\":false}}",
                $"{{\"update\":null,\"update_end\":null,\"draw\":{start + 230},\"swap\":{start + 250},\"gpu\":{start + 260},{no_times},\"shown\":{start + 270},\"primary\":null}}",
            }));

            Assert.That(line["presses"]!.Select(p => p.ToString(Newtonsoft.Json.Formatting.None)), Is.EqualTo(new[]
            {
                $"{{\"arrived\":{start + 1},\"update\":{start + 10}}}",
            }));

            // Each line starts from nothing.
            assertCounts(lines[2], 0, 0, 0);
            Assert.That((long?)lines[2]["refresh"], Is.Null);
            Assert.That(lines[2]["frames"], Is.Empty);
            Assert.That(lines[2]["presses"], Is.Empty);
        }

        [Test]
        public void TestThreadTimes()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);
                log.DrawStarted(start + 30, true, beforeSleep: new ThreadTimes(99, 198, 297), drawThread: new ThreadTimes(100, 200, 300));
                log.UpdateFrameTaken(start + 10, start + 20, new ThreadTimes(4, 5, 6));
                log.SwapCalled(0, start + 50, new ThreadTimes(107, 208, 309));
                log.Presented(0, start + 70, refresh, true);
                closeLine(log, start + 2 * second, 2);
            }

            var frame = readLines()[1]["frames"]!.Single();

            Assert.That(new[] { "update_cpu", "update_wait", "update_gc", "draw_cpu", "draw_wait", "draw_gc", "start_wait" }.Select(name => (long)frame[name]!),
                Is.EqualTo(new long[] { 4, 5, 6, 7, 8, 9, 2 }));
        }

        [Test]
        public void TestCollections()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);
                GC.Collect(2, GCCollectionMode.Forced, true);
                closeLine(log, start + 2 * second, 2);
            }

            var line = readLines()[1];
            var full = line["collections"]!.Single(c => (int)c["generation"]! == 2 && !(bool)c["background"]!);

            Assert.That((long)full["pause"]!, Is.GreaterThan(0));
            Assert.That(full["before"]!.Count(), Is.EqualTo(5));
            Assert.That(full["after"]!.Count(), Is.EqualTo(5));
            Assert.That((long)line["allocated"]!, Is.GreaterThan(0));
        }

        [Test]
        public void TestGameTime()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);

                log.UpdateFrameStarted(start);
                log.GameTimeChanged(-1234.5);
                long? first = log.GameTime;
                log.UpdateFrameStarted(start + refresh);
                long? second = log.GameTime;

                foreach ((ulong frame, long? time) in new[] { (0ul, first), (1ul, second) })
                {
                    log.DrawStarted(start + 30, true);
                    log.UpdateFrameTaken(start + 10, start + 20, gameTime: time);
                    log.SwapCalled(frame, start + 50);
                    log.Presented(frame, start + 70, refresh, true);
                }

                closeLine(log, start + 2 * WaylandFrameLogTest.second, 2);
            }

            // Not the time of the update frame before, when the game reported none.
            Assert.That(readLines()[1]["frames"]!.Select(f => (long?)f["game_time"]), Is.EqualTo(new long?[] { -1_234_500_000, null }));
        }

        [Test]
        public void TestGpuTimeAfterPresentation()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);

                draw(log, 0, start, true);
                log.Presented(0, start + 70, refresh, true);
                log.GpuFinished(0, start + 60);

                // The GPU time of this one comes only after the line is closed.
                draw(log, 1, start + second - 100, true);
                log.Presented(1, start + second - 30, refresh, true);
                closeLine(log, start + second, 2);

                log.GpuFinished(1, start + second - 40);
                closeLine(log, start + 2 * second, 3);
            }

            var lines = readLines();

            Assert.That((long?)lines[1]["frames"]!.Single()["gpu"], Is.EqualTo(start + 60));
            Assert.That((long?)lines[2]["frames"]!.Single()["gpu"], Is.EqualTo(start + second - 40));
            Assert.That((long?)lines[2]["frames"]!.Single()["shown"], Is.EqualTo(start + second - 30));
        }

        [Test]
        public void TestGpuTimeNeverArrives()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);

                draw(log, 0, start, true);
                log.GpuFinished(0, start + 60);
                log.Presented(0, start + 70, refresh, true);

                // A later frame has a time, so this one has none.
                draw(log, 1, start + 100, true);
                log.Presented(1, start + 170, refresh, true);
                draw(log, 2, start + 200, true);
                log.GpuFinished(2, start + 260);
                log.Presented(2, start + 270, refresh, true);

                // No frame has a time after this one, so it is only given up in the next line.
                draw(log, 3, start + 300, true);
                log.Presented(3, start + 370, refresh, true);

                closeLine(log, start + second, 2);
                closeLine(log, start + 2 * second, 3);
            }

            var lines = readLines();

            Assert.That(lines[1]["frames"]!.Select(f => (long?)f["gpu"]), Is.EqualTo(new long?[] { start + 60, null, start + 260 }));
            Assert.That(lines[2]["frames"]!.Select(f => (long?)f["gpu"]), Is.EqualTo(new long?[] { null }));
            Assert.That((long?)lines[2]["frames"]![0]!["shown"], Is.EqualTo(start + 370));
        }

        [Test]
        public void TestWithoutGpuTimes()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);
                draw(log, 0, start + second - 100, true);
                log.Presented(0, start + second - 30, refresh, true);
                closeLine(log, start + second, 2);
            }

            Assert.That((long?)readLines()[1]["frames"]!.Single()["gpu"], Is.Null);
        }

        [Test]
        public void TestDiscardedFrames()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);

                for (ulong i = 0; i < 4; i++)
                {
                    draw(log, i, start + (long)i * 100, i == 3);
                    log.GpuFinished(i, start + (long)i * 100 + 60);
                }

                // The compositor can report the newer frame first.
                log.Presented(3, start + 400, refresh, true);
                log.Discarded(0);
                log.Discarded(1);
                closeLine(log, start + second, 2);

                log.Discarded(2);
            }

            var lines = readLines();

            assertCounts(lines[1], 4, 2, 0);
            Assert.That((long?)lines[1]["frames"]!.Single()["shown"], Is.EqualTo(start + 400));

            assertCounts(lines[2], 0, 1, 0);
            Assert.That(lines[2]["frames"], Is.Empty);
        }

        [Test]
        public void TestLateFrames()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);

                draw(log, 0, start, true, plan: new FramePlan(start + 25, start + 55, start + 90));
                log.GpuFinished(0, start + 60);
                draw(log, 1, start + 100, false);
                draw(log, 2, start + 200, null);
                draw(log, 3, start + 300, true);

                log.Presented(3, start + 370, refresh, true);
                log.Discarded(0);
                // A backup, and a frame which was not paced.
                log.Discarded(1);
                log.Discarded(2);
                closeLine(log, start + second, 2);
            }

            var lines = readLines();

            assertCounts(lines[1], 4, 3, 0);
            Assert.That(lines[1]["late"]!.Single().ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo(
                $"{{\"update\":{start + 10},\"update_end\":{start + 20},\"draw\":{start + 30},\"swap\":{start + 50},\"gpu\":{start + 60},{no_times},"
                + $"\"planned\":{start + 25},\"target\":{start + 55},\"vblank\":{start + 90}}}"));
            Assert.That(lines[2]["late"], Is.Empty);
        }

        [Test]
        public void TestGameStates()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);
                closeLine(log, start + second, 2);

                log.StateChanged(start + second + 1, "menu");
                log.StateChanged(start + second + 2, "menu");
                log.StateChanged(start + second + 3, "playing");
                closeLine(log, start + 2 * second, 3);
                closeLine(log, start + 3 * second, 4);

                log.StateChanged(start + 3 * second + 1, "paused");
            }

            Assert.That(readLines().Skip(1).Select(line => string.Join(' ', line["states"]!.Select(s => $"{(long)s["since"]! - start}:{s["state"]}"))), Is.EqualTo(new[]
            {
                "",
                $"{second + 1}:menu {second + 3}:playing",
                // Each line tells the state in which it starts.
                $"{second + 3}:playing",
                $"{second + 3}:playing {3 * second + 1}:paused",
            }));
        }

        [Test]
        public void TestSounds()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);
                log.SamplePlayed("Gameplay/soft-hitnormal", new SampleOnset(1.5, 2.25));
                closeLine(log, start + second, 2);
                closeLine(log, start + 2 * second, 3);
            }

            Assert.That(readLines().Skip(1).Select(line => line["sounds"]!.ToString(Newtonsoft.Json.Formatting.None)), Is.EqualTo(new[]
            {
                "[{\"name\":\"Gameplay/soft-hitnormal\",\"silence\":1500000,\"start\":2250000}]",
                "[]",
                "[]",
            }));
        }

        [Test]
        public void TestPlayedSamples()
        {
            long before = WaylandFramePacing.Now();

            using (var log = create(path))
            {
                log.CloseLineIfDue(start);
                log.SampleStarted(start + 10, start + 15);
                closeLine(log, start + second, 2);
                closeLine(log, start + 2 * second, 3);
            }

            var lines = readLines();
            var played = lines[1]["played"]!.Single();

            Assert.That((long)played["update"]!, Is.EqualTo(start + 10));
            Assert.That((long)played["called"]!, Is.EqualTo(start + 15));
            Assert.That((long)played["started"]!, Is.InRange(before, WaylandFramePacing.Now()));
            Assert.That(lines[2]["played"], Is.Empty);
        }

        [Test]
        public void TestManyGameStatesWithoutPacing()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);

                for (int i = 0; i < 1000; i++)
                    log.StateChanged(start + i, i % 2 == 0 ? "menu" : "playing");
            }

            var states = readLines()[1]["states"]!;

            Assert.That(states.Count(), Is.LessThan(100));
            Assert.That((long)states.Last()["since"]!, Is.EqualTo(start + 999));
        }

        [Test]
        public void TestCountsWhatDoesNotFit()
        {
            const int extra = 5;

            using (var log = create(path))
            {
                log.CloseLineIfDue(start);
                log.UpdateFrameStarted(start);

                for (int i = 0; i < WaylandFrameLog.MAX_FRAMES_PER_LINE + extra; i++)
                {
                    draw(log, (ulong)i, start + i * 100, true);
                    log.Presented((ulong)i, start + i * 100 + 70, refresh, true);
                }

                for (int i = 0; i < 1000; i++)
                    log.PressHandled(start + i);
            }

            var line = readLines()[1];
            int presses = line["presses"]!.Count();

            Assert.That(line["frames"]!.Count(), Is.EqualTo(WaylandFrameLog.MAX_FRAMES_PER_LINE));
            Assert.That(presses, Is.GreaterThan(0));
            assertCounts(line, WaylandFrameLog.MAX_FRAMES_PER_LINE + extra, 0, extra + 1000 - presses);
        }

        [Test]
        public void TestPressWithoutPacingIsNotLogged()
        {
            using (var log = create(path))
            {
                log.CloseLineIfDue(start);
                log.UpdateFrameStarted(0);
                log.PressHandled(start);
            }

            Assert.That(readLines()[1]["presses"], Is.Empty);
        }

        /// <summary>
        /// A missing directory, and a disk which is always full.
        /// </summary>
        [TestCase("missing/frames.jsonl")]
        [TestCase("/dev/full")]
        public void TestUnwritablePath(string target)
        {
            target = Path.Combine(directory, target);

            var messages = new List<string>();

            void onEntry(LogEntry entry)
            {
                lock (messages)
                {
                    if (entry.Message.Contains(target))
                        messages.Add(entry.Message);
                }
            }

            // Headless hosts of other tests turn the logger off, and leave it writing to their storage, which later tests expect to be gone.
            bool loggerEnabled = Logger.Enabled;
            Storage? loggerStorage = Logger.Storage;
            Logger.Storage = new NativeStorage(Path.Combine(directory, "logs"));
            Logger.Enabled = true;
            Logger.NewEntry += onEntry;

            try
            {
                using (var log = create(target))
                {
                    // More than all buffers hold.
                    for (int i = 0; i < 3 * WaylandFrameLog.MAX_FRAMES_PER_LINE; i++)
                    {
                        long time = start + i * refresh;

                        log.CloseLineIfDue(time);
                        log.UpdateFrameStarted(time);
                        log.PressHandled(time);
                        draw(log, (ulong)i, time, true);
                        log.Presented((ulong)i, time + 70, refresh, true);
                        log.GpuFinished((ulong)i, time + 60);
                    }
                }

                lock (messages)
                    Assert.That(messages, Has.Count.EqualTo(1));
            }
            finally
            {
                Logger.NewEntry -= onEntry;
                Logger.Flush();
                Logger.Enabled = loggerEnabled;

                if (loggerStorage != null)
                    Logger.Storage = loggerStorage;
            }

            Assert.That(File.Exists(path), Is.False);
        }

        [Test]
        public void TestDoesNotAllocatePerFrame()
        {
            using var log = create(path);

            simulate(0, 1000);

            long before = GC.GetAllocatedBytesForCurrentThread();
            simulate(1000, 5000);
            Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);

            void simulate(int from, int to)
            {
                for (int i = from; i < to; i++)
                {
                    long time = start + i * refresh;

                    log.CloseLineIfDue(time);
                    log.UpdateFrameStarted(time);
                    log.PressHandled(time);
                    draw(log, (ulong)i, time, true);
                    log.GpuFinished((ulong)i, time + 60);
                    log.StateChanged(time, i % 500 < 250 ? "menu" : "playing");

                    if (i % 10 == 0)
                        log.Discarded((ulong)i);
                    else
                        log.Presented((ulong)i, time + 70, refresh, true);
                }
            }
        }

        /// <summary>
        /// The times of presses come from <see cref="Stopwatch"/>, all others from CLOCK_MONOTONIC.
        /// </summary>
        [Test]
        public void TestStopwatchIsMonotonicClock()
        {
            Assert.That(Stopwatch.Frequency, Is.EqualTo(second));

            long before = WaylandFramePacing.Now();
            long timestamp = Stopwatch.GetTimestamp();
            long after = WaylandFramePacing.Now();

            Assert.That(timestamp, Is.InRange(before, after));
        }

        private static WaylandFrameLog create(string path)
        {
            Environment.SetEnvironmentVariable(variable, path);
            return WaylandFrameLog.Create()!;
        }

        private static void draw(WaylandFrameLog log, ulong frame, long time, bool? primary, bool updateKnown = true, FramePlan plan = default)
        {
            log.DrawStarted(time + 30, primary, plan);
            log.UpdateFrameTaken(updateKnown ? time + 10 : 0, updateKnown ? time + 20 : 0);
            log.SwapCalled(frame, time + 50);
        }

        /// <summary>
        /// Closes a line and waits until the file has this many lines. The log keeps a line open while the one before is being written.
        /// </summary>
        private void closeLine(WaylandFrameLog log, long time, int expectedLines)
        {
            Assert.That(SpinWait.SpinUntil(() =>
            {
                log.CloseLineIfDue(time);
                return File.Exists(path) && File.ReadAllText(path).Count(c => c == '\n') >= expectedLines;
            }, TimeSpan.FromSeconds(10)), Is.True);
        }

        private static void assertCounts(JObject line, int made, int discarded, int dropped) =>
            Assert.That(((int)line["made"]!, (int)line["discarded"]!, (int)line["dropped"]!), Is.EqualTo((made, discarded, dropped)));

        private JObject[] readLines() => File.ReadAllLines(path).Select(JObject.Parse).ToArray();
    }
}
