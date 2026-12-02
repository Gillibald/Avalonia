using System.Collections.Generic;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.UnitTests;
using Moq;
using Xunit;

namespace Avalonia.Base.UnitTests.Media;

public class CompositingFallbackWarningTests : ScopedTestBase
{
    private static readonly IBrush s_mask = new ImmutableSolidColorBrush(Colors.White);
    private static readonly Rect s_bounds = new(0, 0, 10, 10);

    [Fact]
    public void Luminance_Mask_Fallback_Warns_Once_Per_Render_Interface()
    {
        var warnings = new List<string>();
        using var sink = TestLogSink.Start((level, _, _, message, _) =>
        {
            if (level == LogEventLevel.Warning)
                warnings.Add(message);
        });

        using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
        {
            PushLuminanceMaskOnBackendWithoutSupport();
            PushLuminanceMaskOnBackendWithoutSupport();
        }

        Assert.Single(warnings);

        // A new application brings a new render interface, which has not been warned about yet.
        using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
            PushLuminanceMaskOnBackendWithoutSupport();

        Assert.Equal(2, warnings.Count);
    }

    [Fact]
    public void Recorded_Luminance_Mask_Fallback_Warns_Once_Per_Render_Interface()
    {
        var warnings = new List<string>();
        using var sink = TestLogSink.Start((level, _, _, message, _) =>
        {
            if (level == LogEventLevel.Warning)
                warnings.Add(message);
        });

        using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
        {
            using var recording = DrawingRecording.Create(ctx =>
            {
                using (ctx.PushOpacityMask(s_mask, s_bounds, MaskType.Luminance))
                    ctx.DrawRectangle(Brushes.Red, null, s_bounds);
            });

            ReplayOnBackendWithoutSupport(recording);
            ReplayOnBackendWithoutSupport(recording);
        }

        Assert.Single(warnings);
    }

    [Fact]
    public void Layer_Blend_Mode_Fallback_Warns_Once_Per_Render_Interface()
    {
        var warnings = new List<string>();
        using var sink = TestLogSink.Start((level, _, _, message, _) =>
        {
            if (level == LogEventLevel.Warning)
                warnings.Add(message);
        });

        using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
        {
            PushBlendLayerOnBackendWithoutSupport();
            PushBlendLayerOnBackendWithoutSupport();
        }

        Assert.Single(warnings);

        using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
            PushBlendLayerOnBackendWithoutSupport();

        Assert.Equal(2, warnings.Count);
    }

    [Fact]
    public void Recorded_Layer_Blend_Mode_Fallback_Warns_Once_Per_Render_Interface()
    {
        var warnings = new List<string>();
        using var sink = TestLogSink.Start((level, _, _, message, _) =>
        {
            if (level == LogEventLevel.Warning)
                warnings.Add(message);
        });

        using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
        {
            using var recording = DrawingRecording.Create(ctx =>
            {
                using (ctx.PushLayer(new LayerOptions { BlendMode = BitmapBlendingMode.Multiply }))
                    ctx.DrawRectangle(Brushes.Red, null, s_bounds);
            });

            ReplayOnBackendWithoutSupport(recording);
            ReplayOnBackendWithoutSupport(recording);
        }

        Assert.Single(warnings);
    }

    [Fact]
    public void DrawingGroup_Warns_Once_When_A_Layer_Loses_Its_Blend_Mode()
    {
        var warnings = new List<string>();
        using var sink = TestLogSink.Start((level, _, _, message, _) =>
        {
            if (level == LogEventLevel.Warning)
                warnings.Add(message);
        });

        using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
        {
            var group = new DrawingGroup();
            using (var ctx = group.Open())
            {
                for (var i = 0; i < 2; i++)
                {
                    using (ctx.PushLayer(new LayerOptions { BlendMode = BitmapBlendingMode.Multiply }))
                        ctx.DrawRectangle(Brushes.Red, null, s_bounds);
                }
            }
        }

        Assert.Single(warnings);
    }

    [Fact]
    public void DrawingGroup_Keeps_A_Layer_With_Only_Opacity_Without_A_Warning()
    {
        var warnings = new List<string>();
        using var sink = TestLogSink.Start((level, _, _, message, _) =>
        {
            if (level == LogEventLevel.Warning)
                warnings.Add(message);
        });

        using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
        {
            var group = new DrawingGroup();
            using (var ctx = group.Open())
            {
                using (ctx.PushLayer(new LayerOptions { Opacity = 0.5 }))
                    ctx.DrawRectangle(Brushes.Red, null, s_bounds);
            }

            var child = Assert.IsType<DrawingGroup>(Assert.Single(group.Children));
            Assert.Equal(0.5, child.Opacity);
        }

        Assert.Empty(warnings);
    }

    private static void PushBlendLayerOnBackendWithoutSupport()
    {
        using var context = new PlatformDrawingContext(CreateBackendWithoutSupport(), false);
        using (context.PushLayer(new LayerOptions { BlendMode = BitmapBlendingMode.Multiply }))
            context.DrawRectangle(Brushes.Red, null, s_bounds);
    }

    private static void PushLuminanceMaskOnBackendWithoutSupport()
    {
        using var context = new PlatformDrawingContext(CreateBackendWithoutSupport(), false);
        using (context.PushOpacityMask(s_mask, s_bounds, MaskType.Luminance))
            context.DrawRectangle(Brushes.Red, null, s_bounds);
    }

    private static void ReplayOnBackendWithoutSupport(DrawingRecording recording)
    {
        using var context = new PlatformDrawingContext(CreateBackendWithoutSupport(), false);
        context.DrawRecording(recording);
    }

    private static IDrawingContextImpl CreateBackendWithoutSupport()
    {
        var impl = new Mock<IDrawingContextImpl>();
        impl.Setup(x => x.Transform).Returns(Matrix.Identity);
        return impl.Object;
    }
}
