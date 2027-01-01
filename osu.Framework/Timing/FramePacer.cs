// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;

namespace osu.Framework.Timing
{
    /// <summary>
    /// Times draw frames to the display, so that the frame shown at each vblank is always about equally old.
    /// </summary>
    /// <remarks>
    /// Without pacing, a game drawing faster than the display refreshes shows whichever frame was newest at the compositor's deadline,
    /// which was drawn anywhere up to one draw frame earlier. In fast movement that changing age shows as uneven steps.
    ///
    /// The pacer draws one frame per refresh, planned to be ready <see cref="Lead"/> before the vblank, so that the compositor shows it,
    /// and every shown frame has the same age. More frames would not make the shown one newer, and a compositor which composites
    /// right after a vblank would take the first of them, so that the newest waits for almost a whole refresh.
    /// Frames are not paced while the CPU or the GPU needs more than a refresh for each (see <see cref="KeepsUp"/>).
    ///
    /// A frame is planned to take <see cref="DrawTime"/>, from when it was planned to start until the GPU finished it, so that it also covers
    /// how late the draw thread wakes up: a peak follower of the recent frames,
    /// which rises with two slower frames in a row, to the faster of them (by at most <see cref="max_draw_time_rise"/> per frame),
    /// and comes down slowly, so that the age of the shown frames does not jump. A single slow frame does not move it, as the next ones
    /// are mostly as fast as before: starting them earlier would only make them older.
    /// While it is far above the slowest frame of the last <see cref="draw_time_window"/>, as after loading, it comes down quickly.
    /// It only follows a slower frame after that frame was late, so frames start <see cref="DrawMargin"/> earlier than it asks for.
    /// The margin is learned like the lead, aiming at one late frame per <see cref="target_late_interval"/>: each slightly late frame
    /// whose vblank showed nothing new raises it by <see cref="lead_step"/>, and in between it comes down slowly.
    /// So it is only as long as the frame times vary.
    /// It is a share of the draw time, as slower frames also vary more: it shrinks at once when the frames get lighter.
    /// Hitches do not change it, as no reasonable margin covers them.
    ///
    /// The lead covers how long before the vblank the compositor takes the frame. It is learned from the presentation feedback,
    /// aiming at one missed vblank per <see cref="target_miss_interval"/>: each frame which was ready on time but missed its vblank
    /// raises the lead by <see cref="lead_step"/>, and in between it comes down slowly, so it stays just above what the compositor needs.
    /// A miss repeats the frame before for one refresh. Frames which missed because they were ready later than planned
    /// (slower than the draw time) or after their vblank (hitches) do not change the lead, as no reasonable lead would have helped,
    /// nor do misses right after pacing (re)started, while frames from before can still be queued.
    /// Nor do slips of the compositor: a vblank which showed nothing new, although the frame for it had more spare time than one which made its vblank within
    /// the last second. The compositor or the driver missed that vblank, not the frame, and no lead helps against that.
    /// The same for a frame whose vblank showed an older frame which was itself shown later than planned: the compositor was still
    /// a refresh behind.
    ///
    /// A compositor which shows every frame, instead of only the newest, stays a refresh behind after a single late frame,
    /// as each next frame waits for the one before. After <see cref="behind_frames"/> frames in a row shown later than planned,
    /// the next frame is planned as many refreshes later, so that the queue drains. When that did not help, or not for long, the next try waits longer.
    /// A too short lead looks the same, except that skipping a refresh does not help. So such frames only raise the lead after it did not.
    ///
    /// A burst of misses which raised the lead by <see cref="burst_rise"/> or more, each less than <see cref="burst_window"/> after the one before,
    /// shows that the compositor's deadline jumped, as when it composites for a moment at a scene change, or right after the game came back.
    /// Such jumps usually last only seconds, but the lead would take a minute or more to come down at its normal pace,
    /// so <see cref="burst_window"/> after the burst's last miss the lead returns to where it was before the burst,
    /// with a time constant of <see cref="burst_return_time"/>. A miss on the way back (the compositor still needs more, as its deadline
    /// may come back down gradually) raises the lead as usual and pauses the return, twice as long after each such miss.
    /// The return ends when the pause would be longer than <see cref="target_miss_interval"/>, so a lasting jump costs only a few more misses.
    /// A single miss never starts a return, so that the lead does not keep going back to a lead which just missed.
    /// A frame shown at an earlier vblank than planned, although it was ready about when planned,
    /// shows that the lead is too long, so it comes down by <see cref="lead_step"/>. A frame ready much earlier than planned
    /// (faster than the draw time, as right after a hitch) says nothing about the lead.
    ///
    /// When the compositor reports its deadline for each frame (see <see cref="DeadlineReported"/>), the lead is never shorter than
    /// the longest deadline of the last <see cref="load_window"/>: the misses which teach the lead then only cover what the deadline does not,
    /// and the lead does not need misses to follow the deadline when it changes.
    /// A frame which was ready before the deadline and still missed was on time: the compositor or the display missed it,
    /// so it counts as a slip. With VRR, raising the lead for such misses would even cause more of them: a frame which is ready
    /// before the previous one was shown can only be composited after that, which stretches the refresh.
    /// But when more of these frames missed than made it during the last second, the reported deadline is too short.
    /// The lead then learns from such misses too, until it came back down to the deadline without them.
    ///
    /// A frame can wait shortly for a running update frame, until <see cref="UpdateWaitEnd"/>, as with that one missed, its input would be shown
    /// a whole refresh later. The wait only uses time which the frame has left when it draws as fast as 3 of 4 recent ones,
    /// and <see cref="update_wait_room"/>.
    /// It is not part of the draw time, and no miss which it can have caused changes the lead or the margin,
    /// as otherwise all frames would start earlier for the few which wait.
    ///
    /// When the GPU finish times are not known, frames count as finished when their swap returned, and the lead covers the GPU time too.
    /// All times are in nanoseconds of one monotonic clock, the one the presentation feedback uses.
    /// </remarks>
    internal sealed class FramePacer
    {
        private const long lead_step = 250_000;
        private const long initial_lead = 1_000_000;
        private const long target_miss_interval = 10_000_000_000;

