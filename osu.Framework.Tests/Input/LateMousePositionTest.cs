// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Drawing;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Input;
using osu.Framework.Input.Handlers;
using osu.Framework.Input.Handlers.Mouse;
using osu.Framework.Input.StateChanges;
using osu.Framework.Platform;
using osu.Framework.Testing;
using osu.Framework.Timing;
using osuTK;
using osuTK.Input;
using RectangleF = osu.Framework.Graphics.Primitives.RectangleF;

namespace osu.Framework.Tests.Input
{
    /// <summary>
    /// Feeds events of a window through the real <see cref="MouseHandler"/> and <see cref="UserInputManager"/>.
    /// </summary>
    [TestFixture]
    public partial class LateMousePositionTest
    {
        private const string variable = "OSU_FRAMEWORK_LATE_CURSOR";

        private string? previousVariable;

        [SetUp]
        public void SetUp()
        {
            previousVariable = Environment.GetEnvironmentVariable(variable);
            ThreadSafety.ExecutionMode = ExecutionMode.SingleThread;
            ThreadSafety.IsUpdateThread = true;
        }

        [TearDown]
        public void TearDown()
        {
            Environment.SetEnvironmentVariable(variable, previousVariable);
            ThreadSafety.IsUpdateThread = false;
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("0")]
        public void TestOffByDefault(string? value)
        {
            using var setup = new Setup(value);

            Assert.That(setup.Host.LateMousePosition, Is.Null);

            setup.Window.Move(new Vector2(100, 200));
            setup.Window.MoveBy(new Vector2(5, 6));
            setup.Update();
            Assert.That(setup.Position, Is.EqualTo(new Vector2(105, 206)));
        }

        [Test]
        public void TestCachedByHost([Values] bool enabled)
        {
            Environment.SetEnvironmentVariable(variable, enabled ? "1" : null);

            using var host = new TestRunHeadlessGameHost();
            var game = new TestGame();
            host.Run(game);
            Assert.That(game.Late, enabled ? Is.SameAs(host.LateMousePosition) : Is.Null);
        }

        [Test]
        public void TestIncludesMovementBeforeUpdate()
        {
            using var setup = new Setup("1");

            Assert.That(setup.Late.Latest, Is.Null);

            setup.Window.Move(new Vector2(100, 200));
            setup.Update();
            Assert.That(setup.Late.Applied, Is.EqualTo(new Vector2(100, 200)));
            Assert.That(setup.Late.Latest, Is.EqualTo(new Vector2(100, 200)));

            setup.Window.Move(new Vector2(110, 210));
            Assert.That(setup.Late.Latest, Is.EqualTo(new Vector2(110, 210)));
            Assert.That(setup.Late.Applied, Is.EqualTo(new Vector2(100, 200)));
            Assert.That(setup.Position, Is.EqualTo(new Vector2(100, 200)));

            setup.UpdateAndCheck();
            Assert.That(setup.Late.Applied, Is.EqualTo(new Vector2(110, 210)));
        }

        [TestCase(0.1)]
        [TestCase(0.37)]
        [TestCase(1)]
        [TestCase(4.2)]
        public void TestSensitivity(double sensitivity)
        {
            using var setup = new Setup("1");
            setup.Mouse.Sensitivity.Value = sensitivity;

            setup.Window.Move(new Vector2(500, 400));
            setup.Update();

            setup.Window.MoveBy(new Vector2(3, -2));
            setup.Window.MoveBy(new Vector2(4, 1));

            Vector2 expected = new Vector2(500, 400) + (new Vector2(3, -2) * (float)sensitivity + new Vector2(4, 1) * (float)sensitivity);
            Assert.That(setup.Late.Latest, Is.EqualTo(expected));
            setup.UpdateAndCheck();
        }

        [Test]
        public void TestClampedToWindow([Values] bool letterboxed)
        {
            using var setup = new Setup("1");
            var area = letterboxed ? new RectangleF(200, 100, 600, 500) : new RectangleF(0, 0, 1000, 800);

            setup.Window.State = CursorState.HiddenAndConfined;
            setup.Window.ConfineRect = letterboxed ? area : null;

            setup.Window.Move(new Vector2(500, 400));
            setup.Update();

            setup.Window.MoveBy(new Vector2(5000));
            Assert.That(setup.Late.Latest, Is.EqualTo(new Vector2(area.Right - 1, area.Bottom - 1)));
            setup.UpdateAndCheck();

            // movement beyond the edge must not be owed on the way back.
            setup.Window.MoveBy(new Vector2(-10));
            Assert.That(setup.Late.Latest, Is.EqualTo(new Vector2(area.Right - 11, area.Bottom - 11)));
            setup.UpdateAndCheck();

            setup.Window.Move(new Vector2(-50, -60));
            setup.Window.MoveBy(new Vector2(1, 2));
            Assert.That(setup.Late.Latest, Is.EqualTo(area.TopLeft + new Vector2(1, 2)));
            setup.UpdateAndCheck();
        }

