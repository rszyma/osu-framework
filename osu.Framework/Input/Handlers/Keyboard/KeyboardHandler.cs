// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Globalization;
using osu.Framework.Input.StateChanges;
using osu.Framework.Platform;
using osu.Framework.Statistics;
using TKKey = osuTK.Input.Key;

namespace osu.Framework.Input.Handlers.Keyboard
{
    public class KeyboardHandler : InputHandler
    {
        private static readonly GlobalStatistic<ulong> statistic_total_events = GlobalStatistics.Get<ulong>(StatisticGroupFor<KeyboardHandler>(), "Total events");

        /// <summary>
        /// The longest delay which can be asked for, in milliseconds.
        /// </summary>
        private const double max_delay = 20;

        /// <summary>
        /// How long key presses and releases wait before they are handled, in milliseconds. Set with OSU_FRAMEWORK_KEY_DELAY, e.g. to 0.5.
        /// </summary>
        /// <remarks>
        /// The mouse is not delayed, so a key press happens at the cursor position from this long after the press.
        /// osu!stable does the same without a set time: it polls keys and the cursor together once per frame.
        /// </remarks>
        private static readonly double delay =
            double.TryParse(Environment.GetEnvironmentVariable("OSU_FRAMEWORK_KEY_DELAY"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double ms) && ms >= 0
                ? Math.Min(ms, max_delay)
                : 0;

        public KeyboardHandler()
        {
            PendingInputs = new PendingInputQueue { Delay = TimeSpan.FromMilliseconds(delay) };
        }

        public override string Description => "Keyboard";

        public override bool IsActive => true;

        public override bool Initialize(GameHost host)
        {
            if (!base.Initialize(host))
                return false;

            if (!(host.Window is ISDLWindow window))
                return false;

            Enabled.BindValueChanged(e =>
            {
                if (e.NewValue)
                {
                    window.KeyDown += handleKeyDown;
                    window.KeyUp += handleKeyUp;
                }
                else
                {
                    window.KeyDown -= handleKeyDown;
                    window.KeyUp -= handleKeyUp;
                }
            }, true);

            return true;
        }

        private void enqueueInput(IInput input)
        {
            PendingInputs.Enqueue(input);
            FrameStatistics.Increment(StatisticsCounterType.KeyEvents);
            statistic_total_events.Value++;
        }

        private void handleKeyDown(TKKey key) => enqueueInput(new KeyboardKeyInput(key, true));

        private void handleKeyUp(TKKey key) => enqueueInput(new KeyboardKeyInput(key, false));
    }
}