        /// <summary>
        /// Longer than <see cref="target_miss_interval"/>, as frame times always vary, while the compositor's deadline mostly stays.
        /// A repeated refresh is seen more easily than the few tenths of a millisecond which the margin costs.
        /// </summary>
        private const long target_late_interval = 60_000_000_000;

        /// <summary>
        /// The lead and the margin come down twice as fast after each of this many target intervals without a miss
        /// (up to <see cref="max_descent_speedup"/>), so that they recover quickly when they are far too high.
        /// </summary>
        private const int descent_speedup_intervals = 2;

        private const int max_descent_speedup = 16;

        /// <summary>
        /// The longest gap between presentations which counts for the descent of the lead, so that pauses do not lower it.
        /// </summary>
        private const long max_descent_gap = 100_000_000;

        /// <summary>
        /// Counted misses less than this apart belong to one burst. The return after a burst starts this long after its last miss.
        /// </summary>
        private const long burst_window = 1_000_000_000;

        /// <summary>
        /// How much a burst of misses must raise the lead for the lead to return to where it was before the burst.
        /// </summary>
        private const long burst_rise = 2 * lead_step;

        /// <summary>
        /// The time constant of the lead's return to where it was before a burst of misses.
        /// </summary>
        private const long burst_return_time = 2_000_000_000;

        private const long initial_draw_time = 1_000_000;
        private const long max_draw_time_rise = 500_000;

        /// <summary>
        /// The longest draw time, in refreshes. The CPU works on a frame while the GPU works on the one before,
        /// so frames which take almost a refresh on each keep up, but each takes almost two refreshes from its start.
        /// </summary>
        private const int max_draw_refreshes = 2;

        /// <summary>
        /// The time constant of the draw time coming down (by 1/10000 of itself per millisecond), slow enough that the age stays about the same
        /// between slower frames, which can come several times per second.
        /// </summary>
        private const long draw_time_decay = 10_000_000_000;

        private const long draw_time_window = 500_000_000;

        /// <summary>
        /// How far the draw time can stay above the slowest recent frame without coming down quickly.
        /// </summary>
        private const long draw_time_room = 250_000;

        private const long fast_draw_time_decay = 200_000_000;

        private const int behind_frames = 4;
        private const long min_skip_pause = 250_000_000;
        private const long max_skip_pause = 60_000_000_000;

        /// <summary>
        /// Being behind again this soon after skipping a refresh means that skipping does not help for long.
        /// </summary>
        private const long skip_memory = 1_000_000_000;

        /// <summary>
        /// The longest wait for a running update frame. Covers the rest of a usual one, but not of a hitch.
        /// </summary>
        private const long max_update_wait = 300_000;

        /// <summary>
        /// How much later than planned a frame can be ready because of that wait. Being slightly late rarely misses the vblank,
        /// while without the update frame, its input is always shown a refresh later.
        /// </summary>
        private const long update_wait_room = 60_000;

        /// <summary>
        /// Frames which are ready later than planned by more than this are late; their misses do not raise the lead.
        /// </summary>
        private const long late_tolerance = lead_step;

        /// <summary>
        /// The lower bound of <see cref="stretchTolerance"/>: the noise of vblank timestamps.
        /// </summary>
        private const long min_stretch_tolerance = 250_000;

        /// <summary>
        /// How long after pacing (re)started misses do not raise the lead.
        /// </summary>
        private const long settle_time = 500_000_000;

        /// <summary>
        /// How long the spare time of frames which made their vblank is remembered, to recognise slips of the compositor.
        /// </summary>
        private const long slip_memory = 1_000_000_000;

        /// <summary>
        /// How much more spare time than a recent frame which made its vblank a missed one needs to count as a slip.
        /// </summary>
        private const long slip_margin = 100_000;

        /// <summary>
        /// How long frames must keep missing before the reported deadline counts as too short, so that a short hitch does not.
        /// </summary>
        private const long deadline_distrust_time = 100_000_000;

        private const int max_frames_in_flight = 64;

        /// <summary>
        /// How many frames in a row the compositor has to tear for until frames are not paced.
        /// It can also tear only for late frames (adaptive vertical sync), and the vblank timing stays valid then.
        /// </summary>
        private const int min_torn_frames = 4;
        private const long load_window = 1_000_000_000;

        /// <summary>
        /// The recent frames which decide whether pacing stops, so that a sudden heavier scene does not queue frames for long.
        /// </summary>
        private const long short_load_window = 250_000_000;
        private const long load_update_interval = 100_000_000;

        private readonly bool readyTimesReported;

        /// <summary>
        /// How long recent frames occupied the CPU (until their swap returned) and the GPU (not counting time waiting for the frame before).
        /// The frames keep up when both fit into a refresh.
        /// </summary>
        private readonly Queue<(long At, long Time)> cpuTimes = new Queue<(long, long)>(), gpuTimes = new Queue<(long, long)>();

        /// <summary>
        /// How long recent paced frames took from their actual start until the GPU finished them.
        /// </summary>
        private readonly Queue<(long At, long Time)> pacedDrawTimes = new Queue<(long, long)>();

        /// <summary>
        /// The <see cref="pacedDrawTimes"/> which 3 of 4 frames do not exceed, or 0 when there are none.
        /// </summary>
        private long usualDrawTime;

        private readonly Dictionary<ulong, PacedFrame> inFlight = new Dictionary<ulong, PacedFrame>();

        /// <summary>
        /// When recent frames made their vblank, and how long before it they were ready.
        /// </summary>
        private readonly Queue<(long At, long Spare)> recentHits = new Queue<(long, long)>();

