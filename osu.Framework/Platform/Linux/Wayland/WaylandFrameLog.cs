// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using osu.Framework.Audio.Sample;
using osu.Framework.Development;
using osu.Framework.Logging;
using osu.Framework.Platform.Linux.Native;
using osu.Framework.Timing;

namespace osu.Framework.Platform.Linux.Wayland
{
    /// <summary>
    /// Writes when each step of each shown frame happened to a file, for tools which follow frames from the input to the screen.
    /// Set OSU_FRAMEWORK_FRAME_LOG to the path of the file to turn it on.
    /// </summary>
    /// <remarks>
    /// The file has one JSON object per line. All times are CLOCK_MONOTONIC in nanoseconds, or null when they are not known.
    ///
    /// The first line has the format <c>version</c>, the <c>pid</c>, the <c>unit</c> of the times, and the same moment
    /// as <c>monotonic</c> and as <c>unix</c> time.
    ///
    /// From the first frame with focus on, a line follows about every second while the game draws, with
    /// <list type="bullet">
    /// <item><c>time</c>: when the line was closed.</item>
    /// <item><c>made</c>, <c>discarded</c>: how many frames were swapped, and how many the compositor reported as never shown, since the line before.</item>
    /// <item><c>dropped</c>: how many shown frames and presses are missing in the log, as they did not fit in its buffers.</item>
    /// <item><c>refresh</c>: the refresh interval of the output which showed the newest frame, or 0 when the compositor reports none, such as with VRR.
    /// null when no frame was shown.</item>
    /// <item><c>frames</c>: the shown frames, in the order they were shown. None from while the window was not focused. <c>update</c> and <c>update_end</c>: its update frame started and finished.
    /// <c>draw</c>: the draw thread started, with frame pacing after its sleep (it can still wait for an update frame then).
    /// <c>swap</c>: the buffer swap was called. <c>gpu</c>: the GPU finished, as seen by the thread waiting for it, so slightly late.
    /// <c>shown</c>: the presentation time exactly as the compositor sent it.
    /// <c>primary</c>: whether it was planned as the frame to be shown (true) or as a backup (false), or null when it was not paced.
    /// <c>update_cpu</c>, <c>update_wait</c>, <c>update_gc</c>: how long the update thread ran on a CPU between <c>update</c> and <c>update_end</c>,
    /// how long it was ready but waited for a CPU, and how long garbage collections paused it. It slept for the rest.
    /// <c>draw_cpu</c>, <c>draw_wait</c>, <c>draw_gc</c>: the same for the draw thread, between <c>draw</c> and <c>swap</c>. It also sleeps there when it waits for an update frame.
    /// <c>start_wait</c>: how long the draw thread waited for a CPU before <c>draw</c>, after the sleep of the frame pacing. All are durations.
    /// <c>game_time</c>: the time of the game's own clock which the frame shows, as reported with <see cref="GameHost.LogGameTime"/>, such as the position in the song. It can be negative.
    /// null when the game reported none for the update frame.</item>
    /// <item><c>late</c>: the frames planned to be shown which never were, as they were too late and a newer one replaced them.
    /// Besides the steps above, <c>planned</c>: when the draw thread was to start, <c>target</c>: when the GPU was to be finished,
    /// <c>vblank</c>: when the frame was to be shown.</item>
    /// <item><c>presses</c>: the button presses. <c>arrived</c>: the input handler received it. <c>update</c>: the update frame which handled it started.
    /// The first shown frame whose <c>update</c> is not earlier shows its effect, and can be in a later line.</item>
    /// <item><c>states</c>: what the game did, as it reported with <see cref="GameHost.LogGameState"/>, and <c>since</c> when.
    /// The first one can be from before the line. Empty when the game reports nothing.</item>
    /// <item><c>sounds</c>: the samples which were played for the first time since they were loaded, except muted and long ones.
    /// <c>silence</c>: how long the sample is silent at its start. <c>start</c>: how long until it is loud. Both are durations.</item>
    /// <item><c>played</c>: each time a sample was played. <c>update</c>: the update frame which played it started,
    /// the same time as in <c>presses</c> when that frame also handled a press. <c>called</c>: the game played it,
    /// which for a hit sound is when it judged the hit. <c>started</c>: the audio thread started it,
    /// so that the next write to the sound card has it.</item>
    /// <item><c>allocated</c>: how many bytes all threads allocated since the start of the process.</item>
    /// <item><c>collections</c>: the garbage collections which finished since the line before. When there were several of one kind (gen0 and gen1, blocking gen2,
    /// background gen2), only the last one of it. <c>index</c>: its number since the start of the process. <c>pause</c>: how long it paused all threads.
    /// <c>before</c>, <c>after</c>: the bytes in gen0, gen1, gen2, the large and the pinned object heap.</item>
    /// </list>
    ///
    /// The draw and update threads only fill preallocated buffers. Another thread formats and writes them.
    /// </remarks>
    internal sealed class WaylandFrameLog : ISampleStartLog, IDisposable
    {
        private const int format_version = 1;

