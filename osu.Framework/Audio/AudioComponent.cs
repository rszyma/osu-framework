// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using osu.Framework.Development;
using osu.Framework.Platform;
using osu.Framework.Statistics;

namespace osu.Framework.Audio
{
    /// <summary>
    /// A base class for audio components which offers audio thread deferring, disposal and basic update logic.
    /// </summary>
    public abstract class AudioComponent : IDisposable, IUpdateable
    {
        /// <summary>
        /// Audio operations will be run on a separate dedicated thread, so we need to schedule any audio API calls using this queue.
        /// </summary>
        /// <remarks>
        /// The entries are structs, so that enqueueing an action does not allocate.
        /// </remarks>
        private readonly ConcurrentQueue<PendingAction> pendingActions = new ConcurrentQueue<PendingAction>();

        /// <summary>
        /// Whether actions are waiting to be performed on the audio thread.
        /// </summary>
        protected bool HasPendingActions => !pendingActions.IsEmpty;

        private bool acceptingActions = true;

        /// <summary>
        /// Whether an audio thread specific action can be performed inline.
        /// </summary>
        protected bool CanPerformInline =>
            ThreadSafety.IsAudioThread || (ThreadSafety.ExecutionMode == ExecutionMode.SingleThread && ThreadSafety.IsUpdateThread);

        /// <summary>
        /// Enqueues an action to be performed on the audio thread.
        /// </summary>
        /// <remarks>
        /// This does not allocate if <paramref name="action"/> is cached.
        /// </remarks>
        /// <param name="action">The action to perform.</param>
        protected void EnqueueAction(Action action)
        {
            if (CanPerformInline)
            {
                action();
                return;
            }

            if (acceptingActions)
                pendingActions.Enqueue(new PendingAction(action, null, null, null));
        }

        /// <summary>
        /// Enqueues an action with a state object to be performed on the audio thread.
        /// </summary>
        /// <remarks>
        /// Unlike a lambda which captures the state, this does not allocate if <paramref name="action"/> is cached.
        /// </remarks>
        /// <param name="action">The action to perform.</param>
        /// <param name="state">The object to pass to <paramref name="action"/>.</param>
        protected void EnqueueAction(Action<object> action, object state)
        {
            if (CanPerformInline)
            {
                action(state);
                return;
            }

            if (acceptingActions)
                pendingActions.Enqueue(new PendingAction(null, action, state, null));
        }

        /// <summary>
        /// Enqueues an action to be performed on the audio thread, and returns a task for it.
        /// </summary>
        /// <param name="action">The action to perform.</param>
        /// <returns>A task which can be used for continuation logic. May return a <see cref="Task.CompletedTask"/> if called while already on the audio thread.</returns>
        protected Task EnqueueActionAsync(Action action)
        {
            if (CanPerformInline)
            {
                action();
                return Task.CompletedTask;
            }

            if (!acceptingActions)
                // we don't want consumers to block on operations after we are disposed.
                return Task.CompletedTask;

            var task = new Task(action);
            pendingActions.Enqueue(new PendingAction(null, null, null, task));
            return task;
        }

        /// <summary>
        /// Run each loop of the audio thread's execution after queued actions are completed to allow components to perform any additional operations.
        /// </summary>
        protected virtual void UpdateState()
        {
        }

        /// <summary>
        /// Run each loop of the audio thread's execution, after <see cref="UpdateState"/> as a way to update any child components.
        /// </summary>
        protected virtual void UpdateChildren()
        {
        }

        /// <summary>
        /// Updates this audio component. Always runs on the audio thread.
        /// </summary>
        public void Update()
        {
            ThreadSafety.EnsureNotUpdateThread();

            ObjectDisposedException.ThrowIf(IsDisposed, this);

            FrameStatistics.Add(StatisticsCounterType.TasksRun, pendingActions.Count);
            FrameStatistics.Increment(StatisticsCounterType.Components);

            while (!IsDisposed && pendingActions.TryDequeue(out PendingAction pending))
                pending.Run();

            if (!IsDisposed)
                UpdateState();

            UpdateChildren();
        }

        /// <summary>
        /// Whether this component has completed playback and is in a stopped state.
        /// </summary>
        public virtual bool HasCompleted => !IsAlive;

        /// <summary>
        /// When false, this component has completed all processing and is ready to be removed from its parent.
        /// </summary>
        public virtual bool IsAlive => !IsDisposed;

        /// <summary>
        /// Whether this component has finished loading its resources.
        /// </summary>
        public virtual bool IsLoaded => true;

        #region IDisposable Support

        public bool IsDisposed => isDisposed;

        private volatile bool isDisposed;

        public void Dispose()
        {
            acceptingActions = false;
            pendingActions.Enqueue(new PendingAction(null, static c => ((AudioComponent)c).Dispose(true), this, null));

            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            isDisposed = true;
        }

        #endregion

        private readonly record struct PendingAction(Action Action, Action<object> StateAction, object State, Task Task)
        {
            public void Run()
            {
                if (Task != null)
                {
                    Task.RunSynchronously();

                    if (Task.Exception != null)
                        ExceptionDispatchInfo.Throw(Task.Exception);

                    return;
                }

                if (StateAction != null)
                    StateAction(State);
                else
                    Action();
            }
        }
    }
}