        /// <summary>
        /// How many recent frames which made their vblank are remembered.
        /// </summary>
        internal int RememberedHits => recentHits.Count;

        /// <summary>
        /// The deadlines the compositor reported for recent frames.
        /// </summary>
        private readonly Queue<(long At, long Time)> deadlines = new Queue<(long, long)>();

        /// <summary>
        /// The longest deadline of the last <see cref="load_window"/>, or 0 when none was reported.
        /// </summary>
        private long deadline;

        /// <summary>
        /// When recent frames missed their vblank although they were ready before the reported deadline.
        /// </summary>
        private readonly Queue<long> missesBeforeDeadline = new Queue<long>();

        /// <summary>
        /// Whether the compositor needs frames earlier than the deadline it reports, so that the lead must learn it from all misses.
        /// </summary>
        private bool deadlineTooShort;

        private long lastVblank = -1;
        private long refreshInterval;
        private int tornInRow;

        private long lead = initial_lead;
        private long leadUpdated = -1;
        private long lastCountedMiss = -1;

        /// <summary>
        /// The lead before the latest burst of counted misses, or -1 before the first.
        /// </summary>
        private long burstBase = -1;

        /// <summary>
        /// The lead to return to after a burst of misses, or -1 when not returning.
        /// </summary>
        private long returnTo = -1;

        /// <summary>
        /// How long after the last counted miss the return (re)starts.
        /// </summary>
        private long returnPause;

        private long drawTime = -1;
        private long drawTimeUpdated;
        private long previousDrawTime = long.MaxValue;
        private readonly Queue<(long At, long Time)> recentDrawTimes = new Queue<(long, long)>();

        /// <summary>
        /// The planned vblanks of the frames not shown yet. Unlike <see cref="inFlight"/>, also of those whose vblank already passed.
        /// </summary>
        private readonly Queue<(ulong Frame, long Vblank)> plannedVblanks = new Queue<(ulong, long)>();

        private int behindInRow;
        private int refreshesBehind;
        private int refreshesToSkip;
        private bool caughtUp = true;
        private bool skipFailed;
        private long lastSkip = long.MinValue;
        private long skipPause = min_skip_pause;

        /// <summary>
        /// The margin as a share of <see cref="DrawTime"/>.
        /// </summary>
        private double drawMarginShare;

        /// <summary>
        /// How long frames were paced since the last late frame which raised the margin.
        /// </summary>
        private long pacedWithoutLate;

        private long lastReady = long.MinValue;
        private long lastLoadUpdate = long.MinValue;

        private long lastShownAt = long.MinValue;
        private long lastShownAge = -1;

        /// <summary>
        /// When frames started to be paced, or -1 when they are not paced.
        /// </summary>
        private long pacedSince = -1;

        private long lastPlanned = long.MinValue;

        private ulong nextFrame;
        private long lastTarget = long.MinValue;
        private long frameStart = -1;
        private PacedFrame? planned;

        /// <param name="readyTimesReported">Whether <see cref="FrameReady"/> reports when the GPU finished each frame.</param>
        /// <param name="initialLead">The lead before any was learned.</param>
        public FramePacer(bool readyTimesReported = false, long initialLead = FramePacer.initial_lead)
        {
            this.readyTimesReported = readyTimesReported;
            lead = initialLead;
        }

        /// <summary>
        /// Whether the vblank timing is known, so that frames can be paced.
        /// </summary>
        public bool Active => lastVblank >= 0 && refreshInterval > 0;

        /// <summary>
        /// Whether the compositor shows each frame at once, so that frames are not paced.
        /// Not when it only tears for frames which are late for their vblank.
        /// </summary>
        public bool IsTearing { get; private set; }

        public long RefreshInterval => refreshInterval;

        /// <summary>
        /// Whether the CPU and the GPU keep up with one frame per refresh. When not, frames are not paced.
        /// </summary>
        public bool KeepsUp { get; private set; } = true;

        /// <summary>
        /// How long before its vblank a frame should be ready.
        /// </summary>
        public long Lead => refreshInterval > 0 ? Math.Min(effectiveLead, refreshInterval) : effectiveLead;

        /// <summary>
        /// The longest deadline the compositor reported for the frames of the last second, or 0 when it does not report them.
        /// </summary>
        public long CompositorDeadline => deadline;

        private long effectiveLead => Math.Max(lead, deadline);

        /// <summary>
        /// How long a frame is planned to take from its start until the GPU finished it, at most <see cref="max_draw_refreshes"/> refreshes.
        /// </summary>
        public long DrawTime
        {
            get
            {
                long time = drawTime >= 0 ? drawTime : initial_draw_time;
                return refreshInterval > 0 ? Math.Min(time, max_draw_refreshes * refreshInterval) : time;
            }
        }

        /// <summary>
        /// How much earlier than <see cref="DrawTime"/> asks for frames start, for frames slower than the recent ones.
        /// </summary>
        public long DrawMargin => Math.Min((long)(drawMarginShare * DrawTime), maximumDrawMargin);

        private long maximumDrawMargin => refreshInterval > 0 ? Math.Min(DrawTime, refreshInterval / 4) : DrawTime;

        /// <summary>
        /// The busier of the CPU and the GPU per frame (in 9 of 10 recent frames).
        /// </summary>
        public long FrameCost => Math.Max(CpuCost, GpuCost);

        /// <summary>
        /// How long recent frames took on the CPU (until their swap returned) and on the GPU, in 9 of 10 frames.
        /// </summary>
        public long CpuCost { get; private set; }

        public long GpuCost { get; private set; }

        public PacerStatistics Statistics;