        private const long line_interval = 1_000_000_000;

        /// <summary>
        /// Enough for a few seconds of shown frames, in case writing a line takes that long.
        /// </summary>
        internal const int MAX_FRAMES_PER_LINE = 2048;

        private const int max_frames_in_flight = 256;
        private const int max_late_frames = 512;
        private const int max_presses = 256;
        private const int max_states = 64;
        private const int max_sounds = 256;
        private const int max_sample_starts = 1024;

        private readonly string path;
        private readonly Thread thread;
        private readonly AutoResetEvent lineReady = new AutoResetEvent(false);
        private volatile bool disposed;

        // Used by the draw thread.
        private readonly Frame[] inFlight = new Frame[max_frames_in_flight];
        private readonly Line[] lines = { new Line(), new Line() };
        private int currentLine;
        private long lineStarted = -1;
        private Frame drawing;
        private ulong? lastGpuFrame;

        /// <summary>
        /// The line which the writing thread works on. It sets this to null when it is done, and never does once writing failed.
        /// </summary>
        private volatile Line? closedLine;

        // Presses go from the update thread to the draw thread. Each index is only written by one of them.
        private readonly Press[] presses = new Press[max_presses];
        private int pressesAdded;
        private int pressesTaken;
        private int pressesDropped;
        private long updateFrameStart;
        private ThreadTimes? updateThreadStart;
        private long? gameTime;

        /// <summary>
        /// The states since the last line was closed, after the one which the game was in then. Also the lock for itself.
        /// </summary>
        private readonly List<GameState> states = new List<GameState>(max_states);

        /// <summary>
        /// The samples played since the last line was closed. Also the lock for itself.
        /// </summary>
        private readonly List<Sound> sounds = new List<Sound>();

        /// <summary>
        /// When samples started since the last line was closed. Also the lock for itself.
        /// </summary>
        private readonly List<SampleStart> sampleStarts = new List<SampleStart>(max_sample_starts);

        private WaylandFrameLog(string path)
        {
            this.path = path;

            thread = new Thread(run)
            {
                Name = "FrameLog",
                IsBackground = true,
            };
            thread.Start();
        }

        /// <summary>
        /// Starts the log, or returns <c>null</c> when it is not asked for.
        /// </summary>
        public static WaylandFrameLog? Create()
        {
            string? path = Environment.GetEnvironmentVariable("OSU_FRAMEWORK_FRAME_LOG");
            return string.IsNullOrEmpty(path) ? null : new WaylandFrameLog(path);
        }

        #region Update thread

        /// <param name="time">When the update frame started, or 0 when frames are not logged yet.</param>
        public void UpdateFrameStarted(long time)
        {
            updateFrameStart = time;
            updateThreadStart = time > 0 ? ThreadTimes.Read() : null;
            gameTime = null;
        }

        /// <summary>
        /// The time of the game's clock in the current update frame, if the game reported one.
        /// </summary>
        public long? GameTime => gameTime;

        /// <param name="milliseconds">The time of the game's clock in the current update frame.</param>
        public void GameTimeChanged(double milliseconds) => gameTime = double.IsFinite(milliseconds) ? (long)(milliseconds * 1_000_000) : null;

