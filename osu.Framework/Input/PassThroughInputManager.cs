// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using osu.Framework.Graphics;
using osu.Framework.Input.Events;
using osu.Framework.Input.StateChanges;
using osu.Framework.Input.States;
using osuTK;
using osuTK.Input;
using JoystickState = osu.Framework.Input.States.JoystickState;

namespace osu.Framework.Input
{
    /// <summary>An <see cref="InputManager"/> with an ability to use parent <see cref="InputManager"/>'s input.</summary>
    /// <remarks>
    /// There are two modes of operation for this class:
    /// When <see cref="UseParentInput"/> is false, this input manager gets inputs only from own input handlers.
    /// When <see cref="UseParentInput"/> is true, this input manager ignore any local input handlers and
    /// gets inputs from the parent (its ancestor in the scene graph) <see cref="InputManager"/> in the following way:
    /// For mouse input, this only considers input that is passed as events such as <see cref="MouseDownEvent"/>.
    /// For keyboard and other inputs, this input manager try to reflect parent <see cref="InputManager"/>'s <see cref="InputState"/> closely as possible.
    /// Thus, when this is attached to the scene graph initially and when <see cref="UseParentInput"/> becomes true,
    /// multiple events may fire to synchronise the local <see cref="InputState"/> with the parent's.
    /// </remarks>
    public partial class PassThroughInputManager : CustomInputManager, IRequireHighFrequencyMousePosition
    {
        private bool useParentInput = true;

        /// <summary>
        /// If there's an InputManager above us, decide whether we should use their available state.
        /// </summary>
        public virtual bool UseParentInput
        {
            get => useParentInput;
            set
            {
                if (useParentInput == value) return;

                ApplyDeferredInput();

                useParentInput = value;

                if (UseParentInput)
                    syncWithParent();
            }
        }

        private bool deferParentInput;

        /// <summary>
        /// Whether input from the parent <see cref="InputManager"/> is held until <see cref="ApplyDeferredInput"/> is called, rather than applied immediately.
        /// Movement is only held if it follows other held input, so that the order of all input is kept.
        /// </summary>
        /// <remarks>
        /// The parent handles input before it updates its children. If a clock between the parent and this input manager is processed during that update,
        /// input which is applied immediately is handled with the time of the previous frame.
        /// </remarks>
        public bool DeferParentInput
        {
            get => deferParentInput;
            set
            {
                deferParentInput = value;

                if (!value)
                    ApplyDeferredInput();
            }
        }

        /// <summary>
        /// Whether there is input which is held due to <see cref="DeferParentInput"/>.
        /// </summary>
        public bool HasDeferredInput => deferredInputs.Count > 0;

        private readonly Queue<IInput> deferredInputs = new Queue<IInput>();

        /// <summary>
        /// Applies all input which is held due to <see cref="DeferParentInput"/>.
        /// </summary>
        public void ApplyDeferredInput()
        {
            while (deferredInputs.TryDequeue(out var input))
                input.Apply(CurrentState, this);
        }

        private InputManager? parentInputManager;

        protected override void LoadComplete()
        {
            base.LoadComplete();
            parentInputManager = GetContainingInputManager();
            syncWithParent();
        }

        public override bool HandleHoverEvents => parentInputManager != null && UseParentInput ? parentInputManager.HandleHoverEvents : base.HandleHoverEvents;

        internal override bool BuildNonPositionalInputQueue(List<Drawable> queue, bool allowBlocking = true)
        {
            if (!PropagateNonPositionalInputSubTree) return false;

            if (!allowBlocking)
                base.BuildNonPositionalInputQueue(queue, false);
            else
                queue.Add(this);

            return false;
        }

        internal override bool BuildPositionalInputQueue(Vector2 screenSpacePos, List<Drawable> queue)
        {
            if (!PropagatePositionalInputSubTree) return false;

            queue.Add(this);
            return false;
        }

        protected override List<IInput> GetPendingInputs()
        {
            //we still want to call the base method to clear any pending states that may build up.
            var pendingInputs = base.GetPendingInputs();

            if (UseParentInput)
                pendingInputs.Clear();

            return pendingInputs;
        }

        /// <summary>
        /// Reused to apply the mouse position of the parent, so that each mouse move does not allocate.
        /// </summary>
        private readonly MousePositionAbsoluteInput parentMousePositionInput = new MousePositionAbsoluteInput();