        /// <summary>
        /// Returns when the next frame should start. When frames are not paced, this is <paramref name="now"/>.
        /// </summary>
        public long NextFrameStart(long now)
        {
            planned = null;

            if (!Active)
            {
                pacedSince = -1;
                return now;
            }

            if (deadlines.Count > 0)
            {
                trim(deadlines, now);
                deadline = deadlines.Count > 0 ? deadlines.Max(d => d.Time) : 0;
            }

            updateKeepsUp(now);

            if (!KeepsUp)
            {
                pacedSince = -1;
                return now;
            }

            // Also after a pause, such as while the window was not focused.
            if (pacedSince < 0 || now - lastPlanned > settle_time)
                pacedSince = now;

            lastPlanned = now;

            long draw = DrawTime;
            long currentLead = Lead;

            // The earliest a frame can be ready, and never two frames for one vblank.
            long earliest = Math.Max(now + draw, lastTarget == long.MinValue ? long.MinValue : lastTarget + refreshInterval / 2 + 1);

            // The first vblank which a frame can still be ready for in time.
            long vblanks = divideRoundingUp(earliest - (lastVblank - currentLead), refreshInterval);

            vblanks += refreshesToSkip;
            Statistics.SkippedRefreshes += refreshesToSkip;
            refreshesToSkip = 0;

            long vblank = lastVblank + vblanks * refreshInterval;
            long target = vblank - currentLead;

            // The margin only moves the start, so that it never makes a frame skip a vblank.
            long start = Math.Max(now, target - draw - DrawMargin);

            planned = new PacedFrame
            {
                Target = target,
                PlannedStart = start,
                Vblank = vblank,
                Lead = currentLead,
                DrawMargin = DrawMargin,
                DrawMarginShare = drawMarginShare,
                Settling = now - pacedSince < settle_time,
            };

            return start;
        }

        /// <summary>
        /// Whether <see cref="NextFrameStart"/> planned the current frame. When it did not, the frame limiter must limit the frame rate.
        /// </summary>
        public bool NextIsPaced => planned != null;

        /// <summary>
        /// The plan for the next frame, all 0 when it is not paced.
        /// </summary>
        public FramePlan NextPlan => planned == null ? default : new FramePlan(planned.PlannedStart, planned.Target, planned.Vblank);

        /// <summary>
        /// Until when the frame planned by <see cref="NextFrameStart"/> can wait for a running update frame, when it is about to start
        /// at <paramref name="now"/>. This is <paramref name="now"/> when it must not wait.
        /// </summary>
        public long UpdateWaitEnd(long now) =>
            planned != null && usualDrawTime > 0 ? Math.Clamp(planned.Target - usualDrawTime + update_wait_room, now, now + max_update_wait) : now;

        /// <summary>
        /// The frame started drawing at <paramref name="now"/>, after it waited <paramref name="updateWait"/> for an update frame.
        /// </summary>
        public void BeginFrame(long now, long updateWait = 0)
        {
            frameStart = now;

            if (planned != null)
                planned.UpdateWait = updateWait;
        }

        /// <summary>
        /// The frame is about to be swapped. Returns its number for the presentation feedback.
        /// </summary>
        public ulong BeforeSwap() => nextFrame++;

        /// <summary>
        /// The swap of <paramref name="frame"/> returned at <paramref name="now"/>.
        /// </summary>
        public void AfterSwap(ulong frame, long now)
        {
            var paced = planned ?? new PacedFrame();
            paced.Start = frameStart;
            paced.Swapped = now;

            if (planned != null)
            {
                lastTarget = planned.Target;

                if (plannedVblanks.Count >= max_frames_in_flight)
                    plannedVblanks.Dequeue();
                plannedVblanks.Enqueue((frame, planned.Vblank));
            }

            planned = null;
            frameStart = -1;

            if (inFlight.Count >= max_frames_in_flight)
            {
                // Feedback can be lost, for example when the window is hidden.
                inFlight.Remove(inFlight.Keys.Min());
            }

            inFlight[frame] = paced;

            if (paced.Start >= 0)
                record(cpuTimes, now, now - paced.Start);

            if (!readyTimesReported)
                FrameReady(frame, now);
        }

        /// <summary>
        /// The GPU finished <paramref name="frame"/> at <paramref name="readyTime"/>.
        /// </summary>
        public void FrameReady(ulong frame, long readyTime)
        {
            if (!inFlight.TryGetValue(frame, out var paced) || paced.Ready >= 0)
                return;

            paced.Ready = readyTime;

            if (paced.Start >= 0)
            {
                recordDrawTime(readyTime - paced.DrawStart, readyTime, paced.Target >= 0);
                if (paced.Target >= 0)
                    record(pacedDrawTimes, readyTime, readyTime - paced.Start);
                record(gpuTimes, readyTime, Math.Max(0, readyTime - Math.Max(paced.Swapped, lastReady)));
            }

            lastReady = Math.Max(lastReady, readyTime);

            tryFinish(frame, paced);
        }