        /// <summary>
        /// What the update thread did since the current update frame started.
        /// </summary>
        public ThreadTimes? UpdateThreadTimes() => ThreadTimes.Read() - updateThreadStart;

        /// <summary>
        /// The current update frame handles a button press.
        /// </summary>
        /// <param name="arrived">The <see cref="Stopwatch"/> timestamp of the press, which is CLOCK_MONOTONIC in nanoseconds on Linux.</param>
        public void PressHandled(long arrived)
        {
            if (updateFrameStart <= 0)
                return;

            int added = pressesAdded;

            if (added - Volatile.Read(ref pressesTaken) >= max_presses)
            {
                Interlocked.Increment(ref pressesDropped);
                return;
            }

            presses[added % max_presses] = new Press { Arrived = arrived, Update = updateFrameStart };
            Volatile.Write(ref pressesAdded, added + 1);
        }

        /// <param name="since">When the game started to do this.</param>
        /// <param name="state">What it does.</param>
        public void StateChanged(long since, string state)
        {
            lock (states)
            {
                if (states.Count > 0 && states[^1].State == state)
                    return;

                // No line is closed before the first frame with focus.
                if (states.Count == max_states)
                    states.RemoveAt(0);

                states.Add(new GameState { Since = since, State = state });
            }
        }

        #endregion

        /// <summary>
        /// A sample was played for the first time. Can be called on any thread.
        /// </summary>
        public void SamplePlayed(string name, SampleOnset onset)
        {
            lock (sounds)
            {
                if (sounds.Count < max_sounds)
                    sounds.Add(new Sound { Name = name, Onset = onset });
            }
        }

        /// <inheritdoc/>
        public long CurrentUpdateFrame => ThreadSafety.IsUpdateThread ? updateFrameStart : 0;

        /// <inheritdoc/>
        public void SampleStarted(long updateFrame, long played)
        {
            long now = WaylandFramePacing.Now();

            lock (sampleStarts)
            {
                // No line is closed before the first frame with focus.
                if (sampleStarts.Count < max_sample_starts)
                    sampleStarts.Add(new SampleStart { Update = updateFrame, Called = played, Started = now });
            }
        }

        #region Draw thread

        /// <param name="time">When the frame started.</param>
        /// <param name="primary">Whether the frame is planned to be the one shown, or null when it is not paced.</param>
        /// <param name="plan">What the frame pacing planned for the frame.</param>
        /// <param name="beforeSleep">The times of the draw thread before it slept until the frame.</param>
        /// <param name="drawThread">Its times now.</param>
        public void DrawStarted(long time, bool? primary, FramePlan plan = default, ThreadTimes? beforeSleep = null, ThreadTimes? drawThread = null)
            => drawing = new Frame { Draw = time, Primary = primary, Plan = plan, Slept = drawThread - beforeSleep, DrawThread = drawThread };

        /// <summary>
        /// The current frame draws the update frame which ran at this time (0 when unknown).
        /// </summary>
        /// <param name="started">When the update frame started.</param>
        /// <param name="finished">When it finished.</param>
        /// <param name="updateThread">What the update thread did in between.</param>
        /// <param name="gameTime">The time of the game's clock in it.</param>
        public void UpdateFrameTaken(long started, long finished, ThreadTimes? updateThread = null, long? gameTime = null)
        {
            drawing.GameTime = gameTime;
            drawing.Update = started;
            drawing.UpdateEnd = finished;
            drawing.UpdateThread = updateThread;
        }

        /// <param name="frame">The number of the frame.</param>
        /// <param name="time">When the swap is called.</param>
        /// <param name="drawThread">The times of the draw thread now.</param>
        public void SwapCalled(ulong frame, long time, ThreadTimes? drawThread = null)
        {
            drawing.Number = frame;
            drawing.Swap = time;
            drawing.DrawThread = drawThread - drawing.DrawThread;

            inFlight[frame % max_frames_in_flight] = drawing;
            lines[currentLine].Made++;
        }

