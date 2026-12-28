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
    /// The pacer splits each refresh into <see cref="FramesPerRefresh"/> evenly spaced slots and draws one frame per slot.
    /// The frame of the last slot (the primary) is planned to be ready <see cref="Lead"/> before the vblank, so the compositor shows it,
    /// and every shown frame has the same age. The frames of the earlier slots are backups: when a primary is late,
    /// the compositor shows the backup before it, which is only one slot older, instead of showing the previous refresh's frame again.
    /// There are as many slots as the frame limiter allows and the CPU and the GPU keep up with: slots are removed as soon as
    /// the last quarter second shows they do not fit into 90% of a refresh, and added one at a time while the last second shows
    /// they fit into 80%. One frame per refresh stays paced as long as frames fit into a refresh at all, as that is still
    /// steadier than unpaced frames; only when they do not are frames not paced.
    ///
    /// A frame is planned to take <see cref="DrawTime"/>, from when it was planned to start until the GPU finished it, so that it also covers
    /// how late the draw thread wakes up: a peak follower of the recent frames,
    /// which rises with slower frames (by at most <see cref="max_draw_time_rise"/> per frame, so that a single hitch does not move all
    /// following frames) and comes down slowly, so that the age of the shown frames does not jump.
    /// It only follows a slower frame after that frame was late, so frames start <see cref="DrawMargin"/> earlier than it asks for.
    /// The margin is learned like the lead, aiming at one late primary per <see cref="target_late_interval"/>: each slightly late primary
    /// whose vblank showed nothing new, or a backup, raises it by <see cref="lead_step"/>, and in between it comes down slowly.
    /// So it is only as long as the frame times vary. Backups do not replace it: each one shown is a visible step in age,
    /// up to half a refresh with two frames per refresh.
    /// It is a share of the draw time, as slower frames also vary more: it shrinks at once when the frames get lighter.
    /// Hitches do not change it, as no reasonable margin covers them.
    ///
    /// The lead covers how long before the vblank the compositor takes the frame. It is learned from the presentation feedback,
    /// aiming at one missed primary per <see cref="target_miss_interval"/>: each primary which was ready on time but missed its vblank
    /// raises the lead by <see cref="lead_step"/>, and in between it comes down slowly, so it stays just above what the compositor needs.
    /// A miss costs one slot of age for one refresh. Primaries which missed because they were ready later than planned
    /// (slower than the draw time) or after their vblank (hitches) do not change the lead, as no reasonable lead would have helped,
    /// nor do misses right after pacing (re)started, while frames from before can still be queued.
    /// Nor do slips of the compositor: a vblank which showed nothing new, although the newest frame ready for it (the backup before
    /// the missed primary, if any, which was ready a slot earlier) had more spare time than a primary which made its vblank within
    /// the last second. The compositor or the driver missed that vblank, not the frame, and no lead helps against that.
    /// The same for a primary whose vblank showed an older frame which was itself shown later than planned: the compositor was still
    /// a refresh behind.
    /// A burst of misses which raised the lead by <see cref="burst_rise"/> or more, each less than <see cref="burst_window"/> after the one before,
    /// shows that the compositor's deadline jumped, as when it composites for a moment at a scene change, or right after the game came back.
    /// Such jumps usually last only seconds, but the lead would take a minute or more to come down at its normal pace,
    /// so <see cref="burst_window"/> after the burst's last miss the lead returns to where it was before the burst,
    /// with a time constant of <see cref="burst_return_time"/>. A miss on the way back (the compositor still needs more, as its deadline
    /// may come back down gradually) raises the lead as usual and pauses the return, twice as long after each such miss.
    /// The return ends when the pause would be longer than <see cref="target_miss_interval"/>, so a lasting jump costs only a few more misses.
    /// A single miss never starts a return, so that the lead does not keep going back to a lead which just missed.
    /// A frame (primary or backup) shown at an earlier vblank than planned, although it was ready about when planned,
    /// shows that the lead is too long, so it comes down by <see cref="lead_step"/>. A frame ready much earlier than planned
    /// (faster than the draw time, as right after a hitch) says nothing about the lead.
    ///
    /// When the compositor reports its deadline for each frame (see <see cref="DeadlineReported"/>), the lead is never shorter than
    /// the longest deadline of the last <see cref="load_window"/>: the misses which teach the lead then only cover what the deadline does not,
    /// and the lead does not need misses to follow the deadline when it changes.
    /// A primary which was ready before the deadline and still missed was on time: the compositor or the display missed it,
    /// so it counts as a slip. With VRR, raising the lead for such misses would even cause more of them: a frame which is ready
    /// before the previous one was shown can only be composited after that, which stretches the refresh.
    /// But when more of these primaries missed than made it during the last second, the reported deadline is too short.
    /// The lead then learns from such misses too, until it came back down to the deadline without them.
    ///
    /// A primary can wait shortly for a running update frame, until <see cref="UpdateWaitEnd"/>, as with that one missed, its input would be shown
    /// a whole refresh later. The wait only uses time which the frame has left when it draws as fast as 3 of 4 recent ones.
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
        /// The time constant of the draw time coming down (by 1/2000 of itself per millisecond), slow enough not to move the age visibly.
        /// </summary>
        private const long draw_time_decay = 2_000_000_000;

        /// <summary>
        /// The longest wait for a running update frame. Covers the rest of a usual one, but not of a hitch.
        /// </summary>
        private const long max_update_wait = 300_000;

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
        /// How long the spare time of primaries which made their vblank is remembered, to recognise slips of the compositor.
        /// </summary>
        private const long slip_memory = 1_000_000_000;

        /// <summary>
        /// How much more spare time than a recent primary which made it a missed primary needs to count as a slip.
        /// </summary>
        private const long slip_margin = 100_000;

        /// <summary>
        /// How long primaries must keep missing before the reported deadline counts as too short, so that a short hitch does not.
        /// </summary>
        private const long deadline_distrust_time = 100_000_000;

        private const int max_frames_per_refresh = 8;
        private const int max_frames_in_flight = 64;
        private const long load_window = 1_000_000_000;

        /// <summary>
        /// The recent frames by which slots are removed, so that a sudden heavier scene does not queue frames for long.
        /// </summary>
        private const long short_load_window = 250_000_000;
        private const long load_update_interval = 100_000_000;

        private readonly bool readyTimesReported;

        /// <summary>
        /// How long recent frames occupied the CPU (until their swap returned) and the GPU (not counting time waiting for the frame before).
        /// One frame per slot keeps up when both fit into a slot.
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
        /// When recent primaries made their vblank, and how long before it they were ready.
        /// </summary>
        private readonly Queue<(long At, long Spare)> recentHits = new Queue<(long, long)>();

        /// <summary>
        /// How many recent primaries which made their vblank are remembered.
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
        /// When recent primaries missed their vblank although they were ready before the reported deadline.
        /// </summary>
        private readonly Queue<long> missesBeforeDeadline = new Queue<long>();

        /// <summary>
        /// Whether the compositor needs frames earlier than the deadline it reports, so that the lead must learn it from all misses.
        /// </summary>
        private bool deadlineTooShort;

        private long lastVblank = -1;
        private long refreshInterval;
        private double maximumRate = double.MaxValue;
        private int maximumFramesPerRefresh = max_frames_per_refresh;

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

        /// <summary>
        /// The margin as a share of <see cref="DrawTime"/>.
        /// </summary>
        private double drawMarginShare;

        /// <summary>
        /// How long frames were paced since the last late primary which raised the margin.
        /// </summary>
        private long pacedWithoutLate;

        private long lastReady = long.MinValue;
        private long lastLoadUpdate = long.MinValue;

        private long lastShownAt = long.MinValue;
        private long lastShownAge = -1;

        /// <summary>
        /// When frames started to be paced with the current number of slots, or -1 when they are not paced.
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

        public long RefreshInterval => refreshInterval;

        /// <summary>
        /// How many frames are paced per refresh, or 0 when frames are not paced because not even one per refresh keeps up.
        /// </summary>
        public int FramesPerRefresh { get; private set; } = 1;

        /// <summary>
        /// How long before its vblank the primary frame should be ready.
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
        /// The highest draw rate the frame limiter allows, in frames per second. 0 or less means no limit.
        /// </summary>
        public double MaximumRate
        {
            set => maximumRate = value > 0 ? value : double.MaxValue;
        }

        /// <summary>
        /// At most this many frames per refresh, below what the frame limiter allows. 0 or less means no cap.
        /// </summary>
        /// <remarks>
        /// With VRR, a late primary without a backup delays its vblank by how late it is, which can cost less than a backup a slot older.
        /// </remarks>
        public int MaximumFramesPerRefresh
        {
            set => maximumFramesPerRefresh = value > 0 ? Math.Min(value, max_frames_per_refresh) : max_frames_per_refresh;
        }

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

            int slotsBefore = FramesPerRefresh;
            updateFramesPerRefresh(now);

            int slots = FramesPerRefresh;

            if (slots == 0)
            {
                pacedSince = -1;
                return now;
            }

            // Also after a pause, such as while the window was not focused.
            if (pacedSince < 0 || slots != slotsBefore || now - lastPlanned > settle_time)
                pacedSince = now;

            lastPlanned = now;

            long slot = refreshInterval / slots;
            long draw = DrawTime;
            long currentLead = Lead;

            // The earliest a frame can be ready, and never two frames for one slot.
            long earliest = Math.Max(now + draw, lastTarget == long.MinValue ? long.MinValue : lastTarget + slot / 2 + 1);

            // The first vblank whose primary can still be ready in time, and the earliest of its slots which can.
            long vblanks = divideRoundingUp(earliest - (lastVblank - currentLead), refreshInterval);
            long vblank = lastVblank + vblanks * refreshInterval;
            long primary = vblank - currentLead;
            long earlierSlots = Math.Min(slots - 1, (primary - earliest) / slot);
            long target = primary - earlierSlots * slot;

            // The margin only moves the start, so that it never makes a frame skip a vblank.
            long start = Math.Max(now, target - draw - DrawMargin);

            planned = new PacedFrame
            {
                Target = target,
                PlannedStart = start,
                Vblank = vblank,
                Primary = earlierSlots == 0,
                Lead = currentLead,
                DrawMargin = DrawMargin,
                DrawMarginShare = drawMarginShare,
                Settling = now - pacedSince < settle_time,
                BackupSpacing = slots > 1 ? slot : 0,
            };

            return start;
        }

        /// <summary>
        /// Whether <see cref="NextFrameStart"/> planned the current frame. When it did not, the frame limiter must limit the frame rate.
        /// </summary>
        public bool NextIsPaced => planned != null;

        /// <summary>
        /// Whether the frame planned by <see cref="NextFrameStart"/> is the last one for its vblank, so that it is the one to be shown.
        /// </summary>
        public bool NextIsPrimary => planned?.Primary == true;

        /// <summary>
        /// The plan for the next frame, all 0 when it is not paced.
        /// </summary>
        public FramePlan NextPlan => planned == null ? default : new FramePlan(planned.PlannedStart, planned.Target, planned.Vblank);

        /// <summary>
        /// Until when the frame planned by <see cref="NextFrameStart"/> can wait for a running update frame, when it is about to start
        /// at <paramref name="now"/>. This is <paramref name="now"/> when it must not wait.
        /// </summary>
        public long UpdateWaitEnd(long now) =>
            planned?.Primary == true && usualDrawTime > 0 ? Math.Clamp(planned.Target - usualDrawTime, now, now + max_update_wait) : now;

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
                lastTarget = planned.Target;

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

            if (shown != null)
            {
                shown.PresentedAt = presentationTime;

                if (shown.Target >= 0 && shown.Vblank > presentationTime + refresh / 2)
                {
                    shown.ShownEarly = true;

                    if (shown.Primary)
                        shown.Outcome = PrimaryOutcome.Early;
                }

                if (shown.Start >= 0)
                    Statistics.RecordShownAge(presentationTime - shown.Start, ref lastShownAge);

                if (shown.Target >= 0)
                    descend(presentationTime);
            }

            // Which primaries made their vblank: presentations arrive in vblank order, so a primary of an earlier vblank
            // which was not shown there missed it, and at this vblank the primary made it only if it is the frame shown.
            long tolerance = refresh / 2;
            List<ulong>? resolved = null;

            foreach (var (number, paced) in inFlight)
            {
                if (!paced.Primary || paced.Outcome != PrimaryOutcome.Unknown)
                    continue;

                if (paced.Vblank < presentationTime - tolerance)
                {
                    // Nothing of this game was shown at its vblank (no backup either).
                    paced.Outcome = PrimaryOutcome.Missed;
                    paced.NothingShown = true;
                }
                else if (paced.Vblank <= presentationTime + tolerance)
                {
                    // A newer frame shown at a primary's vblank was planned for a later one, or not paced: that says nothing.
                    paced.Outcome = number == frame ? PrimaryOutcome.Made : number > frame ? PrimaryOutcome.Missed : PrimaryOutcome.NoInformation;

                    if (number == frame && presentationTime > paced.Vblank + stretchTolerance(refresh))
                    {
                        paced.Outcome = PrimaryOutcome.Missed;
                        paced.Stretched = true;
                    }

                    if (number > frame && shown != null && shown.Target >= 0 && shown.Vblank < presentationTime - tolerance)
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

            if (paced.Primary)
            {
                if (paced.Outcome == PrimaryOutcome.Unknown)
                    return;

                inFlight.Remove(frame);

                if (paced.ShownEarly)
                    onEarly(paced);

                switch (paced.Outcome)
                {
                    case PrimaryOutcome.Made:
                        Statistics.PrimaryMade++;
                        recentHits.Enqueue((paced.Vblank, paced.Vblank - paced.Ready));
                        forgetOldHits(paced.Vblank);
                        break;

                    case PrimaryOutcome.Missed:
                        onPrimaryMissed(paced);
                        break;

                    case PrimaryOutcome.Early:
                        // Already handled when it was shown.
                        break;
                }

                return;
            }

            if (paced.PresentedAt < 0 && !paced.WasDiscarded)
                return;

            inFlight.Remove(frame);

            if (paced.ShownEarly)
                onEarly(paced);

            if (paced.Target < 0)
                Statistics.Unpaced++;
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

        private void onPrimaryMissed(PacedFrame paced)
        {
            long spare = paced.Vblank - paced.Ready;
            long now = Math.Max(paced.Ready, paced.Vblank);

            Statistics.PrimaryMissed++;
            Statistics.LastMiss = new PacerMiss(spare, paced.Start >= 0 ? paced.Ready - paced.Start : 0, paced.Start >= 0 ? paced.Start - paced.DrawStart : 0);

            if (spare < 0 || paced.Ready > paced.Target + late_tolerance)
            {
                // Ready after its vblank, or later than planned: the frame's own fault.
                Statistics.LateFrames++;

                if (paced.NothingShown || paced.BackupSpacing > 0)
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

            if (paced.CompositorBehind || ((paced.NothingShown || paced.Stretched) && isSlip(paced.Vblank, spare + paced.BackupSpacing)))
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
        /// A primary was ready later than planned, and a backup or the refresh before was shown instead.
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
        /// Whether most primaries miss although they are ready before the reported deadline, as <paramref name="missed"/> did.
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
        /// Whether a primary with clearly less spare time made its vblank within <see cref="slip_memory"/> before <paramref name="vblank"/>.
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
                drawTimeUpdated = now;
            }

            if (time > drawTime)
                drawTime = Math.Min(time, drawTime + max_draw_time_rise);

            drawTime = Math.Min(drawTime, longest);
        }

        /// <summary>
        /// A primary shown later than its vblank by more than this, but by less than half a refresh, was waited for by a display with
        /// a variable refresh rate (VRR): with a fixed refresh, frames are shown at a vblank or a whole refresh later.
        /// Such a frame counts as a miss, as otherwise a late frame never misses, the lead keeps coming down,
        /// and frames keep delaying the vblanks, which lowers the refresh rate.
        /// It scales with the refresh, as a longer refresh is seen relative to the others.
        /// </summary>
        private static long stretchTolerance(long refresh) => Math.Max(min_stretch_tolerance, refresh * 3 / 100);

        private void updateFramesPerRefresh(long now)
        {
            if (lastLoadUpdate != long.MinValue && now - lastLoadUpdate < load_update_interval)
                return;

            lastLoadUpdate = now;

            int limit = maximumRate >= double.MaxValue
                ? maximumFramesPerRefresh
                : (int)Math.Clamp(Math.Floor(maximumRate * refreshInterval / 1e9 + 1e-6), 1, maximumFramesPerRefresh);

            trim(cpuTimes, now);
            trim(gpuTimes, now);
            trim(pacedDrawTimes, now);

            usualDrawTime = quantile(pacedDrawTimes, 0.75, now - load_window);

            if (cpuTimes.Count == 0 && gpuTimes.Count == 0)
            {
                // Nothing measured recently (at the start, or after a pause): start from one frame per refresh, and add more as they fit.
                CpuCost = GpuCost = 0;
                FramesPerRefresh = 1;
                return;
            }

            CpuCost = quantile(cpuTimes, 0.9, now - load_window);
            GpuCost = quantile(gpuTimes, 0.9, now - load_window);

            long recentCost = Math.Max(quantile(cpuTimes, 0.9, now - short_load_window), quantile(gpuTimes, 0.9, now - short_load_window));
            long sustainedCost = Math.Max(recentCost, FrameCost);

            // With room to spare, and more room to add a slot again, so that frames near the limit do not switch back and forth.
            int fits = slotsFitting(recentCost, 9, 10);
            if (fits == 0 && recentCost <= refreshInterval)
                fits = 1;

            int fitsEasily = slotsFitting(sustainedCost, 8, 10);
            if (fitsEasily == 0 && sustainedCost <= refreshInterval * 19 / 20)
                fitsEasily = 1;

            if (fits < FramesPerRefresh || limit < FramesPerRefresh)
                FramesPerRefresh = Math.Min(fits, limit);
            else if (FramesPerRefresh < Math.Min(fitsEasily, limit))
                FramesPerRefresh++;
        }

        private int slotsFitting(long cost, long numerator, long denominator) =>
            cost <= 0 ? max_frames_per_refresh : (int)Math.Min(max_frames_per_refresh, refreshInterval * numerator / denominator / cost);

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

        private enum PrimaryOutcome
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
            /// Whether the frame is the last one for its vblank.
            /// </summary>
            public bool Primary;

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
            public bool ShownEarly;

            /// <summary>
            /// Whether nothing of this game was shown at the vblank the frame was drawn for.
            /// </summary>
            public bool NothingShown;

            /// <summary>
            /// Whether the vblank the frame was drawn for showed an older frame which was itself shown later than planned.
            /// </summary>
            public bool CompositorBehind;

            /// <summary>
            /// Whether the frame was shown at the vblank it was drawn for, but that vblank waited for it (VRR).
            /// </summary>
            public bool Stretched;

            /// <summary>
            /// How much earlier the backup before this frame was planned to be ready, or 0 without backups.
            /// </summary>
            public long BackupSpacing;
            public PrimaryOutcome Outcome;
        }
    }

    /// <summary>
    /// A primary frame which missed its vblank: how long before the vblank it was ready (negative when after), its draw time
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
        /// Primary frames shown at their vblank.
        /// </summary>
        public int PrimaryMade;

        /// <summary>
        /// Primary frames which missed their vblank, so that a backup (one slot older) or, without backups, the frame before was shown.
        /// </summary>
        public int PrimaryMissed;

        /// <summary>
        /// Frames shown at an earlier vblank than planned (the lead was too long).
        /// </summary>
        public int Early;

        /// <summary>
        /// Of <see cref="PrimaryMissed"/>, those which raised the lead.
        /// </summary>
        public int CountedMisses;

        /// <summary>
        /// Of <see cref="PrimaryMissed"/>, those which were ready later than planned or after their vblank.
        /// </summary>
        public int LateFrames;

        /// <summary>
        /// Of <see cref="PrimaryMissed"/>, slips of the compositor: nothing new was shown although an earlier primary with less spare time made it.
        /// </summary>
        public int Slips;

        /// <summary>
        /// Of <see cref="PrimaryMissed"/>, those shown at their vblank, which a display with VRR delayed for them.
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
        /// How long before each primary frame started drawing its update frame started, which is about how old its input is.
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
