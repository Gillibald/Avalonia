#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia.Harfbuzz;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    /// <summary>
    /// The system font provider picks the face for a character, and text is drawn with that very face.
    /// </summary>
    public class CharacterFallbackTests
    {
        private const string FallbackFamilyName = "Noto Sans Tamil";
        private const string TamilText = "\u0B85\u0B86\u0B87";

        [Theory]
        [InlineData("Inter")]
        [InlineData(FallbackFamilyName)]
        public void Text_Should_Be_Shaped_With_The_Face_Matched_For_The_Character(string familyName)
        {
            // The family's own match for the requested properties is a face without the character, so
            // looking the match up again by its family name loses it.
            Run(() =>
            {
                Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(FallbackFamilyName), out _));

                using var layout = new TextLayout("abc" + TamilText + "abc", new Typeface(familyName));

                var runs = GetRuns(layout);

                Assert.Equal(3, runs.Length);
                Assert.Equal(["Inter", "Noto Sans Tamil", "Inter"], runs.Select(x => x.GlyphRun.GlyphTypeface.FamilyName));
                Assert.All(runs.SelectMany(x => x.ShapedBuffer), x => Assert.NotEqual(0, x.GlyphIndex));
            });
        }

        [Fact]
        public void Text_Should_Keep_The_Matched_Face_After_A_Space()
        {
            Run(() =>
            {
                using var layout = new TextLayout(TamilText + " " + TamilText, new Typeface("Inter"));

                Assert.All(GetRuns(layout).SelectMany(x => x.ShapedBuffer), x => Assert.NotEqual(0, x.GlyphIndex));
            });
        }

        [Fact]
        public void Bold_Text_Should_Keep_The_Matched_Face_If_The_Bold_Face_Lacks_The_Character()
        {
            Run(() =>
            {
                using var layout = new TextLayout(TamilText, new Typeface("Inter", FontStyle.Normal, FontWeight.Bold));

                var run = Assert.Single(GetRuns(layout));

                Assert.Equal(FallbackFamilyName, run.GlyphRun.GlyphTypeface.FamilyName);
                Assert.Equal(FontSimulations.Bold, run.GlyphRun.GlyphTypeface.FontSimulations);
                Assert.All(run.ShapedBuffer, x => Assert.NotEqual(0, x.GlyphIndex));
            });
        }

        [Fact]
        public void A_Character_Match_Should_Not_Answer_For_Its_Family()
        {
            Run(() =>
            {
                using (new TextLayout(TamilText, new Typeface("Inter")))
                {
                }

                Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(FallbackFamilyName), out var glyphTypeface));
                Assert.Equal("Inter", glyphTypeface.FamilyName);
            });
        }

        private static ShapedTextRun[] GetRuns(TextLayout layout)
            => layout.TextLines.SelectMany(x => x.TextRuns).OfType<ShapedTextRun>().ToArray();

        private static void Run(Action test)
        {
            var directory = Directory.CreateTempSubdirectory("avalonia-fonts-").FullName;

            try
            {
                var provider = new TestProvider(
                    new SystemFontFace("Inter", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                        CopyAsset(directory, "Inter-Regular.ttf"), 0),
                    new SystemFontFace(FallbackFamilyName, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                        CopyAsset(directory, "NotoSansTamil-Regular.ttf"), 0));

                using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                           renderInterface: new PlatformRenderInterface(),
                           fontManagerImpl: provider,
                           textShaperImpl: new HarfBuzzTextShaper())))
                {
                    test();
                }
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        private static string CopyAsset(string directory, string name)
        {
            var path = Path.Combine(directory, name);

            using var source = typeof(CharacterFallbackTests).Assembly
                .GetManifestResourceStream("Avalonia.Skia.UnitTests.Assets." + name)!;
            using var target = File.Create(path);

            source.CopyTo(target);

            return path;
        }

        /// <summary>
        /// Answers every family with the main face and every character with the fallback face.
        /// </summary>
        private sealed class TestProvider(SystemFontFace main, SystemFontFace fallback)
            : IFontManagerImpl, ISystemFontProvider
        {
            public bool TryGetDefaultFontFace([NotNullWhen(true)] out SystemFontFace? face)
            {
                face = main;

                return true;
            }

            public IReadOnlyList<string> GetFontFamilyNames() => [main.FamilyName, fallback.FamilyName];

            public bool TryMatchFamily(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
                [NotNullWhen(true)] out SystemFontFace? match)
            {
                match = main;

                return true;
            }

            public bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
                string? familyName, CultureInfo? culture, CharacterPresentation presentation,
                [NotNullWhen(true)] out SystemFontFace? match)
            {
                match = fallback;

                return true;
            }

            public bool TryGetFamilyFaces(string familyName,
                [NotNullWhen(true)] out IReadOnlyList<SystemFontFace>? faces)
            {
                faces = [main];

                return true;
            }

            string IFontManagerImpl.GetDefaultFontFamilyName() => main.FamilyName;

            string[] IFontManagerImpl.GetInstalledFontFamilyNames(bool checkForUpdates)
                => [main.FamilyName, fallback.FamilyName];

            bool IFontManagerImpl.TryMatchCharacter(int codepoint, FontStyle fontStyle, FontWeight fontWeight,
                FontStretch fontStretch, string? familyName, CultureInfo? culture,
                [NotNullWhen(true)] out IPlatformTypeface? platformTypeface) => throw new NotSupportedException();

            bool IFontManagerImpl.TryCreateGlyphTypeface(string familyName, FontStyle style, FontWeight weight,
                FontStretch stretch, [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
                => throw new NotSupportedException();

            bool IFontManagerImpl.TryCreateGlyphTypeface(Stream stream, FontSimulations fontSimulations,
                [NotNullWhen(true)] out IPlatformTypeface? platformTypeface) => throw new NotSupportedException();

            bool IFontManagerImpl.TryGetFamilyTypefaces(string familyName,
                [NotNullWhen(true)] out IReadOnlyList<Typeface>? familyTypefaces) => throw new NotSupportedException();

            public void Dispose()
            {
            }
        }
    }
}