        public void GpuFinished(ulong frame, long time)
        {
            lastGpuFrame = frame;

            ref var pending = ref inFlight[frame % max_frames_in_flight];

            if (pending.Swap > 0 && pending.Number == frame)
            {
                pending.Gpu = time;
                return;
            }

            // Already shown: one of the newest frames of the line.
            var line = lines[currentLine];

            for (int i = line.FrameCount - 1; i >= 0 && line.Frames[i].Number >= frame; i--)
            {
                if (line.Frames[i].Number == frame)
                    line.Frames[i].Gpu = time;
            }
        }

        public void Presented(ulong frame, long presentationTime, long refresh, bool vsync)
        {
            ref var pending = ref inFlight[frame % max_frames_in_flight];
            var line = lines[currentLine];

            if (pending.Swap <= 0 || pending.Number != frame || line.FrameCount == MAX_FRAMES_PER_LINE)
            {
                line.Dropped++;
                return;
            }

            line.Refresh = refresh;
            pending.Shown = presentationTime;
            line.Frames[line.FrameCount++] = pending;
            pending = default;
        }

        public void Discarded(ulong frame)
        {
            var line = lines[currentLine];
            line.Discarded++;

            ref var pending = ref inFlight[frame % max_frames_in_flight];

            if (pending.Swap <= 0 || pending.Number != frame)
                return;

            // Backups are discarded all the time.
            if (pending.Primary == true)
            {
                if (line.LateCount < max_late_frames)
                    line.Late[line.LateCount++] = pending;
                else
                    line.Dropped++;
            }

            pending = default;
        }

        /// <summary>
        /// Hands the frames shown so far to the writing thread, about once per second.
        /// </summary>
        public void CloseLineIfDue(long now)
        {
            if (lineStarted < 0)
                lineStarted = now;

            // When the line before is still being written, this one goes on.
            if (now - lineStarted < line_interval || closedLine != null)
                return;

            lineStarted = now;

            var line = lines[currentLine];
            currentLine = 1 - currentLine;
            var next = lines[currentLine];

            int count = line.FrameCount;
            while (count > 0 && waitsForGpu(line.Frames[count - 1], now))
                count--;

            for (int i = count; i < line.FrameCount; i++)
                next.Frames[next.FrameCount++] = line.Frames[i];

            line.FrameCount = count;
            closeLine(line, now);

            closedLine = line;
            lineReady.Set();
        }

        /// <summary>
        /// Whether the GPU time of a shown frame can still arrive. It is reported by another thread, so it can come after the presentation.
        /// GPU times arrive in frame order, so a frame has none if a later frame has one.
        /// </summary>
        private bool waitsForGpu(in Frame frame, long now) => frame.Gpu <= 0 && frame.Number > lastGpuFrame && now - frame.Shown < line_interval;

        private void closeLine(Line line, long now)
        {
            line.Time = now;
            line.Dropped += Interlocked.Exchange(ref pressesDropped, 0);

            int added = Volatile.Read(ref pressesAdded);
            int taken = pressesTaken;

            while (taken != added)
                line.Presses[line.PressCount++] = presses[taken++ % max_presses];

            Volatile.Write(ref pressesTaken, taken);

            lock (states)
            {
                line.States.AddRange(states);

                if (states.Count > 1)
                    states.RemoveRange(0, states.Count - 1);
            }

            lock (sounds)
            {
                line.Sounds.AddRange(sounds);
                sounds.Clear();
            }

            lock (sampleStarts)
            {
                line.SampleStarts.AddRange(sampleStarts);
                sampleStarts.Clear();
            }
        }

        #endregion

        #region Writing thread

        private static readonly GCKind[] collection_kinds = { GCKind.Ephemeral, GCKind.FullBlocking, GCKind.Background };

        private long lastCollection = GC.GetGCMemoryInfo(GCKind.Any).Index;

