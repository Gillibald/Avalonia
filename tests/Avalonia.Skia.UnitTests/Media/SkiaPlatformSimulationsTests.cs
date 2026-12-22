#nullable enable

using System;
using System.Collections.Generic;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.UnitTests;
using SkiaSharp;
using Xunit;
using static Avalonia.Media.Fonts.Tables.OS2Table;

namespace Avalonia.Skia.UnitTests.Media
{
    public class SkiaPlatformSimulationsTests
    {
        private const FontSelectionFlags Regular = FontSelectionFlags.REGULAR;

        [Fact]
        public void Should_Report_A_Platform_Bold_For_A_Static_Regular_Face_Reported_Bold()
        {
            Assert.Equal(FontSimulations.Bold, SkiaPlatformSimulations.GetPlatformSimulations(700, SKFontStyleSlant.Upright,
                400, Regular, isVariable: false, hasSlantAxis: false));
        }

        [Fact]
        public void Should_Report_A_Platform_Oblique_For_A_Static_Upright_Face_Reported_Slanted()
        {
            Assert.Equal(FontSimulations.Oblique, SkiaPlatformSimulations.GetPlatformSimulations(400,
                SKFontStyleSlant.Oblique, 400, Regular, isVariable: false, hasSlantAxis: false));
        }

        [Theory]
        [InlineData(700, 700, (int)FontSelectionFlags.BOLD)]
        [InlineData(700, 7, (int)FontSelectionFlags.REGULAR)]
        [InlineData(600, 600, (int)FontSelectionFlags.REGULAR)]
        public void Should_Not_Report_A_Platform_Bold_For_A_Static_Face_Designed_Bold(int reportedWeight,
            int weightClass, int fsSelection)
        {
            Assert.Equal(FontSimulations.None, SkiaPlatformSimulations.GetPlatformSimulations(reportedWeight,
                SKFontStyleSlant.Upright, weightClass, (FontSelectionFlags)fsSelection, isVariable: false, hasSlantAxis: false));
        }

        [Theory]
        [InlineData(SKFontStyleSlant.Italic, (int)FontSelectionFlags.ITALIC)]
        [InlineData(SKFontStyleSlant.Oblique, (int)FontSelectionFlags.OBLIQUE)]
        public void Should_Not_Report_A_Platform_Oblique_For_A_Static_Face_Designed_Slanted(SKFontStyleSlant slant,
            int fsSelection)
        {
            Assert.Equal(FontSimulations.None, SkiaPlatformSimulations.GetPlatformSimulations(400, slant, 400, (FontSelectionFlags)fsSelection,
                isVariable: false, hasSlantAxis: false));
        }

        [Theory]
        [InlineData(600)]
        [InlineData(700)]
        [InlineData(900)]
        public void Should_Not_Report_A_Platform_Bold_For_A_Variable_Face_Instance(int reportedWeight)
        {
            // The OS/2 table of a variable font describes its default instance only.
            Assert.Equal(FontSimulations.None, SkiaPlatformSimulations.GetPlatformSimulations(reportedWeight,
                SKFontStyleSlant.Upright, 400, Regular, isVariable: true, hasSlantAxis: false));
        }

        [Fact]
        public void Should_Report_A_Platform_Oblique_For_A_Variable_Face_Without_A_Slant_Axis()
        {
            Assert.Equal(FontSimulations.Oblique, SkiaPlatformSimulations.GetPlatformSimulations(700,
                SKFontStyleSlant.Oblique, 400, Regular, isVariable: true, hasSlantAxis: false));
        }

        [Theory]
        [InlineData(SKFontStyleSlant.Italic)]
        [InlineData(SKFontStyleSlant.Oblique)]
        public void Should_Not_Report_A_Platform_Oblique_For_A_Variable_Face_With_A_Slant_Axis(
            SKFontStyleSlant slant)
        {
            Assert.Equal(FontSimulations.None, SkiaPlatformSimulations.GetPlatformSimulations(400, slant, 400, Regular,
                isVariable: true, hasSlantAxis: true));
        }

        [Theory]
        [InlineData(FontSimulations.Bold, (int)SKFontStyleWeight.Normal)]
        [InlineData(FontSimulations.Oblique, (int)SKFontStyleWeight.Bold)]
        [InlineData(FontSimulations.Bold | FontSimulations.Oblique, (int)SKFontStyleWeight.Normal)]
        public void Should_Request_The_Designed_Face_Of_A_Typeface_The_Platform_Simulated(
            FontSimulations platformSimulations, int expectedWeight)
        {
            using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
            {
                using var matched = LoadTypeface(ArefBoldUri);

                Assert.True(SkiaPlatformSimulations.TryGetDesignedFaceStyle(matched, platformSimulations,
                    out var designedStyle));

                // A weight the platform did not simulate is the face's own and is requested again.
                Assert.Equal(expectedWeight, designedStyle.Weight);
                Assert.Equal(SKFontStyleSlant.Upright, designedStyle.Slant);
                Assert.Equal(matched.FontWidth, designedStyle.Width);
            }
        }

        [Fact]
        public void Should_Not_Request_Another_Face_For_A_Typeface_The_Platform_Did_Not_Simulate()
        {
            using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
            {
                using var matched = LoadTypeface(ArefBoldUri);

                Assert.False(SkiaPlatformSimulations.TryGetDesignedFaceStyle(matched, FontSimulations.None, out _));
            }
        }

        private const string ArefBoldUri =
            "resm:Avalonia.Skia.UnitTests.Fonts.ArefRuqaaInk-Bold.Subset.ttf?assembly=Avalonia.Skia.UnitTests";

        private static SKTypeface LoadTypeface(string uri)
        {
            var assetLoader = AvaloniaLocator.Current.GetRequiredService<IAssetLoader>();

            using var stream = assetLoader.Open(new Uri(uri, UriKind.Absolute));
            using var data = SKData.Create(stream);

            return SKTypeface.FromData(data) ??
                   throw new InvalidOperationException($"Could not load the test font {uri}.");
        }
    }
}