        protected override bool Handle(UIEvent e)
        {
            if (!UseParentInput) return false;

            // Don't handle mouse events sourced from touches, we may have a
            // child drawable handling actual touches, we will produce one ourselves.
            if (e is MouseEvent && e.CurrentState.Mouse.LastSource is ISourcedFromTouch)
                return false;

            // Synthesize pen inputs from pen events
            if (e is MouseEvent && e.CurrentState.Mouse.LastSource is ISourcedFromPen penInput)
            {
                switch (e)
                {
                    case MouseDownEvent penDown:
                        Debug.Assert(penDown.Button == MouseButton.Left);
                        applyParentInput(new MouseButtonInputFromPen(true) { DeviceType = penInput.DeviceType });
                        return false;

                    case MouseUpEvent penUp:
                        Debug.Assert(penUp.Button == MouseButton.Left);
                        applyParentInput(new MouseButtonInputFromPen(false) { DeviceType = penInput.DeviceType });
                        return false;

                    case MouseMoveEvent penMove:
                        if (HasDeferredInput || penMove.ScreenSpaceMousePosition != CurrentState.Mouse.Position)
                        {
                            applyParentInput(new MousePositionAbsoluteInputFromPen
                            {
                                Position = penMove.ScreenSpaceMousePosition,
                                DeviceType = penInput.DeviceType
                            }, isMovement: true);
                        }

                        return false;
                }
            }

            switch (e)
            {
                case MouseDownEvent mouseDown:
                    applyParentInput(new MouseButtonInput(mouseDown.Button, true));
                    break;

                case MouseUpEvent mouseUp:
                    applyParentInput(new MouseButtonInput(mouseUp.Button, false));
                    break;

                case MouseMoveEvent mouseMove:
                    if (HasDeferredInput)
                        applyParentInput(new MousePositionAbsoluteInput { Position = mouseMove.ScreenSpaceMousePosition }, isMovement: true);
                    else if (mouseMove.ScreenSpaceMousePosition != CurrentState.Mouse.Position)
                    {
                        parentMousePositionInput.Position = mouseMove.ScreenSpaceMousePosition;
                        applyParentInput(parentMousePositionInput, isMovement: true);
                    }

                    break;

                case ScrollEvent scroll:
                    applyParentInput(new MouseScrollRelativeInput { Delta = scroll.ScrollDelta, IsPrecise = scroll.IsPrecise });
                    break;

                case KeyDownEvent keyDown:
                    if (keyDown.Repeat)
                        return false;

                    applyParentInput(new KeyboardKeyInput(keyDown.Key, true));
                    break;

                case KeyUpEvent keyUp:
                    applyParentInput(new KeyboardKeyInput(keyUp.Key, false));
                    break;

                case TouchEvent touch:
                    applyParentInput(new TouchInput(touch.ScreenSpaceTouch, touch.IsActive(touch.ScreenSpaceTouch)), isMovement: touch is TouchMoveEvent);
                    break;

                case JoystickPressEvent joystickPress:
                    applyParentInput(new JoystickButtonInput(joystickPress.Button, true));
                    break;

                case JoystickReleaseEvent joystickRelease:
                    applyParentInput(new JoystickButtonInput(joystickRelease.Button, false));
                    break;

                case JoystickAxisMoveEvent joystickAxisMove:
                    applyParentInput(new JoystickAxisInput(joystickAxisMove.Axis), isMovement: true);
                    break;

                case MidiDownEvent midiDown:
                    applyParentInput(new MidiKeyInput(midiDown.Key, midiDown.Velocity, true));
                    break;

                case MidiUpEvent midiUp:
                    applyParentInput(new MidiKeyInput(midiUp.Key, midiUp.Velocity, false));
                    break;

                case TabletPenButtonPressEvent tabletPenButtonPress:
                    applyParentInput(new TabletPenButtonInput(tabletPenButtonPress.Button, true));
                    break;

                case TabletPenButtonReleaseEvent tabletPenButtonRelease:
                    applyParentInput(new TabletPenButtonInput(tabletPenButtonRelease.Button, false));
                    break;

                case TabletAuxiliaryButtonPressEvent tabletAuxiliaryButtonPress:
                    applyParentInput(new TabletAuxiliaryButtonInput(tabletAuxiliaryButtonPress.Button, true));
                    break;

                case TabletAuxiliaryButtonReleaseEvent tabletAuxiliaryButtonRelease:
                    applyParentInput(new TabletAuxiliaryButtonInput(tabletAuxiliaryButtonRelease.Button, false));
                    break;
            }

            return false;
        }

