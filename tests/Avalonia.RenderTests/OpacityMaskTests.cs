using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using System;
using System.Collections.Generic;
using System.Text;
using Xunit;
using System.Threading.Tasks;

namespace Avalonia.Skia.RenderTests
{
    public class OpacityMaskTests : TestBase
    {
        public OpacityMaskTests()
            : base("OpacityMask")
        {
        }

        [Fact]
        public async Task Opacity_Mask_Masks_Element()
        {
            var target = new Canvas
            {
                OpacityMask = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.FromUInt32(0xffffffff), 0),
                        new GradientStop(Color.FromUInt32(0x00ffffff), 1)
                    }
                },
                Width = 76,
                Height = 76,
                Background = Brushes.Transparent,
                Children =
                {
                    new Path
                    {
                        Width = 32,
                        Height = 40,
                        [Canvas.LeftProperty] = 23,
                        [Canvas.TopProperty] = 18,
                        Stretch = Stretch.Fill,
                        Fill = Brushes.Red,
                        Data = StreamGeometry.Parse("F1 M 27,18L 23,26L 33,30L 24,38L 33,46L 23,50L 27,58L 45,58L 55,38L 45,18L 27,18 Z")
                    }
                }
            };

            await RenderToFile(target);
            CompareImages();
        }

        [Fact]
        public async Task RenderTransform_Applies_To_Opacity_Mask()
        {
            var target = new Canvas
            {
                OpacityMask = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.FromUInt32(0xffffffff), 0),
                        new GradientStop(Color.FromUInt32(0x00ffffff), 1)
                    }
                },
                RenderTransform = new RotateTransform(90),
                Width = 76,
                Height = 76,
                Background = Brushes.Transparent,
                Children =
                {
                    new Path
                    {
                        Width = 32,
                        Height = 40,
                        [Canvas.LeftProperty] = 23,
                        [Canvas.TopProperty] = 18,
                        Stretch = Stretch.Fill,
                        Fill = Brushes.Red,
                        Data = StreamGeometry.Parse("F1 M 27,18L 23,26L 33,30L 24,38L 33,46L 23,50L 27,58L 45,58L 55,38L 45,18L 27,18 Z")
                    }
                }
            };

            await RenderToFile(target);
            CompareImages();
        }

        [Fact]
        public async Task Nested_Opacity_Masks_Are_Combined()
        {
            var target = new Canvas
            {
                // Fades out from left to right.
                OpacityMask = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.FromUInt32(0xffffffff), 0),
                        new GradientStop(Color.FromUInt32(0x00ffffff), 1)
                    }
                },
                Width = 120,
                Height = 120,
                Background = Brushes.Transparent,
                Children =
                {
                    new Border
                    {
                        // Fades out from top to bottom, on top of the parent's mask.
                        OpacityMask = new LinearGradientBrush
                        {
                            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                            GradientStops =
                            {
                                new GradientStop(Color.FromUInt32(0xffffffff), 0),
                                new GradientStop(Color.FromUInt32(0x00ffffff), 1)
                            }
                        },
                        Width = 80,
                        Height = 50,
                        [Canvas.LeftProperty] = 20,
                        [Canvas.TopProperty] = 10,
                        Background = Brushes.Red,
                        Child = new Border
                        {
                            // Hides the left half of its content, on top of both ancestor masks.
                            OpacityMask = new LinearGradientBrush
                            {
                                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                                GradientStops =
                                {
                                    new GradientStop(Color.FromUInt32(0x00ffffff), 0.5),
                                    new GradientStop(Color.FromUInt32(0xffffffff), 0.5)
                                }
                            },
                            Margin = new Thickness(10),
                            Background = Brushes.Blue
                        }
                    },
                    new Border
                    {
                        // Drawn after the nested masks are popped: only the parent's mask applies.
                        Width = 80,
                        Height = 40,
                        [Canvas.LeftProperty] = 20,
                        [Canvas.TopProperty] = 70,
                        Background = Brushes.Green
                    }
                }
            };

            await RenderToFile(target);
            CompareImages();
        }

        [Fact]
        public async Task PushOpacityMask_Luminance_Differs_From_Alpha()
        {
            // A red square masked by a horizontal black-to-white gradient.
            // Alpha mode: mask alpha is constant 1, so the red passes through unchanged.
            // Luminance mode: mask RGB→alpha goes from black (0) to white (1), so the
            // result fades from transparent on the left to opaque red on the right.
            var mask = new ImmutableLinearGradientBrush(
                new[]
                {
                    new ImmutableGradientStop(0, Colors.Black),
                    new ImmutableGradientStop(1, Colors.White)
                },
                startPoint: new RelativePoint(0, 0.5, RelativeUnit.Relative),
                endPoint: new RelativePoint(1, 0.5, RelativeUnit.Relative));

            var target = new DelegateRenderer((control, context) =>
            {
                // White background so the difference is visible.
                context.FillRectangle(Brushes.White, new Rect(0, 0, 200, 100));

                using (context.PushOpacityMask(mask, new Rect(10, 10, 80, 80), MaskType.Luminance))
                    context.FillRectangle(Brushes.Red, new Rect(10, 10, 80, 80));

                using (context.PushOpacityMask(mask, new Rect(110, 10, 80, 80), MaskType.Alpha))
                    context.FillRectangle(Brushes.Red, new Rect(110, 10, 80, 80));
            })
            {
                Width = 200, Height = 100
            };

            await RenderToFile(target);
            CompareImages(skipImmediate: true);
        }

        private sealed class DelegateRenderer : Control
        {
            private readonly Action<DelegateRenderer, DrawingContext> _render;

            public DelegateRenderer(Action<DelegateRenderer, DrawingContext> render) => _render = render;

            public override void Render(DrawingContext context) => _render(this, context);
        }
    }
}