        /// <summary>
        /// The compositor showed <paramref name="frame"/> at <paramref name="presentationTime"/>.
        /// </summary>
        /// <param name="frame">The frame number from <see cref="BeforeSwap"/>.</param>
        /// <param name="presentationTime">When the frame was shown.</param>
        /// <param name="refresh">The refresh interval of the output, or 0 when it is unknown or variable.</param>
        /// <param name="vsync">Whether the frame was shown in step with the vblank (not torn).</param>
        public void Presented(ulong frame, long presentationTime, long refresh, bool vsync)
        {
            tornInRow = vsync ? 0 : tornInRow + 1;

            if (!vsync && Active && tornInRow < min_torn_frames)
            {
                onLateTear(frame, presentationTime);
                return;
            }

            IsTearing = !vsync;

            if (!vsync || refresh <= 0)
            {
                // Tearing or a variable refresh rate: there is no vblank to pace to.
                refreshInterval = 0;
                if (inFlight.Remove(frame))
                    Statistics.Unpaced++;
                return;
            }

            refreshInterval = refresh;
            lastVblank = Math.Max(lastVblank, presentationTime);

            Statistics.Shown++;

            if (lastShownAt != long.MinValue && presentationTime - lastShownAt > refresh * 3 / 2)
                Statistics.Repeats += (int)((presentationTime - lastShownAt + refresh / 2) / refresh) - 1;

            lastShownAt = Math.Max(lastShownAt, presentationTime);

            inFlight.TryGetValue(frame, out var shown);

            long shownVblank = takePlannedVblank(frame);
            if (shownVblank >= 0)
                updateBehind(presentationTime, shownVblank);

            if (shown != null)
            {
                shown.PresentedAt = presentationTime;

                if (shown.Target >= 0 && shown.Vblank > presentationTime + refresh / 2)
                    shown.Outcome = FrameOutcome.Early;

                if (shown.Start >= 0)
                    Statistics.RecordShownAge(presentationTime - shown.Start, ref lastShownAge);

                if (shown.Target >= 0)
                    descend(presentationTime);
            }

            // Which frames made their vblank: presentations arrive in vblank order, so a frame of an earlier vblank
            // which was not shown there missed it, and at this vblank its frame made it only if it is the one shown.
            long tolerance = refresh / 2;
            List<ulong>? resolved = null;

            foreach (var (number, paced) in inFlight)
            {
                if (paced.Target < 0 || paced.Outcome != FrameOutcome.Unknown)
                    continue;

                if (paced.Vblank < presentationTime - tolerance)
                {
                    // Nothing of this game was shown at its vblank.
                    paced.Outcome = FrameOutcome.Missed;
                    paced.NothingShown = true;
                }
                else if (paced.Vblank <= presentationTime + tolerance)
                {
                    // A newer frame shown at its vblank was planned for a later one, or not paced: that says nothing.
                    paced.Outcome = number == frame ? FrameOutcome.Made : number > frame ? FrameOutcome.Missed : FrameOutcome.NoInformation;

                    if (number == frame && presentationTime > paced.Vblank + stretchTolerance(refresh))
                    {
                        paced.Outcome = FrameOutcome.Missed;
                        paced.Stretched = true;
                    }

                    if (number > frame && !skipFailed && shownVblank >= 0 && shownVblank < presentationTime - tolerance)
                        paced.CompositorBehind = true;
                }
                else
                    continue;

                (resolved ??= new List<ulong>()).Add(number);
            }

            if (resolved != null)
            {
                foreach (ulong number in resolved)
                    tryFinish(number, inFlight[number]);
            }

            if (shown != null && inFlight.ContainsKey(frame))
                tryFinish(frame, shown);
        }

        private long takePlannedVblank(ulong frame)
        {
            while (plannedVblanks.TryPeek(out var next) && next.Frame <= frame)
            {
                plannedVblanks.Dequeue();
                if (next.Frame == frame)
                    return next.Vblank;
            }

            return -1;
        }

        private void updateBehind(long presentationTime, long plannedVblank)
        {
            int behind = (int)Math.Min((presentationTime - plannedVblank + refreshInterval / 2) / refreshInterval, max_frames_in_flight);

            if (behind <= 0)
            {
                behindInRow = 0;
                caughtUp = true;
                skipFailed = false;
                return;
            }

            refreshesBehind = behindInRow == 0 ? behind : Math.Min(refreshesBehind, behind);

            if (++behindInRow < behind_frames)
                return;

            if (!caughtUp)
                skipFailed = true;

            if (lastSkip != long.MinValue && presentationTime - lastSkip <= skipPause)
                return;

            bool helped = lastSkip == long.MinValue || (caughtUp && presentationTime - lastSkip >= skip_memory);
            skipPause = helped ? min_skip_pause : Math.Min(2 * skipPause, max_skip_pause);
            lastSkip = presentationTime;
            caughtUp = false;
            behindInRow = 0;
            refreshesToSkip = refreshesBehind;
        }

        /// <summary>
        /// The compositor tore to show <paramref name="frame"/>, as it was late for its vblank.
        /// Without tearing it would have been shown a refresh later, which is a miss as well, but one which costs little:
        /// it does not raise the margin, and the lead only without a reported deadline to trust.
        /// </summary>
        private void onLateTear(ulong frame, long presentationTime)
        {
            Statistics.Shown++;
            lastShownAt = Math.Max(lastShownAt, presentationTime);

            if (!inFlight.TryGetValue(frame, out var paced))
                return;

            paced.PresentedAt = presentationTime;

            if (paced.Target >= 0 && paced.Outcome == FrameOutcome.Unknown)
            {
                paced.Outcome = paced.Vblank <= presentationTime + refreshInterval / 2 ? FrameOutcome.Missed : FrameOutcome.NoInformation;
                paced.NothingShown = true;
                paced.Torn = true;
            }

            tryFinish(frame, paced);
        }

        /// <summary>
        /// The compositor reported at <paramref name="now"/> that a frame had to be committed at the latest <paramref name="deadline"/>
        /// before its presentation time to be shown then.
        /// </summary>
        public void DeadlineReported(long deadline, long now)
        {
            if (deadline < 0)
                return;

            record(deadlines, now, deadline);
            this.deadline = Math.Max(this.deadline, deadline);
        }

        /// <summary>
        /// The compositor never showed <paramref name="frame"/>, as a newer frame replaced it before a vblank.
        /// </summary>
        public void Discarded(ulong frame)
        {
            Statistics.Discarded++;

            if (!inFlight.TryGetValue(frame, out var paced))
                return;

            paced.WasDiscarded = true;
            tryFinish(frame, paced);
        }

