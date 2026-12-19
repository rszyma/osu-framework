// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using osu.Framework.Logging;

namespace osu.Framework.Platform.Linux.Wayland
{
    /// <summary>
    /// Asks the Wayland compositor when each frame of a surface reached the screen (the presentation-time protocol).
    /// </summary>
    /// <remarks>
    /// The requests and events use a private event queue on the connection which SDL opened,
    /// so they never mix with SDL's own handling. All methods must be called from one thread.
    /// </remarks>
    internal sealed unsafe class WaylandPresentationFeedback : IDisposable
    {
        /// <summary>
        /// A frame reached the screen at <paramref name="presentationTime"/> (CLOCK_MONOTONIC, nanoseconds),
        /// on an output which refreshes every <paramref name="refreshInterval"/> nanoseconds (0 if unknown or variable).
        /// </summary>
        public delegate void PresentedHandler(ulong frame, long presentationTime, long refreshInterval, bool vsync);

        public event PresentedHandler? Presented;

        /// <summary>
        /// A frame never reached the screen, for example because the next one replaced it.
        /// </summary>
        public event Action<ulong>? Discarded;

        /// <summary>
        /// A frame had to be committed at the latest <c>deadline</c> nanoseconds before its presentation time to be shown then.
        /// Raised right before <see cref="Presented"/>, and only when the compositor supports the experimental xx_presentation_deadline_v1 protocol.
        /// </summary>
        public event Action<ulong, long>? DeadlineReported;

        private const int clock_monotonic = 1;
        private const uint presentation_kind_vsync = 0x1;
        private const uint marshal_flag_destroy = 1;

        private readonly IntPtr display;
        private readonly IntPtr surface;

        private IntPtr queue;
        private IntPtr displayWrapper;
        private IntPtr registry;
        private IntPtr presentation;
        private uint presentationName;
        private uint presentationVersion;
        private int clockId = -1;

        private readonly bool requestDeadlines;
        private IntPtr deadlineManager;
        private uint deadlineManagerName;

        private readonly HashSet<IntPtr> pendingFeedback = new HashSet<IntPtr>();
        private GCHandle selfHandle;
        private bool disposed;

        private WaylandPresentationFeedback(IntPtr display, IntPtr surface, bool requestDeadlines)
        {
            this.display = display;
            this.surface = surface;
            this.requestDeadlines = requestDeadlines;
        }

        /// <summary>
        /// Binds the presentation-time protocol on the given connection, or returns <c>null</c> when it is not available.
        /// </summary>
        /// <param name="display">The <c>wl_display</c> of SDL's connection.</param>
        /// <param name="surface">The <c>wl_surface</c> of the window.</param>
        /// <param name="requestDeadlines">Whether to also ask for the deadline of each frame, if the compositor supports it.</param>
        public static WaylandPresentationFeedback? Create(IntPtr display, IntPtr surface, bool requestDeadlines = false)
        {
            if (display == IntPtr.Zero || surface == IntPtr.Zero || !Native.Load())
                return null;

            var feedback = new WaylandPresentationFeedback(display, surface, requestDeadlines);

            try
            {
                if (feedback.bind())
                    return feedback;
            }
            catch (Exception e)
            {
                Logger.Error(e, "Could not bind the Wayland presentation-time protocol.");
            }

            feedback.Dispose();
            return null;
        }

        private bool bind()
        {
            selfHandle = GCHandle.Alloc(this);

            queue = Native.CreateQueue(display);
            if (queue == IntPtr.Zero)
                return false;

            displayWrapper = Native.CreateWrapper(display);
            if (displayWrapper == IntPtr.Zero)
                return false;

            Native.SetQueue(displayWrapper, queue);

            // wl_display.get_registry
            var args = stackalloc ulong[1];
            args[0] = 0;
            registry = Native.MarshalArrayFlags(displayWrapper, 1, Native.RegistryInterface, Native.GetVersion(displayWrapper), 0, args);
            if (registry == IntPtr.Zero)
                return false;

            Native.AddDispatcher(registry, &dispatchRegistry, GCHandle.ToIntPtr(selfHandle), IntPtr.Zero);

            // Receive the globals, then the clock_id event of wp_presentation.
            if (Native.RoundtripQueue(display, queue) < 0)
                return false;

            if (presentation == IntPtr.Zero)
                return false;

            if (Native.RoundtripQueue(display, queue) < 0)
                return false;

            if (clockId != clock_monotonic)
            {
                Logger.Log($"Wayland presentation feedback uses clock {clockId}, not CLOCK_MONOTONIC.");
                return false;
            }

            if (requestDeadlines)
            {
                Logger.Log(deadlineManager != IntPtr.Zero
                    ? "Frame pacing uses the frame deadlines of the compositor (xx_presentation_deadline_v1)."
                    : "Frame pacing was asked to use the compositor's frame deadlines, but the compositor does not report them (no xx_presentation_deadline_v1).",
                    LoggingTarget.Performance);
            }

            return true;
        }