        private void applyParentInput(IInput input, bool isMovement = false)
        {
            if (HasDeferredInput || (DeferParentInput && !isMovement))
                deferredInputs.Enqueue(input);
            else
                input.Apply(CurrentState, this);
        }

        protected override void Update()
        {
            base.Update();

            // There are scenarios wherein we cannot receive the release events of pressed inputs. For simplicity, sync every frame.
            // This intentionally omits mouse position syncing because they don't apply to the above logic of "being unable to receive" such events
            // (and also because there are game-side usages that stop working correctly if that is done, e.g. osu! touch input handling)
            // Skipped while input is held, as that may contain the releases and has to be applied in order.
            if (UseParentInput && !HasDeferredInput)
            {
                syncReleasedInputs();
                syncJoystickAxes();
            }
        }

        /// <summary>
        /// Synchronises <see cref="InputManager.CurrentState"/> with the parent input manager
        /// to catch up with any changes that occurred since <see cref="UseParentInput"/> was disabled,
        /// or to set our initial state such that it matches the parent input manager.
        /// </summary>
        private void syncWithParent()
        {
            syncReleasedInputs();
            syncJoystickAxes();
            syncMousePosition();
        }

        private void syncReleasedInputs()
        {
            if (parentInputManager == null)
                return;

            var parentState = parentInputManager.CurrentState;
            var mouseDiff = (parentState?.Mouse?.Buttons ?? new ButtonStates<MouseButton>()).EnumerateDifference(CurrentState.Mouse.Buttons);
            var keyDiff = (parentState?.Keyboard.Keys ?? new ButtonStates<Key>()).EnumerateDifference(CurrentState.Keyboard.Keys);
            var touchDiff = (parentState?.Touch ?? new TouchState()).EnumerateDifference(CurrentState.Touch);
            var joyButtonDiff = (parentState?.Joystick?.Buttons ?? new ButtonStates<JoystickButton>()).EnumerateDifference(CurrentState.Joystick.Buttons);
            var midiDiff = (parentState?.Midi?.Keys ?? new ButtonStates<MidiKey>()).EnumerateDifference(CurrentState.Midi.Keys);
            var tabletPenDiff = (parentState?.Tablet?.PenButtons ?? new ButtonStates<TabletPenButton>()).EnumerateDifference(CurrentState.Tablet.PenButtons);
            var tabletAuxiliaryDiff = (parentState?.Tablet?.AuxiliaryButtons ?? new ButtonStates<TabletAuxiliaryButton>()).EnumerateDifference(CurrentState.Tablet.AuxiliaryButtons);

            if (mouseDiff.Released.Length > 0)
                new MouseButtonInput(mouseDiff.Released.Select(button => new ButtonInputEntry<MouseButton>(button, false))).Apply(CurrentState, this);
            foreach (var key in keyDiff.Released)
                new KeyboardKeyInput(key, false).Apply(CurrentState, this);
            if (touchDiff.deactivated.Length > 0)
                new TouchInput(touchDiff.deactivated, false).Apply(CurrentState, this);
            foreach (var button in joyButtonDiff.Released)
                new JoystickButtonInput(button, false).Apply(CurrentState, this);
            foreach (var key in midiDiff.Released)
                new MidiKeyInput(key, parentState?.Midi?.Velocities.GetValueOrDefault(key) ?? 0, false).Apply(CurrentState, this);
            foreach (var button in tabletPenDiff.Released)
                new TabletPenButtonInput(button, false).Apply(CurrentState, this);
            foreach (var button in tabletAuxiliaryDiff.Released)
                new TabletAuxiliaryButtonInput(button, false).Apply(CurrentState, this);
        }

        private void syncJoystickAxes()
        {
            if (parentInputManager == null)
                return;

            var parentState = parentInputManager.CurrentState;

            // Basically only perform the full state diff if we have found that any axis changed.
            // This avoids unnecessary alloc overhead.
            for (int i = 0; i < JoystickState.MAX_AXES; i++)
            {
                if (parentState?.Joystick?.AxesValues[i] != CurrentState.Joystick.AxesValues[i])
                {
                    new JoystickAxisInput(parentState?.Joystick?.GetAxes() ?? Array.Empty<JoystickAxis>()).Apply(CurrentState, this);
                    break;
                }
            }
        }

        private void syncMousePosition()
        {
            if (parentInputManager == null)
                return;

            var parentMousePosition = parentInputManager.CurrentState.Mouse.Position;

            if (parentMousePosition != CurrentState.Mouse.Position)
                new MousePositionAbsoluteInput { Position = parentMousePosition }.Apply(CurrentState, this);
        }
    }
}
