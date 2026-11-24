// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Runtime.InteropServices;

namespace osu.Framework.Platform.Linux.Native
{
    /// <summary>
    /// Sets the scheduler time slice of the calling thread.
    /// </summary>
    /// <remarks>
    /// Since Linux 6.12, a normal thread can request a shorter slice than the default (about 3 ms).
    /// When such a thread wakes up while another thread runs on its CPU, the scheduler runs it sooner.
    /// This needs no privileges, and unlike real-time scheduling it cannot starve the rest of the system.
    /// Older kernels ignore the slice of normal threads.
    /// </remarks>
    internal static unsafe class SchedulerSlice
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SchedAttr
        {
            public uint Size;
            public uint Policy;
            public ulong Flags;
            public int Nice;
            public uint Priority;
            public ulong Runtime;
            public ulong Deadline;
            public ulong Period;
        }

        private const uint sched_other = 0;

        // Threads which the calling thread creates later get the default slice again, instead of inheriting this one.
        private const ulong sched_flag_reset_on_fork = 1;

        [DllImport("libc", SetLastError = true)]
        private static extern nint syscall(nint number, nint arg1, nint arg2, nint arg3, nint arg4);

        private static (nint SetAttr, nint GetAttr) syscallNumbers => RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => (314, 315),
            Architecture.Arm64 => (274, 275),
            _ => (0, 0),
        };

        /// <summary>
        /// Returns the slice of the calling thread, or <c>null</c> if it is not available.
        /// </summary>
        public static TimeSpan? GetForCurrentThread()
        {
            if (syscallNumbers.GetAttr == 0)
                return null;

            try
            {
                SchedAttr attr;

                if (syscall(syscallNumbers.GetAttr, 0, (nint)(&attr), sizeof(SchedAttr), 0) != 0)
                    return null;

                return TimeSpan.FromTicks((long)attr.Runtime / 100);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Requests a slice of <paramref name="slice"/> for the calling thread, keeping its policy and nice value.
        /// </summary>
        /// <param name="slice">The slice.</param>
        /// <param name="inheritable">Whether threads which the calling thread creates later get the same slice.</param>
        /// <returns>Whether the kernel accepted it.</returns>
        public static bool TrySetForCurrentThread(TimeSpan slice, bool inheritable = false)
        {
            (nint setattr, nint getattr) = syscallNumbers;

            if (setattr == 0)
                return false;

            try
            {
                SchedAttr attr;

                if (syscall(getattr, 0, (nint)(&attr), sizeof(SchedAttr), 0) != 0)
                    return false;

                // Only normal threads have a slice. Leave real-time threads, for example from tools such as gamemode, as they are.
                if (attr.Policy != sched_other)
                    return false;

                attr.Size = (uint)sizeof(SchedAttr);

                // Reset-on-fork also resets a negative nice value (for example from gamemode) to 0 in the threads created later.
                // Those threads keep the nice value instead, and inherit the slice.
                attr.Flags = inheritable || attr.Nice < 0 ? 0 : sched_flag_reset_on_fork;
                attr.Runtime = (ulong)slice.TotalNanoseconds;

                return syscall(setattr, 0, (nint)(&attr), 0, 0) == 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
