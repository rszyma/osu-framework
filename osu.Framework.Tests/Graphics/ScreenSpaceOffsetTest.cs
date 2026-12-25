// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using NUnit.Framework;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Dummy;
using osu.Framework.Platform;
using osuTK;
using Size = System.Drawing.Size;

namespace osu.Framework.Tests.Graphics
{
    public class ScreenSpaceOffsetTest
    {
        [Test]
        public void TestOffset()
        {
            var offset = new Vector2(12.25f, -7.75f);
            var vertex = new Vector2(300, 200);

            IRenderer renderer = new DummyRenderer();
            renderer.Initialise(new TestGraphicsSurface());
            renderer.BeginFrame(new Vector2(1000, 800));
            renderer.PushMaskingInfo(new MaskingInfo
            {
                ScreenSpaceAABB = new RectangleI(100, 100, 500, 500),
                MaskingRect = new RectangleF(0, 0, 250, 250),
                ToMaskingSpace = new Matrix3(0.5f, 0, 0, 0, 0.5f, 0, -50, -50, 1),
                BlendRange = 1,
            });

            var masking = renderer.CurrentMaskingInfo;
            var projection = renderer.ProjectionMatrix;
            var scissor = renderer.Scissor;
            var scissorOffset = renderer.ScissorOffset;

            renderer.PushScreenSpaceOffset(offset);

            Assert.That((project(vertex, renderer.ProjectionMatrix) - project(vertex + offset, projection)).Length, Is.LessThan(1e-5f));
            Assert.That(Vector2.Distance(Vector2Extensions.Transform(vertex, renderer.CurrentMaskingInfo.ToMaskingSpace),
                Vector2Extensions.Transform(vertex + offset, masking.ToMaskingSpace)), Is.LessThan(1e-3f));
            Assert.That(renderer.Scissor, Is.EqualTo(scissor));

            // masking of the moved content moves too, but is still limited by the outer one.
            var inner = masking;
            inner.ScreenSpaceAABB = new RectangleI(150, 100, 60, 60);
            renderer.PushMaskingInfo(inner);
            Assert.That(renderer.Scissor, Is.EqualTo(new RectangleI(162, 100, 60, 52)));
            renderer.PopMaskingInfo();

            renderer.PopScreenSpaceOffset();

            Assert.That(renderer.ProjectionMatrix, Is.EqualTo(projection));
            Assert.That(renderer.CurrentMaskingInfo, Is.EqualTo(masking));
            Assert.That(renderer.Scissor, Is.EqualTo(scissor));
            Assert.That(renderer.ScissorOffset, Is.EqualTo(scissorOffset));
        }

        private static Vector4 project(Vector2 vertex, Matrix4 projection) => Vector4.Transform(new Vector4(vertex.X, vertex.Y, 1, 1), projection);

        private class TestGraphicsSurface : IGraphicsSurface
        {
            public IntPtr WindowHandle => IntPtr.Zero;

            public GraphicsSurfaceType Type => GraphicsSurfaceType.Vulkan;

            public void Initialise()
            {
            }

            public Size GetDrawableSize() => new Size(1000, 800);
        }
    }
}
