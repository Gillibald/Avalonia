using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    public class FamilyNameStyleWordTests
    {
        [Fact]
        public void Style_Words_In_The_Requested_Name_Should_Select_The_Face()
        {
            var fontManager = new TwoFamilyFontManagerImpl();

            using (Start(fontManager))
            {
                Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("Inter Bold"), out var glyphTypeface));

                Assert.Equal("Inter", glyphTypeface.FamilyName);
                Assert.Equal(FontWeight.Bold, glyphTypeface.Weight);
                Assert.Equal(FontSimulations.None, glyphTypeface.FontSimulations);
            }
        }

        [Fact]
        public void Style_Words_In_The_Requested_Name_Should_Be_Simulated_When_The_Family_Lacks_The_Face()
        {
            var fontManager = new TwoFamilyFontManagerImpl();

            using (Start(fontManager))
            {
                Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("Inter Bold Italic"),
                    out var glyphTypeface));

                Assert.Equal(FontWeight.Bold, glyphTypeface.Weight);
                Assert.Equal(FontSimulations.Oblique, glyphTypeface.FontSimulations);
            }
        }

        [Fact]
        public void A_Family_Whose_Name_Contains_A_Style_Word_Should_Be_Matched_By_Its_Full_Name()
        {
            var fontManager = new TwoFamilyFontManagerImpl();

            using (Start(fontManager))
            {
                Assert.True(FontManager.Current.TryGetGlyphTypeface(
                    new Typeface("Inter Condensed", FontStyle.Normal, FontWeight.Bold), out var glyphTypeface));

                Assert.Equal("Noto Mono", glyphTypeface.FamilyName);
                Assert.Equal(("Inter Condensed", FontStyle.Normal, FontWeight.Bold, FontStretch.Normal),
                    Assert.Single(fontManager.FamilyRequests));
            }
        }

        [Fact]
        public void An_Unknown_Full_Name_Should_Be_Asked_Of_The_Platform_Once()
        {
            var fontManager = new TwoFamilyFontManagerImpl();

            using (Start(fontManager))
            {
                Assert.True(FontManager.Current.SystemFonts.TryGetGlyphTypeface("Inter Bold", FontStyle.Normal,
                    FontWeight.Normal, FontStretch.Normal, out var first));
                Assert.True(FontManager.Current.SystemFonts.TryGetGlyphTypeface("Inter Bold", FontStyle.Normal,
                    FontWeight.Normal, FontStretch.Normal, out var second));

                Assert.Same(first, second);
                Assert.Single(fontManager.FamilyRequests, x => x.FamilyName == "Inter Bold");
            }
        }

        [Win32Theory("Requires Windows fonts")]
        [InlineData("Arial Bold", "Arial", FontStyle.Normal, 700)]
        [InlineData("Arial Bold Italic", "Arial", FontStyle.Italic, 700)]
        [InlineData("Segoe UI Light", "Segoe UI", FontStyle.Normal, 300)]
        public void Style_Words_Should_Select_An_Installed_Face(string requestedName, string familyName,
            FontStyle style, int weight)
        {
            using (Start(new FontManagerImpl()))
            {
                Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(requestedName), out var glyphTypeface));

                Assert.Equal(familyName, glyphTypeface.TypographicFamilyName is { Length: > 0 } name ?
                    name :
                    glyphTypeface.FamilyName);
                Assert.Equal(style, glyphTypeface.Style);
                Assert.Equal((FontWeight)weight, glyphTypeface.Weight);
                Assert.Equal(FontSimulations.None, glyphTypeface.FontSimulations);
            }
        }

        private static IDisposable Start(IFontManagerImpl fontManager) =>
            UnitTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), fontManagerImpl: fontManager));

        /// <summary>
        /// Font manager with the family Inter, which has a regular and a bold face, and the family
        /// Inter Condensed, a single face with the glyphs of Noto Mono to tell the families apart.
        /// </summary>
        private sealed class TwoFamilyFontManagerImpl : IFontManagerImpl
        {
            private readonly IFontManagerImpl _inner = new FontManagerImpl();

            public List<(string FamilyName, FontStyle Style, FontWeight Weight, FontStretch Stretch)> FamilyRequests
            {
                get;
            } = new();

            public string GetDefaultFontFamilyName() => "Inter";

            public string[] GetInstalledFontFamilyNames(bool checkForUpdates = false) =>
                new[] { "Inter", "Inter Condensed" };

            public bool TryCreateGlyphTypeface(string familyName, FontStyle style, FontWeight weight,
                FontStretch stretch, [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
            {
                FamilyRequests.Add((familyName, style, weight, stretch));

                var file = familyName switch
                {
                    "Inter" => weight >= FontWeight.SemiBold ? "Inter-Bold.ttf" : "Inter-Regular.ttf",
                    "Inter Condensed" => "NotoMono-Regular.ttf",
                    _ => null
                };

                if (file is null)
                {
                    platformTypeface = null;

                    return false;
                }

                using var stream = new StandardAssetLoader().Open(
                    new Uri($"resm:Avalonia.Skia.UnitTests.Assets.{file}?assembly=Avalonia.Skia.UnitTests"));

                return _inner.TryCreateGlyphTypeface(stream, FontSimulations.None, out platformTypeface);
            }

            public bool TryCreateGlyphTypeface(Stream stream, FontSimulations fontSimulations,
                [NotNullWhen(true)] out IPlatformTypeface? platformTypeface) =>
                _inner.TryCreateGlyphTypeface(stream, fontSimulations, out platformTypeface);

            public bool TryMatchCharacter(int codepoint, FontStyle fontStyle, FontWeight fontWeight,
                FontStretch fontStretch, string? familyName, CultureInfo? culture,
                [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
            {
                platformTypeface = null;

                return false;
            }

            public bool TryGetFamilyTypefaces(string familyName, [NotNullWhen(true)] out IReadOnlyList<Typeface>? familyTypefaces)
            {
                familyTypefaces = null;

                return false;
            }
        }
    }
}
