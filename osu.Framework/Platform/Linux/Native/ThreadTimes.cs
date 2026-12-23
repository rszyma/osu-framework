// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Buffers.Text;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace osu.Framework.Platform.Linux.Native
{
    /// <summary>
    /// What a thread did with its time, in nanoseconds: since it started, or between two readings.
    /// The rest of the time it slept, for example to wait for a lock or for a driver.
    /// </summary>
    /// <param name="Cpu">How long it ran on a CPU. Interrupts can be part of it.</param>
    /// <param name="Waited">How long it was ready to run, but waited for a CPU.</param>
    /// <param name="Collected">How long garbage collections paused all threads.</param>
    internal readonly unsafe record struct ThreadTimes(long Cpu, long Waited, long Collected)
    {
        private const int clock_thread_cputime_id = 3;

        /// <summary>
        /// The run time and the wait time of the thread which opened it. The run time there can be a scheduler tick old.
        /// </summary>
        [ThreadStatic]
        private static SafeFileHandle? schedstat;

        [ThreadStatic]
        private static bool unavailable;

        [DllImport("libc")]
        private static extern int clock_gettime(int clock, UnixNativeSleep.TimeSpec* time);

        /// <summary>
        /// Reads the times of the calling thread, or returns <c>null</c> when the kernel does not tell them.
        /// Does not allocate after the first call on each thread.
        /// </summary>
        public static ThreadTimes? Read()
        {
            if (unavailable)
                return null;

            try
            {
                schedstat ??= File.OpenHandle("/proc/thread-self/schedstat", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

                Span<byte> text = stackalloc byte[96];
                text = text[..RandomAccess.Read(schedstat, text, 0)];
                text = text[(text.IndexOf((byte)' ') + 1)..];

                UnixNativeSleep.TimeSpec cpu;

                if (Utf8Parser.TryParse(text, out long waited, out _) && clock_gettime(clock_thread_cputime_id, &cpu) == 0)
                    return new ThreadTimes(cpu.Seconds * 1_000_000_000L + cpu.NanoSeconds, waited, GC.GetTotalPauseDuration().Ticks * TimeSpan.NanosecondsPerTick);
            }
            catch (Exception)
            {
            }

            unavailable = true;
            return null;
        }

        public static ThreadTimes operator -(ThreadTimes end, ThreadTimes start) =>
            new ThreadTimes(end.Cpu - start.Cpu, end.Waited - start.Waited, end.Collected - start.Collected);
    }
}