        /// <summary>
        /// Learns from a frame once both its outcome and the time it was ready are known.
        /// </summary>
        private void tryFinish(ulong frame, PacedFrame paced)
        {
            if (paced.Ready < 0)
                return;

            if (paced.Target < 0)
            {
                if (paced.PresentedAt < 0 && !paced.WasDiscarded)
                    return;

                inFlight.Remove(frame);
                Statistics.Unpaced++;
                return;
            }

            if (paced.Outcome == FrameOutcome.Unknown)
                return;

            inFlight.Remove(frame);

            switch (paced.Outcome)
            {
                case FrameOutcome.Made:
                    Statistics.Made++;
                    recentHits.Enqueue((paced.Vblank, paced.Vblank - paced.Ready));
                    forgetOldHits(paced.Vblank);
                    break;

                case FrameOutcome.Missed:
                    onMissed(paced);
                    break;

                case FrameOutcome.Early:
                    onEarly(paced);
                    break;
            }
        }

        /// <summary>
        /// A frame was shown at an earlier vblank than planned.
        /// </summary>
        private void onEarly(PacedFrame paced)
        {
            Statistics.Early++;

            if (paced.DrawMargin > 0)
            {
                // It can also have been ready early because of the margin.
                if ((paced.DrawMarginShare - drawMarginShare) * DrawTime < lead_step / 2)
                    drawMarginShare = shareOfDrawTime(DrawMargin - lead_step);

                return;
            }

            // Unless ready much earlier than planned, or already lowered since this frame was planned.
            if (paced.Ready >= paced.Target - late_tolerance && paced.Lead - lead_step / 2 < lead)
                lead = Math.Max(0, lead - lead_step);
        }

        private void onMissed(PacedFrame paced)
        {
            long spare = paced.Vblank - paced.Ready;
            long now = Math.Max(paced.Ready, paced.Vblank);

            Statistics.Missed++;
            Statistics.LastMiss = new PacerMiss(spare, paced.Start >= 0 ? paced.Ready - paced.Start : 0, paced.Start >= 0 ? paced.Start - paced.DrawStart : 0);

            if (spare < 0 || paced.Ready > paced.Target + late_tolerance)
            {
                // Ready after its vblank, or later than planned: the frame's own fault.
                Statistics.LateFrames++;

                if (paced.NothingShown && !paced.Torn)
                    onLate(paced);

                return;
            }

            if (paced.Stretched)
                Statistics.Stretched++;

            // The wait can be why it missed.
            if (paced.UpdateWait > 0)
                return;

            if (deadline > 0 && spare > deadline && (paced.Stretched || paced.CompositorBehind || !isDeadlineTooShort(paced)))
            {
                // Ready before the compositor's deadline: on time.
                Statistics.Slips++;
                return;
            }

            // Shown right away, so starting all frames earlier would cost more. Without a deadline to trust, only misses tell the lead.
            if (paced.Torn && deadline > 0 && !deadlineTooShort)
                return;

            if (paced.CompositorBehind || ((paced.NothingShown || paced.Stretched) && isSlip(paced.Vblank, spare)))
            {
                Statistics.Slips++;
                return;
            }

            if (paced.Lead + lead_step / 2 <= effectiveLead || paced.Settling || spare >= refreshInterval || refreshInterval <= 0)
            {
                // Planned before the lead was raised for an earlier miss (this lead was not tried yet), right after pacing started,
                // or ready a whole refresh before its vblank (no lead would have helped), or no longer pacing.
                return;
            }

            descend(now);

            // Learn on top of the deadline, which the lead already covered.
            lead = effectiveLead;

            if (returnTo >= 0 && now - lastCountedMiss > returnPause)
            {
                // A miss while returning: the compositor still needs more. Pause the return for longer, or end it.
                returnPause *= 2;

                if (returnPause > target_miss_interval)
                {
                    returnTo = -1;
                    burstBase = lead;
                }
            }
            else if (returnTo < 0 && (burstBase < 0 || now - lastCountedMiss > burst_window))
                burstBase = lead;

            lead = Math.Min(lead + lead_step, refreshInterval);
            lastCountedMiss = now;
            Statistics.CountedMisses++;

            if (returnTo < 0 && lead - burstBase >= burst_rise)
            {
                returnTo = burstBase;
                returnPause = burst_window;
            }
        }

        /// <summary>
        /// A frame was ready later than planned, and the one before was shown again instead.
        /// </summary>
        private void onLate(PacedFrame paced)
        {
            // Planned before the margin was raised for an earlier one, or right after pacing started.
            if (paced.Settling || paced.DrawMarginShare < drawMarginShare)
                return;

            long late = paced.Ready - paced.UpdateWait - paced.Target;

            // Only late because it waited for an update frame.
            if (paced.UpdateWait > 0 && late <= late_tolerance)
                return;

            // A hitch, not the usual variation. Without the margin, or a longer margin would let longer hitches raise it further.
            if (late + paced.DrawMargin > DrawTime / 2)
                return;

            drawMarginShare = shareOfDrawTime(Math.Min(DrawMargin + lead_step, maximumDrawMargin));
            pacedWithoutLate = 0;
        }

        /// <summary>
        /// Whether most frames miss although they are ready before the reported deadline, as <paramref name="missed"/> did.
        /// </summary>
        private bool isDeadlineTooShort(PacedFrame missed)
        {
            if (deadlineTooShort || missed.Settling)
                return deadlineTooShort;

            missesBeforeDeadline.Enqueue(missed.Vblank);

            while (missed.Vblank - missesBeforeDeadline.Peek() > slip_memory)
                missesBeforeDeadline.Dequeue();

            forgetOldHits(missed.Vblank);

            if (missed.Vblank - missesBeforeDeadline.Peek() < deadline_distrust_time || missesBeforeDeadline.Count <= recentHits.Count)
                return false;

            missesBeforeDeadline.Clear();
            return deadlineTooShort = true;
        }

        /// <summary>
        /// Whether a frame with clearly less spare time made its vblank within <see cref="slip_memory"/> before <paramref name="vblank"/>.
        /// </summary>
        private bool isSlip(long vblank, long spare)
        {
            forgetOldHits(vblank);

            foreach (var hit in recentHits)
            {
                if (hit.At < vblank && hit.Spare + slip_margin <= spare)
                    return true;
            }

            return false;
        }