        private void run()
        {
            try
            {
                // Without a buffer, so that each line is written at once.
                using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 0);
                var buffer = new ArrayBufferWriter<byte>(1 << 16);
                using var json = new Utf8JsonWriter(buffer);

                void endLine()
                {
                    json.Flush();
                    json.Reset();
                    buffer.Write("\n"u8);
                    file.Write(buffer.WrittenSpan);
                    buffer.ResetWrittenCount();
                }

                writeHeader(json);
                endLine();

                while (true)
                {
                    lineReady.WaitOne();
                    bool last = disposed;

                    if (closedLine is Line line)
                    {
                        writeLine(json, line);
                        endLine();
                        line.Clear();
                        closedLine = null;
                    }

                    if (!last)
                        continue;

                    // The other threads have stopped, so the unfinished line can be used here.
                    if (lineStarted >= 0)
                    {
                        closeLine(lines[currentLine], WaylandFramePacing.Now());
                        writeLine(json, lines[currentLine]);
                        endLine();
                    }

                    return;
                }
            }
            catch (Exception e)
            {
                Logger.Log($"Stopped writing the frame log to {path}: {e.Message}");
            }
        }

        private static void writeHeader(Utf8JsonWriter json)
        {
            long monotonic = WaylandFramePacing.Now();
            long unix = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * TimeSpan.NanosecondsPerTick;

            json.WriteStartObject();
            json.WriteNumber("version", format_version);
            json.WriteNumber("pid", Environment.ProcessId);
            json.WriteString("unit", "ns");
            json.WriteNumber("monotonic", monotonic);
            json.WriteNumber("unix", unix);
            json.WriteEndObject();
        }

