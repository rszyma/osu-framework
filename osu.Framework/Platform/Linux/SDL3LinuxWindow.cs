// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Threading;
using osu.Framework.Platform.Linux.Native;
using osu.Framework.Platform.SDL3;
using static SDL.SDL3;

namespace osu.Framework.Platform.Linux
{
    internal class SDL3LinuxWindow : SDL3DesktopWindow
    {
        public SDL3LinuxWindow(GraphicsSurfaceType surfaceType, string appName, bool bypassCompositor)
            : base(surfaceType, appName)
        {
            SDL_SetHint(SDL_HINT_VIDEO_X11_NET_WM_BYPASS_COMPOSITOR, bypassCompositor ? "1"u8 : "0"u8).LogErrorIfFailed();
        }

        internal override INativeSleep? CreateEventWaitSleep() => UnixNativeSleep.Available ? new EventWaitSleep() : null;

        /// <summary>
        /// Waits for window events instead of sleeping.
        /// </summary>
        /// <remarks>
        /// SDL pumps events as soon as the display connection has data, and the event filter hands input events
        /// to the input handlers at that moment. During a plain sleep, input waits until the next poll.
        /// </remarks>
        private sealed class EventWaitSleep : INativeSleep
        {
            private readonly UnixNativeSleep sleep = new UnixNativeSleep();

            public unsafe bool Sleep(TimeSpan duration)
            {
                long start = Stopwatch.GetTimestamp();

                // SDL only takes whole milliseconds here. On X11 and Wayland it waits with ppoll,
                // so the wait itself is as precise as nanosleep.
                // The frame clock makes up for a wait which is rounded up in the next frames.
                int milliseconds = (int)Math.Round(duration.TotalMilliseconds);

                // Without an event, the queue keeps its events for the next poll.
                // The wait returns early only for an event which the event filter does not handle.
                // Such an event stays queued and makes further waits return at once, so sleep for the rest.
                if (milliseconds > 0)
                    SDL_WaitEventTimeout(null, milliseconds);

                TimeSpan remaining = duration - Stopwatch.GetElapsedTime(start);

                if (remaining > TimeSpan.Zero && !sleep.Sleep(remaining))
                    Thread.Sleep(remaining);

                return true;
            }

            public void Dispose() => sleep.Dispose();
        }
    }
}
