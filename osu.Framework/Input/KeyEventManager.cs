// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Extensions.ObjectExtensions;
using osu.Framework.Graphics;
using osu.Framework.Input.Events;
using osu.Framework.Input.States;
using osuTK.Input;

namespace osu.Framework.Input
{
    /// <summary>
    /// Manages state events for a single key.
    /// </summary>
    public class KeyEventManager : ButtonEventManager<Key>
    {
        // Reused for each repeat, which happens many times while the key is held.
        private readonly HashSet<Drawable> inputQueueSet = new HashSet<Drawable>();
        private readonly Func<Drawable, bool> isInInputQueue;

        public KeyEventManager(Key key)
            : base(key)
        {
            isInInputQueue = inputQueueSet.Contains;
        }

        public void HandleRepeat(InputState state)
        {
            // Only drawables that can still handle input should handle the repeat
            inputQueueSet.Clear();
            inputQueueSet.UnionWith(InputQueue);

            PropagateButtonEvent(ButtonDownInputQueue.AsNonNull(), isInInputQueue, new KeyDownEvent(state, Button, true));

            inputQueueSet.Clear();
        }

        protected override Drawable? HandleButtonDown(InputState state, List<Drawable> targets) => PropagateButtonEvent(targets, new KeyDownEvent(state, Button));

        protected override void HandleButtonUp(InputState state, List<Drawable> targets) =>
            PropagateButtonEvent(targets, new KeyUpEvent(state, Button));

        protected override bool SuppressLoggingEventInformation(Drawable drawable) => drawable is ICanSuppressKeyEventLogging canSuppress && canSuppress.SuppressKeyEventLogging;
    }
}
