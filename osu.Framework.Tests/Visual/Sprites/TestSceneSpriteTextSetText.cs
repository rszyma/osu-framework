// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using NUnit.Framework;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Testing;

namespace osu.Framework.Tests.Visual.Sprites
{
    public partial class TestSceneSpriteTextSetText : FrameworkTestScene
    {
        private SpriteText text = null!;

        [SetUpSteps]
        public void SetUpSteps()
        {
            AddStep("add text", () => Child = text = new SpriteText { Text = "1" });
        }

        [Test]
        public void TestTextChangesInPlace()
        {
            float widthOfOne = 0;
            float widthOfMany = 0;

            AddStep("set text from characters", () =>
            {
                widthOfOne = text.DrawWidth;
                text.SetText("WWW".AsSpan());
            });
            AddAssert("text is set", () => text.Text.ToString(), () => Is.EqualTo("WWW"));

            AddStep("set text of same length", () =>
            {
                widthOfMany = text.DrawWidth;
                text.SetText("iii".AsSpan());
            });
            AddAssert("text is set", () => text.Text.ToString(), () => Is.EqualTo("iii"));
            AddAssert("current is set", () => text.Current.Value, () => Is.EqualTo("iii"));
            AddAssert("width updated", () => text.DrawWidth, () => Is.Not.EqualTo(widthOfMany));

            AddStep("set shorter text", () => text.SetText("1".AsSpan()));
            AddAssert("text is set", () => text.Text.ToString(), () => Is.EqualTo("1"));
            AddAssert("width matches", () => text.DrawWidth, () => Is.EqualTo(widthOfOne));
        }

        [Test]
        public void TestTextPropertyAfterSetText()
        {
            string? reused = null;

            AddStep("set text from characters", () =>
            {
                text.SetText("123".AsSpan());
                reused = text.Text.ToString();
            });

            AddStep("set text property", () => text.Text = "456");
            AddAssert("text is set", () => text.Text.ToString(), () => Is.EqualTo("456"));

            AddStep("set text from characters", () => text.SetText("789".AsSpan()));
            AddAssert("text is set", () => text.Text.ToString(), () => Is.EqualTo("789"));
            AddAssert("string is reused", () => ReferenceEquals(text.Text.ToString(), reused));

            AddStep("set text property to same characters", () => text.Text = "789");
            AddStep("set text from characters", () => text.SetText("780".AsSpan()));
            AddAssert("text is set", () => text.Text.ToString(), () => Is.EqualTo("780"));
        }

        [Test]
        public void TestSetTextDoesNotAllocate()
        {
            long allocated = 0;

            // Loads the glyphs of all digits.
            AddStep("set text from characters", () =>
            {
                text.SetText("0123456789".AsSpan());
                _ = text.DrawWidth;
                text.SetText("1000".AsSpan());
            });
            AddStep("set text in each frame", () =>
            {
                Span<char> buffer = stackalloc char[4];
                long before = GC.GetAllocatedBytesForCurrentThread();

                for (int i = 1000; i < 2000; i++)
                {
                    i.TryFormat(buffer, out _);
                    text.SetText(buffer);
                    _ = text.DrawWidth;
                }

                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            });
            AddAssert("no allocations", () => allocated, () => Is.Zero);
        }
    }
}