        [Test]
        public void TestNotConfined()
        {
            using var setup = new Setup("1");
            setup.Window.State = CursorState.Hidden;

            setup.Window.Move(new Vector2(500, 400));
            setup.Update();

            // outside of the window, but on the display.
            setup.Window.MoveBy(new Vector2(600, 0));
            Assert.That(setup.Late.Latest, Is.EqualTo(new Vector2(1100, 400)));
            setup.UpdateAndCheck();

            // outside of all displays.
            setup.Window.MoveBy(new Vector2(5000, 0));
            Assert.That(setup.Late.Latest, Is.EqualTo(new Vector2(999, 400)));
            setup.UpdateAndCheck();
        }

        [Test]
        public void TestRandomMovementDoesNotDrift([Values(1, 2, 3, 4)] int seed)
        {
            using var setup = new Setup("1");
            var random = new Random(seed);

            setup.Window.State = CursorState.HiddenAndConfined;
            setup.Window.ConfineRect = new RectangleF(100.5f, 50.25f, 700.3f, 600.7f);
            setup.Mouse.Sensitivity.Value = 0.73;
            setup.Window.Move(new Vector2(500, 400));
            setup.Update();

            for (int frame = 0; frame < 5000; frame++)
            {
                for (int i = random.Next(6); i > 0; i--)
                {
                    if (random.Next(20) == 0)
                        setup.Window.Move(new Vector2(random.NextSingle() * 1200 - 100, random.NextSingle() * 1000 - 100));
                    else
                        setup.Window.MoveBy(new Vector2(random.Next(-90, 91), random.Next(-90, 91)));
                }

                setup.UpdateAndCheck();
            }
        }

        [Test]
        public void TestMovementAroundButtonPress()
        {
            using var setup = new Setup("1");

            setup.Window.Move(new Vector2(500, 400));
            setup.Update();

            setup.Window.MoveBy(new Vector2(10, 0));
            setup.Window.Press(MouseButton.Left);
            setup.Window.MoveBy(new Vector2(20, 0));

            Assert.That(setup.Late.Latest, Is.EqualTo(new Vector2(530, 400)));
            setup.UpdateAndCheck();
        }

        [Test]
        public void TestUnknownWhileOtherDeviceControlsPosition([Values] bool touch)
        {
            using var setup = new Setup("1");

            setup.Window.Move(new Vector2(500, 400));
            setup.Update();
            Assert.That(setup.Late.Latest, Is.Not.Null);

            if (touch)
                setup.Other.Add(new TouchInput(new Touch(TouchSource.Touch1, new Vector2(50)), true));
            else
                setup.Other.Add(new MousePositionAbsoluteInput { Position = new Vector2(50) });

            setup.Update();
            Assert.That(setup.Position, Is.EqualTo(new Vector2(50)));
            Assert.That(setup.Late.Latest, Is.Null);
            Assert.That(setup.Late.Applied, Is.Null);

            if (touch)
                setup.Other.Add(new TouchInput(new Touch(TouchSource.Touch1, new Vector2(50)), false));

            setup.Clock.CurrentTime += 1000;
            setup.Update();
            setup.Window.Move(new Vector2(300, 200));
            setup.Update();
            Assert.That(setup.Late.Latest, Is.EqualTo(new Vector2(300, 200)));
        }

        /// <summary>
        /// Another thread must never see movement twice or miss some while the update thread handles it.
        /// </summary>
        [Test]
        public void TestReadWhileUpdating()
        {
            const int movements = 200_000;

            using var setup = new Setup("1");
            setup.Window.State = CursorState.HiddenAndConfined;
            setup.Window.ConfineRect = new RectangleF(0, 0, movements * 2, 1000);
            setup.Window.Move(new Vector2(0, 5));
            setup.Update();

            var produce = Task.Factory.StartNew(() =>
            {
                for (int i = 0; i < movements; i++)
                    setup.Window.MoveBy(new Vector2(1, 0));
            }, TaskCreationOptions.LongRunning);

            var read = Task.Factory.StartNew(() =>
            {
                float last = 0;

                while (last < movements)
                {
                    float current = setup.Late.Latest!.Value.X;
                    if (current < last)
                        throw new InvalidOperationException($"went back from {last} to {current}");

                    last = current;
                }
            }, TaskCreationOptions.LongRunning);

            while (!read.IsCompleted)
                setup.Update();

            Task.WaitAll(produce, read);
            setup.UpdateAndCheck();
            Assert.That(setup.Position, Is.EqualTo(new Vector2(movements, 5)));
        }

