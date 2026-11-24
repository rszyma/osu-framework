// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Transforms;
using osu.Framework.Testing;

namespace osu.Framework.Tests.Visual.Drawables
{
    [HeadlessTest]
    public partial class TestSceneTransformPooling : FrameworkTestScene
    {
        private Box first = null!;
        private Box second = null!;

        [SetUpSteps]
        public void SetUpSteps()
        {
            AddStep("add boxes", () => Children = new Drawable[]
            {
                first = new Box { Size = new osuTK.Vector2(100) },
                second = new Box { Size = new osuTK.Vector2(100) },
            });
        }

        [Test]
        public void TestOldSequenceDoesNotAffectReusedTransform()
        {
            TransformSequence<Box> finished = null!;

            AddStep("fade out instantly", () => finished = first.FadeOut());
            AddStep("fade in other box", () => second.FadeOut().Then().FadeIn(10000));
            AddAssert("other box has its transform", () => second.Transforms.Count(), () => Is.EqualTo(1));

            AddStep("loop old sequence", () => finished.Loop());
            AddAssert("other box keeps its transform", () => second.Transforms.Count(), () => Is.EqualTo(1));
            AddAssert("other box still fades in", () => second.Transforms.Single().EndTime, () => Is.GreaterThan(second.Time.Current));

            AddStep("clear transforms of first box", () => first.ClearTransforms());
            AddAssert("other box keeps its transform", () => second.Transforms.Count(), () => Is.EqualTo(1));
        }

        [Test]
        public void TestOldSequenceContinuesAtItsEndTime()
        {
            double endTime = 0;

            AddStep("chain after instant transform", () =>
            {
                var sequence = first.Delay(-500).FadeOut(100);
                endTime = first.Time.Current - 400;
                sequence.Then().FadeIn(1000);
            });
            AddAssert("fade in starts after fade out", () => first.Transforms.Single().StartTime, () => Is.EqualTo(endTime).Within(0.1));
        }

        [Test]
        public void TestCompletionOfSequenceWithRecycledTransforms()
        {
            int completed = 0;

            AddStep("finish sequence instantly", () => first.FadeOut().Then().FadeIn().OnComplete(_ => completed++));
            AddAssert("completed once", () => completed, () => Is.EqualTo(1));

            AddStep("finish longer sequence", () => first.FadeOut(50).Then().FadeIn(50).OnComplete(_ => completed++));
            AddUntilStep("completed twice", () => completed, () => Is.EqualTo(2));
        }

        [Test]
        public void TestChainedTransformsOnlyAllocateSequence()
        {
            long allocated = 0;

            AddStep("warm up", () =>
            {
                for (int i = 0; i < 10; i++)
                    first.FadeOut().Then().FadeIn().ScaleTo(1).MoveTo(osuTK.Vector2.Zero);
            });

            AddStep("chain transforms", () =>
            {
                long before = GC.GetAllocatedBytesForCurrentThread();

                for (int i = 0; i < 100; i++)
                    first.FadeOut().Then().FadeIn().ScaleTo(1).MoveTo(osuTK.Vector2.Zero);

                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            });

            // Only the sequence which FadeOut returns and its list of transforms, for each chain.
            AddAssert("allocated at most one sequence per chain", () => allocated / 100, () => Is.LessThanOrEqualTo(256));
        }
    }
}
