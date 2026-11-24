// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace osu.Framework.Platform.Linux.Native
{
    /// <summary>
    /// Sleeps by waiting on an eventfd with a nanosecond timeout, so that <see cref="Wake"/> can end the sleep early.
    /// </summary>
    internal sealed unsafe class WakeableNativeSleep : IWakeableSleep
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PollFd
        {
            public int Fd;
            public short Events;
            public short REvents;
        }

        private const int efd_nonblock = 0x800;
        private const int efd_cloexec = 0x80000;
        private const short pollin = 1;
        private const int eintr = 4;

        [DllImport("libc", SetLastError = true)]
        private static extern int eventfd(uint initval, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int ppoll(PollFd* fds, nuint nfds, UnixNativeSleep.TimeSpec* timeout, void* sigmask);

        [DllImport("libc", SetLastError = true)]
        private static extern nint read(int fd, void* buf, nuint count);

        [DllImport("libc", SetLastError = true)]
        private static extern nint write(int fd, void* buf, nuint count);

        [DllImport("libc")]
        private static extern int close(int fd);

        private readonly int fd;

        // Wake can come from another thread while this is disposed, and the closed fd number may be reused.
        private readonly object fdLock = new object();
        private bool disposed;

        private WakeableNativeSleep(int fd)
        {
            this.fd = fd;
        }

        /// <summary>
        /// Creates a <see cref="WakeableNativeSleep"/>, or returns <c>null</c> if eventfd is not available.
        /// </summary>
        public static WakeableNativeSleep? Create()
        {
            try
            {
                int fd = eventfd(0, efd_nonblock | efd_cloexec);
                return fd >= 0 ? new WakeableNativeSleep(fd) : null;
            }
            catch
            {
                return null;
            }
        }

        public bool LastSleepWoken { get; private set; }

        public bool Sleep(TimeSpan duration)
        {
            LastSleepWoken = false;

            const long ns_per_second = 1000 * 1000 * 1000;

            long end = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);
            var pollFd = new PollFd { Fd = fd, Events = pollin };

            while (true)
            {
                long remaining = (long)((end - Stopwatch.GetTimestamp()) * (ns_per_second / (double)Stopwatch.Frequency));

                if (remaining <= 0)
                    return true;

                var timeout = new UnixNativeSleep.TimeSpec
                {
                    Seconds = (nint)(remaining / ns_per_second),
                    NanoSeconds = (nint)(remaining % ns_per_second),
                };

                int ret = ppoll(&pollFd, 1, &timeout, null);

                if (ret > 0)
                {
                    // Reset the counter, so that the next sleep waits again.
                    ulong value;
                    read(fd, &value, sizeof(ulong));
                    LastSleepWoken = true;
                    return true;
                }

                if (ret == 0)
                    return true;

                if (Marshal.GetLastPInvokeError() != eintr)
                    return false;
            }
        }

        public void Wake()
        {
            lock (fdLock)
            {
                if (disposed)
                    return;

                ulong value = 1;
                write(fd, &value, sizeof(ulong));
            }
        }

        public void Dispose()
        {
            lock (fdLock)
            {
                if (disposed)
                    return;

                disposed = true;
                close(fd);
            }
        }
    }
}