        /// <summary>
        /// Asks for feedback on the next commit of the surface. Call this right before the buffer swap.
        /// </summary>
        public void RequestFeedback(ulong frame)
        {
            if (presentation == IntPtr.Zero)
                return;

            // wp_presentation.feedback(surface, new_id)
            var args = stackalloc ulong[2];
            args[0] = (ulong)surface;
            args[1] = 0;

            IntPtr feedback = Native.MarshalArrayFlags(presentation, 1, Interfaces.Feedback, presentationVersion, 0, args);
            if (feedback == IntPtr.Zero)
                return;

            Native.AddDispatcher(feedback, &dispatchFeedback, GCHandle.ToIntPtr(selfHandle), (nint)frame);
            pendingFeedback.Add(feedback);

            if (deadlineManager == IntPtr.Zero)
                return;

            // xx_presentation_deadline_manager_v1.feedback(surface, new_id)
            IntPtr deadline = Native.MarshalArrayFlags(deadlineManager, 1, Interfaces.DeadlineFeedback, 1, 0, args);
            if (deadline == IntPtr.Zero)
                return;

            Native.AddDispatcher(deadline, &dispatchDeadline, GCHandle.ToIntPtr(selfHandle), (nint)frame);
            pendingFeedback.Add(deadline);
        }

