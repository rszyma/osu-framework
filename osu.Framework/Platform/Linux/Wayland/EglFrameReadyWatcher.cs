// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Threading;
using osu.Framework.Logging;
using static SDL.SDL3;

namespace osu.Framework.Platform.Linux.Wayland
{
    /// <summary>
    /// Finds out when the GPU finished each frame, without making the draw thread wait.
    /// </summary>
    /// <remarks>
    /// A fence is placed in the GL command stream after each frame, and a separate thread waits for it.
    /// The compositor can take a frame once the GPU finished it, so this is when the frame was ready.
    /// </remarks>
    internal sealed unsafe class EglFrameReadyWatcher : IDisposable
    {
        private const uint egl_sync_fence = 0x30F9;
        private const int egl_timeout_expired = 0x30F5;
        private const int egl_condition_satisfied = 0x30F6;

        /// <summary>
        /// How long one wait lasts before the thread checks whether it should stop (1 s).
        /// </summary>
        private const ulong wait_timeout = 1_000_000_000;

        // eglCreateSync(KHR), eglClientWaitSync(KHR) and eglDestroySync(KHR). With no attributes, the core and KHR versions take the same arguments.
        private readonly delegate* unmanaged[Cdecl]<IntPtr, uint, IntPtr, IntPtr> createSync;
        private readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, ulong, int> clientWaitSync;
        private readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint> destroySync;

        private readonly IntPtr display;
        private readonly Func<long> clock;
        private readonly BlockingCollection<(ulong Frame, IntPtr Sync)> pending = new BlockingCollection<(ulong, IntPtr)>();
        private readonly ConcurrentQueue<(ulong Frame, long Ready)> finished = new ConcurrentQueue<(ulong, long)>();
        private readonly Thread thread;
        private volatile bool disposed;

        private EglFrameReadyWatcher(IntPtr display, Func<long> clock, IntPtr create, IntPtr wait, IntPtr destroy)
        {
            this.display = display;
            this.clock = clock;
            createSync = (delegate* unmanaged[Cdecl]<IntPtr, uint, IntPtr, IntPtr>)create;
            clientWaitSync = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, ulong, int>)wait;
            destroySync = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint>)destroy;

            thread = new Thread(run)
            {
                Name = "FrameReadyWatcher",
                IsBackground = true,
            };
            thread.Start();
        }

        /// <summary>
        /// Creates a watcher for the current EGL display. Call on the draw thread, with the GL context current.
        /// Returns <c>null</c> when EGL fences are not available.
        /// </summary>
        public static EglFrameReadyWatcher? Create(Func<long> clock)
        {
            try
            {
                IntPtr display = SDL_EGL_GetCurrentDisplay();
                if (display == IntPtr.Zero)
                    return null;

                IntPtr proc(string name) => SDL_EGL_GetProcAddress(name);

                IntPtr create = proc("eglCreateSync"), wait = proc("eglClientWaitSync"), destroy = proc("eglDestroySync");

                if (create == IntPtr.Zero || wait == IntPtr.Zero || destroy == IntPtr.Zero)
                {
                    create = proc("eglCreateSyncKHR");
                    wait = proc("eglClientWaitSyncKHR");
                    destroy = proc("eglDestroySyncKHR");
                }

                if (create == IntPtr.Zero || wait == IntPtr.Zero || destroy == IntPtr.Zero)
                    return null;

                // Check that fences can be made on this display.
                IntPtr test = ((delegate* unmanaged[Cdecl]<IntPtr, uint, IntPtr, IntPtr>)create)(display, egl_sync_fence, IntPtr.Zero);
                if (test == IntPtr.Zero)
                    return null;

                ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint>)destroy)(display, test);

                return new EglFrameReadyWatcher(display, clock, create, wait, destroy);
            }
            catch (Exception e)
            {
                Logger.Error(e, "Could not set up EGL fences for frame pacing.");
                return null;
            }
        }

        /// <summary>
        /// Watches the GPU work queued so far. Call on the draw thread right before the buffer swap, which flushes the fence to the GPU.
        /// </summary>
        public void Watch(ulong frame)
        {
            IntPtr sync = createSync(display, egl_sync_fence, IntPtr.Zero);

            if (sync != IntPtr.Zero)
                pending.Add((frame, sync));
        }

        /// <summary>
        /// Returns a frame which the GPU finished since the last call, with the time it finished.
        /// </summary>
        public bool TryGetFinished(out ulong frame, out long ready)
        {
            bool found = finished.TryDequeue(out var entry);
            (frame, ready) = entry;
            return found;
        }

        private void run()
        {
            foreach (var (frame, sync) in pending.GetConsumingEnumerable())
            {
                int result;

                do
                    result = clientWaitSync(display, sync, 0, wait_timeout);
                while (result == egl_timeout_expired && !disposed);

                long ready = clock();
                destroySync(display, sync);

                if (result == egl_condition_satisfied)
                    finished.Enqueue((frame, ready));
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;
            pending.CompleteAdding();
            thread.Join(TimeSpan.FromSeconds(2));
        }
    }
}