        private void forgetOldHits(long now)
        {
            while (recentHits.Count > 0 && now - recentHits.Peek().At > slip_memory)
                recentHits.Dequeue();
        }

        /// <summary>
        /// Brings the lead down by the time passed, so that it finds the least lead which works.
        /// </summary>
        private void descend(long now)
        {
            if (leadUpdated < 0 || lastCountedMiss < 0)
            {
                leadUpdated = now;
                lastCountedMiss = now;
                return;
            }

            long passed = Math.Min(now - leadUpdated, max_descent_gap);
            if (passed <= 0)
                return;

            leadUpdated = now;

            lead = Math.Max(0, lead - lead_step * passed * descentSpeedup(now - lastCountedMiss, target_miss_interval) / target_miss_interval);
            pacedWithoutLate += passed;
            drawMarginShare = Math.Max(0, drawMarginShare - shareOfDrawTime(lead_step * passed * descentSpeedup(pacedWithoutLate, target_late_interval)) / target_late_interval);

            if (returnTo >= 0 && now - lastCountedMiss > returnPause)
            {
                lead -= Math.Max(0, lead - returnTo) * passed / burst_return_time;

                if (lead - returnTo < lead_step / 4)
                    returnTo = -1;
            }

            if (lead <= deadline)
                deadlineTooShort = false;
        }

        private double shareOfDrawTime(long time) => Math.Max(0, time) / (double)Math.Max(1, DrawTime);

        private static int descentSpeedup(long withoutMiss, long targetInterval) =>
            Math.Min(max_descent_speedup, 1 << (int)Math.Min(30, withoutMiss / (descent_speedup_intervals * targetInterval)));

        private void recordDrawTime(long time, long now, bool wasPaced)
        {
            // Frames which are not paced can queue for the GPU, so more than a refresh says nothing about paced ones.
            long longest = refreshInterval > 0 ? (wasPaced ? max_draw_refreshes : 1) * refreshInterval : long.MaxValue;

            (time, previousDrawTime) = (Math.Min(time, previousDrawTime), time);

            recentDrawTimes.Enqueue((now, time));
            while (now - recentDrawTimes.Peek().At > draw_time_window)
                recentDrawTimes.Dequeue();

            if (drawTime < 0)
            {
                drawTime = Math.Min(time, longest);
                drawTimeUpdated = now;
                return;
            }

            if (now > drawTimeUpdated)
            {
                long passed = Math.Min(now - drawTimeUpdated, draw_time_decay);
                drawTime -= drawTime * passed / draw_time_decay;

                long enough = recentDrawTimes.Max(d => d.Time) + draw_time_room;
                if (drawTime > enough)
                    drawTime -= (drawTime - enough) * Math.Min(passed, fast_draw_time_decay) / fast_draw_time_decay;

                drawTimeUpdated = now;
            }

            if (time > drawTime)
                drawTime = Math.Min(time, drawTime + max_draw_time_rise);

            drawTime = Math.Min(drawTime, longest);
        }

        /// <summary>
        /// A frame shown later than its vblank by more than this, but by less than half a refresh, was waited for by a display with
        /// a variable refresh rate (VRR): with a fixed refresh, frames are shown at a vblank or a whole refresh later.
        /// Such a frame counts as a miss, as otherwise a late frame never misses, the lead keeps coming down,
        /// and frames keep delaying the vblanks, which lowers the refresh rate.
        /// It scales with the refresh, as a longer refresh is seen relative to the others.
        /// </summary>
        private static long stretchTolerance(long refresh) => Math.Max(min_stretch_tolerance, refresh * 3 / 100);

        private void updateKeepsUp(long now)
        {
            if (lastLoadUpdate != long.MinValue && now - lastLoadUpdate < load_update_interval)
                return;

            lastLoadUpdate = now;

            trim(cpuTimes, now);
            trim(gpuTimes, now);
            trim(pacedDrawTimes, now);

            usualDrawTime = quantile(pacedDrawTimes, 0.75, now - load_window);

            if (cpuTimes.Count == 0 && gpuTimes.Count == 0)
            {
                // Nothing measured recently (at the start, or after a pause): pace until frames turn out to be too slow.
                CpuCost = GpuCost = 0;
                KeepsUp = true;
                return;
            }

            CpuCost = quantile(cpuTimes, 0.9, now - load_window);
            GpuCost = quantile(gpuTimes, 0.9, now - load_window);

            long recentCost = Math.Max(quantile(cpuTimes, 0.9, now - short_load_window), quantile(gpuTimes, 0.9, now - short_load_window));
            long sustainedCost = Math.Max(recentCost, FrameCost);

            // With room to spare to start again, so that frames near the limit do not switch back and forth.
            if (KeepsUp)
                KeepsUp = recentCost <= refreshInterval;
            else
                KeepsUp = sustainedCost <= refreshInterval * 19 / 20;
        }

        private static void record(Queue<(long At, long Time)> samples, long at, long time)
        {
            samples.Enqueue((at, time));

            // Bounded for draw rates far above the refresh rate.
            while (samples.Count > 4096)
                samples.Dequeue();
        }

        private static void trim(Queue<(long At, long Time)> samples, long now)
        {
            while (samples.Count > 0 && now - samples.Peek().At > load_window)
                samples.Dequeue();
        }

        private static long quantile(Queue<(long At, long Time)> samples, double q, long since)
        {
            long[] sorted = samples.Where(s => s.At >= since).Select(s => s.Time).ToArray();

            if (sorted.Length == 0)
                return 0;

            Array.Sort(sorted);
            return sorted[(int)Math.Min(sorted.Length - 1, q * sorted.Length)];
        }