        [Test]
        public void TestDoesNotAllocate()
        {
            using var setup = new Setup("1");
            setup.Window.State = CursorState.HiddenAndConfined;
            setup.Window.Move(new Vector2(500, 400));
            setup.Update();

            var late = new LateMousePosition(static p => Vector2.Clamp(p, Vector2.Zero, new Vector2(1000)));
            var queue = new PendingInputQueue();
            late.Commit(new Vector2(5));
            late.Enqueue(queue, new MousePositionRelativeInput { Delta = Vector2.One });

            _ = late.Latest;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
                _ = late.Latest;
            Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
        }

        private class Setup : IDisposable
        {
            public readonly TestHost Host;
            public readonly TestWindow Window;
            public readonly MouseHandler Mouse = new MouseHandler();
            public readonly OtherHandler Other = new OtherHandler();
            public readonly ManualClock Clock = new ManualClock { IsRunning = true };

            private readonly FramedClock framedClock;
            private readonly UserInputManager inputManager = new UserInputManager();

            public ILateMousePosition Late => Host.LateMousePosition!;
            public Vector2 Position => inputManager.CurrentState.Mouse.Position;

            public Setup(string? variableValue)
            {
                Environment.SetEnvironmentVariable(variable, variableValue);

                Host = new TestHost();
                var window = DispatchProxy.Create<ISDLWindow, TestWindow>();
                Window = (TestWindow)(object)window;

                setProperty(nameof(GameHost.Window), window);
                setProperty(nameof(GameHost.AvailableInputHandlers), ImmutableArray.Create<InputHandler>(Other, Mouse));

                Assert.That(Mouse.Initialize(Host));

                var dependencies = new DependencyContainer();
                dependencies.CacheAs<GameHost>(Host);

                framedClock = new FramedClock(Clock);
                inputManager.Load(framedClock, dependencies);
                Update();
            }

            private void setProperty(string name, object value) => typeof(GameHost).GetProperty(name)!.SetValue(Host, value);

            public void Update()
            {
                Clock.CurrentTime++;
                framedClock.ProcessFrame();
                inputManager.UpdateSubTree();
            }

            /// <summary>
            /// Checks that the update thread arrives at exactly the position which was available before.
            /// </summary>
            public void UpdateAndCheck()
            {
                Vector2? latest = Late.Latest;
                Update();
                Assert.That(Position, Is.EqualTo(latest));
                Assert.That(Late.Latest, Is.EqualTo(latest));
            }

            public void Dispose()
            {
                inputManager.Dispose();
                Host.Dispose();
            }
        }

        private partial class TestGame : Game
        {
            public ILateMousePosition? Late;

            protected override void LoadComplete()
            {
                base.LoadComplete();
                Late = Host.Dependencies.Get<ILateMousePosition>();
                Exit();
            }
        }

        private class TestHost : HeadlessGameHost
        {
        }

        private class OtherHandler : InputHandler
        {
            public override bool IsActive => true;
            public void Add(IInput input) => PendingInputs.Enqueue(input);
        }

        /// <summary>
        /// A window of 1000x800 on a display of 1920x1080.
        /// </summary>
        public class TestWindow : DispatchProxy
        {
            private readonly Dictionary<string, Delegate?> events = new Dictionary<string, Delegate?>();
            private readonly Display display = new Display(0, "test", new Rectangle(0, 0, 1920, 1080), new Rectangle(0, 0, 1920, 1080), Array.Empty<DisplayMode>());

            public CursorState State
            {
                get => cursorState.Value;
                set => cursorState.Value = value;
            }

            public RectangleF? ConfineRect;

            private readonly Bindable<CursorState> cursorState = new Bindable<CursorState>();

            public void Move(Vector2 position) => (events["MouseMove"] as Action<Vector2>)!.Invoke(position);
            public void MoveBy(Vector2 delta) => (events["MouseMoveRelative"] as Action<Vector2>)!.Invoke(delta);
            public void Press(MouseButton button) => (events["MouseDown"] as Action<MouseButton>)!.Invoke(button);

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                string name = method!.Name;

                if (name.StartsWith("add_", StringComparison.Ordinal))
                {
                    events[name[4..]] = Delegate.Combine(events.GetValueOrDefault(name[4..]), (Delegate?)args![0]);
                    return null;
                }

                switch (name)
                {
                    case "get_ClientSize":
                    case "get_Size":
                        return new Size(1000, 800);

                    case "get_CursorState":
                        return State;

                    case "get_CursorStateBindable":
                        return cursorState;

                    case "get_CursorConfineRect":
                        return ConfineRect;

                    case "get_IsActive":
                    case "get_CursorInWindow":
                        return new Bindable<bool>(true);

                    case "get_WindowMode":
                        return new Bindable<WindowMode>(WindowMode.Borderless);

                    case "get_CurrentDisplayBindable":
                        return new Bindable<Display>(display);

                    case "get_Displays":
                        return ImmutableArray.Create(display);

                    case "get_Scale":
                        return 1f;
                }

                return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
            }
        }
    }
}