        /// <summary>
        /// Handles the events which SDL's event handling already read from the connection, without waiting for more.
        /// </summary>
        /// <remarks>
        /// This never reads from the connection itself: libwayland makes a reader wait until every thread which prepared a read
        /// (SDL's, waiting for window events) reads too, which could stall the calling thread.
        /// SDL reads the connection continuously for window events, and puts these events in this queue.
        /// </remarks>
        public void DispatchPending()
        {
            if (queue != IntPtr.Zero)
                Native.DispatchQueuePending(display, queue);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int dispatchRegistry(IntPtr implementation, IntPtr target, uint opcode, IntPtr message, ulong* args)
        {
            if (GCHandle.FromIntPtr(implementation).Target is not WaylandPresentationFeedback self)
                return 0;

            try
            {
                switch (opcode)
                {
                    // global(name, interface, version)
                    case 0:
                        string? name = Marshal.PtrToStringUTF8((IntPtr)args[1]);

                        if (name == "wp_presentation" && self.presentation == IntPtr.Zero)
                            self.bindPresentation((uint)args[0], Math.Min((uint)args[2], 2u));
                        else if (name == "xx_presentation_deadline_manager_v1" && self.requestDeadlines && self.deadlineManager == IntPtr.Zero)
                            self.bindDeadlineManager((uint)args[0]);
                        break;

                    // global_remove(name)
                    case 1:
                        if ((uint)args[0] == self.presentationName)
                            self.presentation = IntPtr.Zero;
                        if ((uint)args[0] == self.deadlineManagerName)
                            self.deadlineManager = IntPtr.Zero;
                        break;
                }
            }
            catch
            {
                // Exceptions must not cross into native code.
            }

            return 0;
        }

        private void bindPresentation(uint name, uint version)
        {
            // wl_registry.bind(name, interface, version, new_id)
            var args = stackalloc ulong[4];
            args[0] = name;
            args[1] = (ulong)Interfaces.PresentationName;
            args[2] = version;
            args[3] = 0;

            presentation = Native.MarshalArrayFlags(registry, 0, Interfaces.Presentation, version, 0, args);
            if (presentation == IntPtr.Zero)
                return;

            presentationName = name;
            presentationVersion = version;
            Native.AddDispatcher(presentation, &dispatchPresentation, GCHandle.ToIntPtr(selfHandle), IntPtr.Zero);
        }

        private void bindDeadlineManager(uint name)
        {
            // wl_registry.bind(name, interface, version, new_id)
            var args = stackalloc ulong[4];
            args[0] = name;
            args[1] = (ulong)Interfaces.DeadlineManagerName;
            args[2] = 1;
            args[3] = 0;

            deadlineManager = Native.MarshalArrayFlags(registry, 0, Interfaces.DeadlineManager, 1, 0, args);
            if (deadlineManager != IntPtr.Zero)
                deadlineManagerName = name;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int dispatchDeadline(IntPtr implementation, IntPtr target, uint opcode, IntPtr message, ulong* args)
        {
            if (GCHandle.FromIntPtr(implementation).Target is not WaylandPresentationFeedback self)
                return 0;

            try
            {
                ulong frame = (ulong)(long)Native.GetUserData(target);

                // content_update_deadline(tv_nsec) or discarded; both destroy the object.
                long? deadline = opcode == 0 ? (uint)args[0] : null;
                self.finishFeedback(target);

                if (deadline != null)
                    self.DeadlineReported?.Invoke(frame, deadline.Value);
            }
            catch
            {
                // Exceptions must not cross into native code.
            }

            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int dispatchPresentation(IntPtr implementation, IntPtr target, uint opcode, IntPtr message, ulong* args)
        {
            // clock_id(clk_id)
            if (opcode == 0 && GCHandle.FromIntPtr(implementation).Target is WaylandPresentationFeedback self)
                self.clockId = (int)(uint)args[0];

            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int dispatchFeedback(IntPtr implementation, IntPtr target, uint opcode, IntPtr message, ulong* args)
        {
            if (GCHandle.FromIntPtr(implementation).Target is not WaylandPresentationFeedback self)
                return 0;

            try
            {
                ulong frame = (ulong)(long)Native.GetUserData(target);

                switch (opcode)
                {
                    // presented(tv_sec_hi, tv_sec_lo, tv_nsec, refresh, seq_hi, seq_lo, flags)
                    case 1:
                        long seconds = (long)(((ulong)(uint)args[0] << 32) | (uint)args[1]);
                        long time = seconds * 1_000_000_000 + (uint)args[2];
                        self.finishFeedback(target);
                        self.Presented?.Invoke(frame, time, (uint)args[3], ((uint)args[6] & presentation_kind_vsync) != 0);
                        break;

                    // discarded
                    case 2:
                        self.finishFeedback(target);
                        self.Discarded?.Invoke(frame);
                        break;
                }
            }
            catch
            {
                // Exceptions must not cross into native code.
            }

            return 0;
        }

        private void finishFeedback(IntPtr feedback)
        {
            pendingFeedback.Remove(feedback);
            Native.DestroyProxy(feedback);
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;

            foreach (var feedback in pendingFeedback)
                Native.DestroyProxy(feedback);
            pendingFeedback.Clear();

            if (presentation != IntPtr.Zero)
            {
                // wp_presentation.destroy
                Native.MarshalArrayFlags(presentation, 0, IntPtr.Zero, presentationVersion, marshal_flag_destroy, null);
                presentation = IntPtr.Zero;
            }

            if (deadlineManager != IntPtr.Zero)
            {
                // xx_presentation_deadline_manager_v1.destroy
                Native.MarshalArrayFlags(deadlineManager, 0, IntPtr.Zero, 1, marshal_flag_destroy, null);
                deadlineManager = IntPtr.Zero;
            }

            if (registry != IntPtr.Zero)
                Native.DestroyProxy(registry);
            if (displayWrapper != IntPtr.Zero)
                Native.DestroyWrapper(displayWrapper);
            if (queue != IntPtr.Zero)
                Native.DestroyQueue(queue);

            registry = displayWrapper = queue = IntPtr.Zero;

            if (selfHandle.IsAllocated)
                selfHandle.Free();
        }

        /// <summary>
        /// The protocol's interface descriptions, which libwayland needs to marshal requests and events.
        /// </summary>
        private static class Interfaces
        {
            public static readonly IntPtr PresentationName;
            public static readonly IntPtr Presentation;
            public static readonly IntPtr Feedback;
            public static readonly IntPtr DeadlineManagerName;
            public static readonly IntPtr DeadlineManager;
            public static readonly IntPtr DeadlineFeedback;

            static Interfaces()
            {
                IntPtr nullTypes = alloc(8 * 7);

                PresentationName = Marshal.StringToHGlobalAnsi("wp_presentation");
                Presentation = alloc(interface_size);
                Feedback = alloc(interface_size);

                IntPtr feedbackTypes = alloc(8 * 2);
                ((IntPtr*)feedbackTypes)[0] = Native.SurfaceInterface;
                ((IntPtr*)feedbackTypes)[1] = Feedback;

                IntPtr outputTypes = alloc(8);
                ((IntPtr*)outputTypes)[0] = Native.OutputInterface;

                IntPtr presentationMethods = messages(("destroy", "", nullTypes), ("feedback", "on", feedbackTypes));
                IntPtr presentationEvents = messages(("clock_id", "u", nullTypes));
                IntPtr feedbackEvents = messages(("sync_output", "o", outputTypes), ("presented", "uuuuuuu", nullTypes), ("discarded", "", nullTypes));

                writeInterface(Presentation, PresentationName, 2, 2, presentationMethods, 1, presentationEvents);
                writeInterface(Feedback, Marshal.StringToHGlobalAnsi("wp_presentation_feedback"), 2, 0, IntPtr.Zero, 3, feedbackEvents);

                DeadlineManagerName = Marshal.StringToHGlobalAnsi("xx_presentation_deadline_manager_v1");
                DeadlineManager = alloc(interface_size);
                DeadlineFeedback = alloc(interface_size);

                IntPtr deadlineFeedbackTypes = alloc(8 * 2);
                ((IntPtr*)deadlineFeedbackTypes)[0] = Native.SurfaceInterface;
                ((IntPtr*)deadlineFeedbackTypes)[1] = DeadlineFeedback;

                IntPtr deadlineManagerMethods = messages(("destroy", "", nullTypes), ("feedback", "on", deadlineFeedbackTypes));
                IntPtr deadlineFeedbackEvents = messages(("content_update_deadline", "u", nullTypes), ("discarded", "", nullTypes));

                writeInterface(DeadlineManager, DeadlineManagerName, 1, 2, deadlineManagerMethods, 0, IntPtr.Zero);
                writeInterface(DeadlineFeedback, Marshal.StringToHGlobalAnsi("xx_presentation_deadline_feedback_v1"), 1, 0, IntPtr.Zero, 2, deadlineFeedbackEvents);
            }

            // struct wl_interface { const char *name; int version; int method_count; const struct wl_message *methods; int event_count; const struct wl_message *events; }
            private const int interface_size = 40;

            // struct wl_message { const char *name; const char *signature; const struct wl_interface **types; }
            private const int message_size = 24;

            private static IntPtr alloc(int size)
            {
                IntPtr memory = Marshal.AllocHGlobal(size);
                new Span<byte>((void*)memory, size).Clear();
                return memory;
            }

            private static IntPtr messages(params (string name, string signature, IntPtr types)[] list)
            {
                IntPtr memory = alloc(message_size * list.Length);

                for (int i = 0; i < list.Length; i++)
                {
                    var message = (IntPtr*)(memory + message_size * i);
                    message[0] = Marshal.StringToHGlobalAnsi(list[i].name);
                    message[1] = Marshal.StringToHGlobalAnsi(list[i].signature);
                    message[2] = list[i].types;
                }

                return memory;
            }

            private static void writeInterface(IntPtr target, IntPtr name, int version, int methodCount, IntPtr methods, int eventCount, IntPtr events)
            {
                *(IntPtr*)target = name;
                *(int*)(target + 8) = version;
                *(int*)(target + 12) = methodCount;
                *(IntPtr*)(target + 16) = methods;
                *(int*)(target + 24) = eventCount;
                *(IntPtr*)(target + 32) = events;
            }
        }

        /// <summary>
        /// libwayland-client, which SDL already loaded for the window.
        /// </summary>
        private static class Native
        {
            public static IntPtr RegistryInterface;
            public static IntPtr SurfaceInterface;
            public static IntPtr OutputInterface;

            private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr> createQueue;
            private static delegate* unmanaged[Cdecl]<IntPtr, void> destroyQueue;
            private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr> createWrapper;
            private static delegate* unmanaged[Cdecl]<IntPtr, void> destroyWrapper;
            private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> setQueue;
            private static delegate* unmanaged[Cdecl]<IntPtr, uint, IntPtr, uint, uint, ulong*, IntPtr> marshalArrayFlags;
            private static delegate* unmanaged[Cdecl]<IntPtr, delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, IntPtr, ulong*, int>, IntPtr, IntPtr, int> addDispatcher;
            private static delegate* unmanaged[Cdecl]<IntPtr, void> destroyProxy;
            private static delegate* unmanaged[Cdecl]<IntPtr, uint> getVersion;
            private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr> getUserData;
            private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int> roundtripQueue;
            private static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int> dispatchQueuePending;

            private static bool? loaded;

            public static bool Load()
            {
                if (loaded != null)
                    return loaded.Value;

                try
                {
                    if (!NativeLibrary.TryLoad("libwayland-client.so.0", out IntPtr library))
                        return (loaded = false).Value;

                    IntPtr export(string name) => NativeLibrary.GetExport(library, name);

                    RegistryInterface = export("wl_registry_interface");
                    SurfaceInterface = export("wl_surface_interface");
                    OutputInterface = export("wl_output_interface");

                    createQueue = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)export("wl_display_create_queue");
                    destroyQueue = (delegate* unmanaged[Cdecl]<IntPtr, void>)export("wl_event_queue_destroy");
                    createWrapper = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)export("wl_proxy_create_wrapper");
                    destroyWrapper = (delegate* unmanaged[Cdecl]<IntPtr, void>)export("wl_proxy_wrapper_destroy");
                    setQueue = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)export("wl_proxy_set_queue");
                    marshalArrayFlags = (delegate* unmanaged[Cdecl]<IntPtr, uint, IntPtr, uint, uint, ulong*, IntPtr>)export("wl_proxy_marshal_array_flags");
                    addDispatcher = (delegate* unmanaged[Cdecl]<IntPtr, delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, IntPtr, ulong*, int>, IntPtr, IntPtr, int>)export("wl_proxy_add_dispatcher");
                    destroyProxy = (delegate* unmanaged[Cdecl]<IntPtr, void>)export("wl_proxy_destroy");
                    getVersion = (delegate* unmanaged[Cdecl]<IntPtr, uint>)export("wl_proxy_get_version");
                    getUserData = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)export("wl_proxy_get_user_data");
                    roundtripQueue = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int>)export("wl_display_roundtrip_queue");
                    dispatchQueuePending = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int>)export("wl_display_dispatch_queue_pending");

                    return (loaded = true).Value;
                }
                catch (Exception e)
                {
                    Logger.Error(e, "Could not load libwayland-client.");
                    return (loaded = false).Value;
                }
            }

