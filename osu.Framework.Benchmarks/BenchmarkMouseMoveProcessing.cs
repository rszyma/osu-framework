// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using NUnit.Framework;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Input;
using osu.Framework.Input.Events;
using osu.Framework.Input.StateChanges;
using osuTK;

namespace osu.Framework.Benchmarks
{
    /// <summary>
    /// Update-thread cost of processing several mouse position changes in one frame,
    /// in a scene shaped like gameplay (an outer input manager with a nested pass-through one).
    /// </summary>
    public partial class BenchmarkMouseMoveProcessing : GameBenchmark
    {
        [Params(1, 4, 8, 16)]
        public int EventsPerFrame { get; set; }

        private TestGame game = null!;
        private float t;

        [Test]
        [Benchmark]
        public void RunFrame()
        {
            for (int i = 0; i < EventsPerFrame; i++)
            {
                t += 0.002f;
                // Rented like MouseHandler does, so the benchmark itself does not allocate.
                game.Input.Pending.Add(MousePositionAbsoluteInput.Rent(new Vector2(683 + 500 * MathF.Sin(t * 3), 384 + 300 * MathF.Cos(t * 2))));
            }

            RunSingleFrame();
        }

        protected override Game CreateGame() => game = new TestGame();

        private partial class TestGame : Game
        {
            public InjectingInputManager Input = null!;

            protected override void LoadComplete()
            {
                base.LoadComplete();

                // Measure the work, not the frame limiter.
                Host.MaximumUpdateHz = Host.MaximumDrawHz = 0;

                var random = new Random(1);

                // Stands in for the ruleset input manager with hit objects and a cursor.
                var nested = new PassThroughInputManager { RelativeSizeAxes = Axes.Both };

                for (int i = 0; i < 300; i++)
                {
                    nested.Add(new Container
                    {
                        Position = new Vector2(random.Next(0, 1300), random.Next(0, 700)),
                        Size = new Vector2(80),
                        Children = new Drawable[]
                        {
                            new HoverBox { RelativeSizeAxes = Axes.Both },
                            new HoverBox { Size = new Vector2(40) },
                            new Container { RelativeSizeAxes = Axes.Both, Child = new HoverBox { Size = new Vector2(20) } },
                        }
                    });
                }

                nested.Add(new CursorContainer());

                Input = new InjectingInputManager { RelativeSizeAxes = Axes.Both };

                // Stands in for HUD and overlays outside the nested input manager.
                for (int i = 0; i < 200; i++)
                {
                    Input.Add(new HoverBox
                    {
                        Position = new Vector2(random.Next(0, 1300), random.Next(0, 700)),
                        Size = new Vector2(60),
                    });
                }

                Input.Add(nested);
                Add(Input);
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

        private partial class HoverBox : Box
        {
            protected override bool OnHover(HoverEvent e) => false;

            protected override bool OnMouseMove(MouseMoveEvent e) => false;
        }
    }
}