        private static long divideRoundingUp(long value, long divisor)
        {
            long quotient = value / divisor;
            return value % divisor != 0 && (value > 0) == (divisor > 0) ? quotient + 1 : quotient;
        }

        private enum FrameOutcome
        {
            Unknown,
            Made,
            Missed,

            /// <summary>
            /// Shown at an earlier vblank than planned.
            /// </summary>
            Early,

            NoInformation,
        }

        private sealed class PacedFrame
        {
            /// <summary>
            /// When the frame was planned to be ready, or -1 when it was not paced.
            /// </summary>
            public long Target = -1;

            /// <summary>
            /// The vblank the frame was drawn for.
            /// </summary>
            public long Vblank;

            /// <summary>
            /// The lead the frame was planned with.
            /// </summary>
            public long Lead;

            /// <summary>
            /// The <see cref="FramePacer.DrawMargin"/> it was planned with.
            /// </summary>
            public long DrawMargin;

            /// <summary>
            /// <see cref="DrawMargin"/> as a share of the draw time.
            /// </summary>
            public double DrawMarginShare;

            /// <summary>
            /// Whether the frame was planned right after pacing (re)started.
            /// </summary>
            public bool Settling;

            /// <summary>
            /// When the frame was planned to start, or -1 when it was not paced.
            /// </summary>
            public long PlannedStart = -1;

            public long Start = -1;

            /// <summary>
            /// How long it waited for an update frame before <see cref="Start"/>.
            /// </summary>
            public long UpdateWait;

            /// <summary>
            /// Where its draw time counts from: the planned start, or the actual one when that was earlier or the frame was not paced.
            /// Later by <see cref="UpdateWait"/>, which is not part of the draw time.
            /// </summary>
            public long DrawStart => PlannedStart >= 0 ? Math.Min(PlannedStart + UpdateWait, Start) : Start;

            public long Swapped;
            public long Ready = -1;
            public long PresentedAt = -1;
            public bool WasDiscarded;

            /// <summary>
            /// Whether nothing of this game was shown at the vblank the frame was drawn for.
            /// </summary>
            public bool NothingShown;

            /// <summary>
            /// Whether the compositor tore to show it late, instead of a refresh later.
            /// </summary>
            public bool Torn;

            /// <summary>
            /// Whether the vblank the frame was drawn for showed an older frame which was itself shown later than planned.
            /// </summary>
            public bool CompositorBehind;

            /// <summary>
            /// Whether the frame was shown at the vblank it was drawn for, but that vblank waited for it (VRR).
            /// </summary>
            public bool Stretched;

            public FrameOutcome Outcome;
        }
    }

    /// <summary>
    /// A frame which missed its vblank: how long before the vblank it was ready (negative when after), its draw time
    /// from its actual start, and how late it started.
    /// </summary>
    /// <param name="Start">When the draw thread should start.</param>
    /// <param name="Target">When the frame should be ready.</param>
    /// <param name="Vblank">When the frame should be shown.</param>
    internal readonly record struct FramePlan(long Start, long Target, long Vblank);

    internal readonly record struct PacerMiss(long Spare, long DrawTime, long StartedLate);

    internal struct PacerStatistics
    {
        /// <summary>
        /// Frames shown.
        /// </summary>
        public int Shown;

        /// <summary>
        /// Paced frames shown at their vblank.
        /// </summary>
        public int Made;

        /// <summary>
        /// Paced frames which missed their vblank, so that the frame before was shown again.
        /// </summary>
        public int Missed;

        /// <summary>
        /// Frames shown at an earlier vblank than planned (the lead was too long).
        /// </summary>
        public int Early;

        /// <summary>
        /// Of <see cref="Missed"/>, those which raised the lead.
        /// </summary>
        public int CountedMisses;

        /// <summary>
        /// Refreshes left out to catch up with a compositor which was a refresh behind.
        /// </summary>
        public int SkippedRefreshes;

        /// <summary>
        /// Of <see cref="Missed"/>, those which were ready later than planned or after their vblank.
        /// </summary>
        public int LateFrames;

        /// <summary>
        /// Of <see cref="Missed"/>, slips of the compositor: nothing new was shown although an earlier frame with less spare time made it.
        /// </summary>
        public int Slips;

        /// <summary>
        /// Of <see cref="Missed"/>, those shown at their vblank, which a display with VRR delayed for them.
        /// </summary>
        public int Stretched;

        /// <summary>
        /// Vblanks which showed no new frame.
        /// </summary>
        public int Repeats;

        public int Discarded;
        public int Unpaced;
        public PacerMiss? LastMiss;

        /// <summary>
        /// The age of each shown frame (from its start until it was shown), which should stay the same from frame to frame.
        /// </summary>
        public long AgeMin, AgeMax, AgeSum;

        public int AgeCount;

        /// <summary>
        /// How long before each paced frame started drawing its update frame started, which is about how old its input is.
        /// </summary>
        public long UpdateAgeMin, UpdateAgeMax, UpdateAgeSum;

        public int UpdateAgeCount;

        /// <summary>
        /// The largest change of the age between two shown frames.
        /// </summary>
        public long LargestAgeChange;

        public void RecordUpdateAge(long age)
        {
            if (UpdateAgeCount == 0 || age < UpdateAgeMin) UpdateAgeMin = age;
            if (UpdateAgeCount == 0 || age > UpdateAgeMax) UpdateAgeMax = age;

            UpdateAgeSum += age;
            UpdateAgeCount++;
        }

        public void RecordShownAge(long age, ref long lastAge)
        {
            if (AgeCount == 0 || age < AgeMin) AgeMin = age;
            if (AgeCount == 0 || age > AgeMax) AgeMax = age;
            if (lastAge >= 0) LargestAgeChange = Math.Max(LargestAgeChange, Math.Abs(age - lastAge));

            AgeSum += age;
            AgeCount++;
            lastAge = age;
        }
    }
}