            public static IntPtr CreateQueue(IntPtr display) => createQueue(display);
            public static void DestroyQueue(IntPtr queue) => destroyQueue(queue);
            public static IntPtr CreateWrapper(IntPtr proxy) => createWrapper(proxy);
            public static void DestroyWrapper(IntPtr wrapper) => destroyWrapper(wrapper);
            public static void SetQueue(IntPtr proxy, IntPtr queue) => setQueue(proxy, queue);

            public static IntPtr MarshalArrayFlags(IntPtr proxy, uint opcode, IntPtr @interface, uint version, uint flags, ulong* args)
                => marshalArrayFlags(proxy, opcode, @interface, version, flags, args);

            public static void AddDispatcher(IntPtr proxy, delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, IntPtr, ulong*, int> dispatcher, IntPtr implementation, IntPtr data)
                => addDispatcher(proxy, dispatcher, implementation, data);

            public static void DestroyProxy(IntPtr proxy) => destroyProxy(proxy);
            public static uint GetVersion(IntPtr proxy) => getVersion(proxy);
            public static IntPtr GetUserData(IntPtr proxy) => getUserData(proxy);
            public static int RoundtripQueue(IntPtr display, IntPtr queue) => roundtripQueue(display, queue);
            public static int DispatchQueuePending(IntPtr display, IntPtr queue) => dispatchQueuePending(display, queue);
        }
    }
}
