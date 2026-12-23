using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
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
            var provider = new TwoFamilyFontProvider();

            using (Start(provider))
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
            var provider = new TwoFamilyFontProvider();

            using (Start(provider))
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
            var provider = new TwoFamilyFontProvider();

            using (Start(provider))
            {
                Assert.True(FontManager.Current.TryGetGlyphTypeface(
                    new Typeface("Inter Condensed", FontStyle.Normal, FontWeight.Bold), out var glyphTypeface));

                Assert.Equal("Noto Mono", glyphTypeface.FamilyName);
                Assert.Equal(("Inter Condensed", FontStyle.Normal, FontWeight.Bold, FontStretch.Normal),
                    Assert.Single(provider.FamilyRequests));
            }
        }

        [Fact]
        public void An_Unknown_Full_Name_Should_Be_Asked_Of_The_Platform_Once()
        {
            var provider = new TwoFamilyFontProvider();

            using (Start(provider))
            {
                Assert.True(FontManager.Current.SystemFonts.TryGetGlyphTypeface("Inter Bold", FontStyle.Normal,
                    FontWeight.Normal, FontStretch.Normal, out var first));
                Assert.True(FontManager.Current.SystemFonts.TryGetGlyphTypeface("Inter Bold", FontStyle.Normal,
                    FontWeight.Normal, FontStretch.Normal, out var second));

                Assert.Same(first, second);
                Assert.Single(provider.FamilyRequests, x => x.FamilyName == "Inter Bold");
            }
        }

        [Win32Theory("Requires Windows fonts")]
        [InlineData("Arial Bold", "Arial", FontStyle.Normal, 700)]
        [InlineData("Arial Bold Italic", "Arial", FontStyle.Italic, 700)]
        [InlineData("Segoe UI Light", "Segoe UI", FontStyle.Normal, 300)]
        public void Style_Words_Should_Select_An_Installed_Face(string requestedName, string familyName,
            FontStyle style, int weight)
        {
            using (Start(new SkiaFontProvider()))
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

        private static IDisposable Start(ISystemFontProvider provider) =>
            TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), systemFontProvider: provider));

        /// <summary>
        /// Font provider with the family Inter, which has a regular and a bold face, and the family
        /// Inter Condensed, a single face with the glyphs of Noto Mono to tell the families apart.
        /// </summary>
        private sealed class TwoFamilyFontProvider : ISystemFontProvider
        {
            public List<(string FamilyName, FontStyle Style, FontWeight Weight, FontStretch Stretch)> FamilyRequests
            {
                get;
            } = new();

            public bool TryGetDefaultFontFace([NotNullWhen(true)] out SystemFontFace? face)
            {
                face = new AssetFontFace("Inter", FontWeight.Normal, "Inter-Regular.ttf");

                return true;
            }

            public IReadOnlyList<string> GetFontFamilyNames() => new[] { "Inter", "Inter Condensed" };

            public bool TryMatchFamily(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
                [NotNullWhen(true)] out SystemFontFace? match)
            {
                FamilyRequests.Add((familyName, style, weight, stretch));

                match = familyName switch
                {
                    "Inter" when weight >= FontWeight.SemiBold =>
                        new AssetFontFace("Inter", FontWeight.Bold, "Inter-Bold.ttf"),
                    "Inter" => new AssetFontFace("Inter", FontWeight.Normal, "Inter-Regular.ttf"),
                    "Inter Condensed" => new AssetFontFace("Inter Condensed", FontWeight.Normal, "NotoMono-Regular.ttf"),
                    _ => null
                };

                return match is not null;
            }

            public bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
                string? familyName, CultureInfo? culture, CharacterPresentation presentation,
                [NotNullWhen(true)] out SystemFontFace? match)
            {
                match = null;

                return false;
            }

            public bool TryGetFamilyFaces(string familyName, [NotNullWhen(true)] out IReadOnlyList<SystemFontFace>? faces)
            {
                faces = null;

                return false;
            }

            public void Dispose()
            {
            }
        }

        private sealed class AssetFontFace(string familyName, FontWeight weight, string file)
            : SystemFontFace(familyName, FontStyle.Normal, weight, FontStretch.Normal)
        {
            internal override object Source => file;

            internal override bool TryOpenFontMemoryCore([NotNullWhen(true)] out IFontMemory? fontMemory)
            {
                using var stream = new StandardAssetLoader().Open(
                    new Uri($"resm:Avalonia.Skia.UnitTests.Assets.{file}?assembly=Avalonia.Skia.UnitTests"));

                fontMemory = SfntFace.TryLoad(stream, out var face) ? face : null;

                return fontMemory is not null;
            }
        }
    }
}
