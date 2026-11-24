// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using NUnit.Framework;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Input;
using osu.Framework.Input.Bindings;
using osu.Framework.Input.Events;
using osu.Framework.Input.StateChanges;
using osuTK;
using osuTK.Input;

namespace osu.Framework.Benchmarks
{
    /// <summary>
    /// Update-thread cost of a key press and release, in a scene shaped like gameplay
    /// (an outer input manager with a nested pass-through one which holds a key binding container).
    /// </summary>
    public partial class BenchmarkKeyPressProcessing : GameBenchmark
    {
        private TestGame game = null!;

        [Test]
        [Benchmark]
        public void PressAndRelease()
        {
            game.Input.Pending.Add(new KeyboardKeyInput(Key.Z, true));
            RunSingleFrame();

            game.Input.Pending.Add(new KeyboardKeyInput(Key.Z, false));
            RunSingleFrame();
        }

        protected override Game CreateGame() => game = new TestGame();

        private enum TestAction
        {
            Left,
            Right,
        }

        private partial class TestGame : Game
        {
            public InjectingInputManager Input = null!;

            protected override void LoadComplete()
            {
                base.LoadComplete();

                // Measure the work, not the frame limiter.
                Host.MaximumUpdateHz = Host.MaximumDrawHz = 0;

                var random = new Random(1);

                // Stands in for the ruleset input manager with its key binding container and hit objects.
                var bindings = new TestKeyBindingContainer { RelativeSizeAxes = Axes.Both };

                for (int i = 0; i < 300; i++)
                {
                    bindings.Add(new ActionReceiver
                    {
                        Position = new Vector2(random.Next(0, 1300), random.Next(0, 700)),
                        Size = new Vector2(80),
                        // Stands in for the hit object which is hit.
                        HandlesActions = i == 150,
                    });
                }

                Input = new InjectingInputManager { RelativeSizeAxes = Axes.Both };
                Input.Add(new PassThroughInputManager { RelativeSizeAxes = Axes.Both, Child = bindings });
                Add(Input);
            }
        }

        private partial class TestKeyBindingContainer : KeyBindingContainer<TestAction>
        {
            public TestKeyBindingContainer()
                : base(SimultaneousBindingMode.Unique)
            {
            }

            public override IEnumerable<IKeyBinding> DefaultKeyBindings => new[]
            {
                new KeyBinding(InputKey.Z, TestAction.Left),
                new KeyBinding(InputKey.X, TestAction.Right),
                new KeyBinding(InputKey.MouseLeft, TestAction.Left),
                new KeyBinding(InputKey.MouseRight, TestAction.Right),
            };
        }

        private partial class ActionReceiver : Box, IKeyBindingHandler<TestAction>
        {
            public bool HandlesActions;

            public bool OnPressed(KeyBindingPressEvent<TestAction> e) => HandlesActions;

            public void OnReleased(KeyBindingReleaseEvent<TestAction> e)
            {
            }
        }

        private partial class InjectingInputManager : PassThroughInputManager
        {
            public readonly List<IInput> Pending = new List<IInput>();

            public InjectingInputManager()
            {
                UseParentInput = false;
            }

            protected override List<IInput> GetPendingInputs()
            {
                var inputs = base.GetPendingInputs();
                inputs.AddRange(Pending);
                Pending.Clear();
                return inputs;
            }
        }
    }
}
