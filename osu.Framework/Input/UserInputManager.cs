// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Immutable;
using System.Drawing;
using osu.Framework.Configuration;
using osu.Framework.Extensions.EnumExtensions;
using osu.Framework.Input.Handlers;
using osu.Framework.Input.Handlers.Mouse;
using osu.Framework.Input.StateChanges;
using osu.Framework.Input.StateChanges.Events;
using osu.Framework.Platform;
using osuTK;
using osuTK.Input;
using RectangleF = osu.Framework.Graphics.Primitives.RectangleF;

namespace osu.Framework.Input
{
    public partial class UserInputManager : PassThroughInputManager
    {
        protected override ImmutableArray<InputHandler> InputHandlers => Host.AvailableInputHandlers;

        public override bool HandleHoverEvents => Host.Window?.CursorInWindow.Value ?? true;

        protected internal override bool ShouldBeAlive => true;

        protected internal UserInputManager()
        {
            // UserInputManager is at the very top of the draw hierarchy, so it has no parent updating its IsAlive state
            IsAlive = true;
            UseParentInput = false;
        }

        protected override void Update()
        {
            base.Update();

            if (Host.LateMousePosition is LateMousePosition late)
            {
                bool controlledByMouse = MouseSource is MouseHandler
                                         && CurrentState.Mouse.IsPositionValid
                                         && CurrentState.Mouse.LastSource is not (ISourcedFromTouch or ISourcedFromPen);

                late.Commit(controlledByMouse ? CurrentState.Mouse.Position : null);
            }
        }

        public override void HandleInputStateChange(InputStateChangeEvent inputStateChange)
        {
            switch (inputStateChange)
            {
                case MousePositionChangeEvent mousePositionChange:
                    var mouse = mousePositionChange.State.Mouse;

                    if (Host.Window != null)
                        mouse.Position = ConfineToWindow(mouse.Position, Host.Window);

                    break;

                case ButtonStateChangeEvent<MouseButton> buttonChange:
                    // presses registered when the mouse pointer is outside the window are ignored.
                    // however, releases registered when the mouse pointer is outside the window cannot be ignored;
                    // handling them is essential to correctly handling mouse capture (only applicable when relative mode is disabled).
                    if (buttonChange.Kind == ButtonStateChangeKind.Pressed && Host.Window?.CursorInWindow.Value == false)
                        return;

                    break;

                case MouseScrollChangeEvent:
                    if (Host.Window?.CursorInWindow.Value == false)
                        return;

                    break;
            }

            base.HandleInputStateChange(inputStateChange);
        }

        /// <summary>
        /// Limits a new mouse position to the area in which the cursor may be.
        /// </summary>
        internal static Vector2 ConfineToWindow(Vector2 position, IWindow window)
        {
            RectangleF? cursorConfineRect = null;
            var clientSize = window.ClientSize;
            var windowRect = new RectangleF(0, 0, clientSize.Width, clientSize.Height);

            if (window.CursorState.HasFlagFast(CursorState.Confined))
            {
                cursorConfineRect = window.CursorConfineRect ?? windowRect;
            }
            else if (mouseOutsideAllDisplays(position, window))
            {
                // Implicitly confine the cursor to prevent a feedback loop of MouseHandler warping the cursor to an invalid position
                // and the OS immediately warping it back inside a display.

                // Window.CursorConfineRect is not used here as that should only be used when confining is explicitly enabled.
                cursorConfineRect = windowRect;
            }

            if (cursorConfineRect.HasValue)
                position = Vector2.Clamp(position, cursorConfineRect.Value.Location, cursorConfineRect.Value.Location + cursorConfineRect.Value.Size - Vector2.One);

            return position;
        }

        private static bool mouseOutsideAllDisplays(Vector2 mousePosition, IWindow window)
        {
            Point windowLocation;

            switch (window.WindowMode.Value)
            {
                case WindowMode.Windowed:
                    if (!window.PositionAccurate)
                        return false;

                    windowLocation = window.Position;
                    break;

                default:
                    windowLocation = window.CurrentDisplayBindable.Value.Bounds.Location;
                    break;
            }

            float scale = window.Scale;
            mousePosition /= scale;

            int x = (int)MathF.Floor(windowLocation.X + mousePosition.X);
            int y = (int)MathF.Floor(windowLocation.Y + mousePosition.Y);

            foreach (var display in window.Displays)
            {
                if (display.Bounds.Contains(x, y))
                    return false;
            }

            return true;
        }
    }
}