        private void writeLine(Utf8JsonWriter json, Line line)
        {
            json.WriteStartObject();
            json.WriteNumber("time", line.Time);
            json.WriteNumber("made", line.Made);
            json.WriteNumber("discarded", line.Discarded);
            json.WriteNumber("dropped", line.Dropped);
            writeDuration(json, "refresh", line.Refresh);

            json.WriteStartArray("frames");

            foreach (ref readonly var frame in line.Frames.AsSpan(0, line.FrameCount))
            {
                json.WriteStartObject();
                writeSteps(json, frame);
                writeTime(json, "shown", frame.Shown);

                if (frame.Primary is bool primary)
                    json.WriteBoolean("primary", primary);
                else
                    json.WriteNull("primary");

                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("late");

            foreach (ref readonly var frame in line.Late.AsSpan(0, line.LateCount))
            {
                json.WriteStartObject();
                writeSteps(json, frame);
                writeTime(json, "planned", frame.Plan.Start);
                writeTime(json, "target", frame.Plan.Target);
                writeTime(json, "vblank", frame.Plan.Vblank);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("presses");

            foreach (ref readonly var press in line.Presses.AsSpan(0, line.PressCount))
            {
                json.WriteStartObject();
                writeTime(json, "arrived", press.Arrived);
                writeTime(json, "update", press.Update);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("states");

            foreach (var state in line.States)
            {
                json.WriteStartObject();
                writeTime(json, "since", state.Since);
                json.WriteString("state", state.State);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("sounds");

            foreach (var sound in line.Sounds)
            {
                json.WriteStartObject();
                json.WriteString("name", sound.Name);
                json.WriteNumber("silence", (long)(sound.Onset.Silence * 1_000_000));
                json.WriteNumber("start", (long)(sound.Onset.Start * 1_000_000));
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("played");

            foreach (var sample in line.SampleStarts)
            {
                json.WriteStartObject();
                writeTime(json, "update", sample.Update);
                writeTime(json, "called", sample.Called);
                writeTime(json, "started", sample.Started);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            writeCollections(json);
            json.WriteEndObject();
        }

        private void writeCollections(Utf8JsonWriter json)
        {
            json.WriteNumber("allocated", GC.GetTotalAllocatedBytes());
            json.WriteStartArray("collections");

            long newest = lastCollection;

            foreach (var kind in collection_kinds)
            {
                var info = GC.GetGCMemoryInfo(kind);

                if (info.Index <= lastCollection)
                    continue;

                newest = Math.Max(newest, info.Index);

                long pause = 0;
                foreach (var duration in info.PauseDurations)
                    pause += duration.Ticks * TimeSpan.NanosecondsPerTick;

                json.WriteStartObject();
                json.WriteNumber("index", info.Index);
                json.WriteNumber("generation", info.Generation);
                json.WriteBoolean("background", info.Concurrent);
                json.WriteBoolean("compacted", info.Compacted);
                json.WriteNumber("pause", pause);
                json.WriteNumber("promoted", info.PromotedBytes);

                json.WriteStartArray("before");
                foreach (var generation in info.GenerationInfo)
                    json.WriteNumberValue(generation.SizeBeforeBytes);
                json.WriteEndArray();

                json.WriteStartArray("after");
                foreach (var generation in info.GenerationInfo)
                    json.WriteNumberValue(generation.SizeAfterBytes);
                json.WriteEndArray();

                json.WriteEndObject();
            }

            lastCollection = newest;
            json.WriteEndArray();
        }

        private static void writeSteps(Utf8JsonWriter json, in Frame frame)
        {
            writeTime(json, "update", frame.Update);
            writeTime(json, "update_end", frame.UpdateEnd);
            writeTime(json, "draw", frame.Draw);
            writeTime(json, "swap", frame.Swap);
            writeTime(json, "gpu", frame.Gpu);
            writeDuration(json, "update_cpu", frame.UpdateThread?.Cpu);
            writeDuration(json, "update_wait", frame.UpdateThread?.Waited);
            writeDuration(json, "update_gc", frame.UpdateThread?.Collected);
            writeDuration(json, "draw_cpu", frame.DrawThread?.Cpu);
            writeDuration(json, "draw_wait", frame.DrawThread?.Waited);
            writeDuration(json, "draw_gc", frame.DrawThread?.Collected);
            writeDuration(json, "start_wait", frame.Slept?.Waited);
            writeDuration(json, "game_time", frame.GameTime);
        }

        private static void writeDuration(Utf8JsonWriter json, string name, long? duration)
        {
            if (duration is long known)
                json.WriteNumber(name, known);
            else
                json.WriteNull(name);
        }

        private static void writeTime(Utf8JsonWriter json, string name, long time)
        {
            if (time > 0)
                json.WriteNumber(name, time);
            else
                json.WriteNull(name);
        }

        #endregion

        /// <summary>
        /// Writes what is left. Call when the draw and update threads have stopped.
        /// </summary>
        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;
            lineReady.Set();

            // Do not hold up the exit for a disk which does not respond.
            if (thread.Join(TimeSpan.FromSeconds(2)))
                lineReady.Dispose();
        }

        /// <summary>
        /// The times of one frame, 0 when unknown.
        /// </summary>
        private struct Frame
        {
            public ulong Number;
            public long Update, UpdateEnd, Draw, Swap, Gpu, Shown;
            public bool? Primary;
            public FramePlan Plan;
            public ThreadTimes? UpdateThread, DrawThread, Slept;
            public long? GameTime;
        }

        private struct Press
        {
            public long Arrived, Update;
        }

        private struct GameState
        {
            public long Since;
            public string State;
        }

        private struct Sound
        {
            public string Name;
            public SampleOnset Onset;
        }

        private struct SampleStart
        {
            public long Update, Called, Started;
        }

        private sealed class Line
        {
            public readonly Frame[] Frames = new Frame[MAX_FRAMES_PER_LINE];
            public readonly Frame[] Late = new Frame[max_late_frames];
            public readonly Press[] Presses = new Press[max_presses];
            public readonly List<GameState> States = new List<GameState>(max_states);
            public readonly List<Sound> Sounds = new List<Sound>();
            public readonly List<SampleStart> SampleStarts = new List<SampleStart>(max_sample_starts);

            public long Time;
            public long? Refresh;
            public int Made, Discarded, Dropped, FrameCount, LateCount, PressCount;

            public void Clear()
            {
                Made = Discarded = Dropped = FrameCount = LateCount = PressCount = 0;
                Refresh = null;
                States.Clear();
                Sounds.Clear();
                SampleStarts.Clear();
            }
        }
    }
}
