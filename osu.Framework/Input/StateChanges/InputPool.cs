// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System.Collections.Concurrent;

namespace osu.Framework.Input.StateChanges
{
    /// <summary>
    /// An <see cref="IInput"/> which goes back to a pool after an <see cref="InputManager"/> applied it.
    /// </summary>
    internal interface IPooledInput
    {
        /// <summary>
        /// Returns this input to its pool. Does nothing for inputs which were not rented from a pool.
        /// </summary>
        void Release();
    }

    /// <summary>
    /// A pool of inputs which are rented on an input thread and released on the update thread.
    /// </summary>
    internal static class InputPool<T>
        where T : class, new()
    {
        private static readonly ConcurrentQueue<T> pool = new ConcurrentQueue<T>();

        public static T Get() => pool.TryDequeue(out var item) ? item : new T();

        public static void Return(T item) => pool.Enqueue(item);
    }
}
