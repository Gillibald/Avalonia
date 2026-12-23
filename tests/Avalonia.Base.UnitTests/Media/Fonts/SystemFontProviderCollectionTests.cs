#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Media.TextFormatting.Unicode;
using Avalonia.Platform;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Base.UnitTests.Media.Fonts
{
    public class SystemFontProviderCollectionTests
    {
        private const string InterFontUri =
            "resm:Avalonia.Base.UnitTests.Assets.Inter-Regular.ttf?assembly=Avalonia.Base.UnitTests";

        private const string BlankFontUri =
            "resm:Avalonia.Base.UnitTests.Assets.AdobeBlank2VF.ttf?assembly=Avalonia.Base.UnitTests";

        [Fact]
        public void Should_Load_A_Described_Face()
        {
            Run([("Family", FontStyle.Normal, FontWeight.Normal)], (collection, _) =>
            {
                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, out var glyphTypeface));

                Assert.Equal("Inter", glyphTypeface.FamilyName);
                Assert.Equal(FontSimulations.None, glyphTypeface.FontSimulations);
            });
        }

        [Theory]
        [InlineData("a", CharacterPresentation.Default)]
        [InlineData("1", CharacterPresentation.Default)]
        [InlineData("\u231A", CharacterPresentation.Emoji)]
        [InlineData("\u231A\uFE0E", CharacterPresentation.Text)]
        [InlineData("\u2600", CharacterPresentation.Text)]
        [InlineData("\u2600\uFE0F", CharacterPresentation.Emoji)]
        public void Should_Ask_For_The_Presentation_Of_The_Text(string cluster, CharacterPresentation expected)
        {
            Run([("Family", FontStyle.Normal, FontWeight.Normal)], (collection, provider) =>
            {
                ((FontCollectionBase)collection).TryMatchCharacter(cluster[0], FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, null, CultureInfo.InvariantCulture, Script.Unknown,
                    FontFallbackScriptHints.HasEmojiPresentation(cluster), out _, out _);

                Assert.Equal(expected, provider.LastPresentation);
            });
        }

        [Fact]
        public void Simulated_Bold_Should_Be_One_Face_That_Reports_Bold()
        {
            Run([("Family", FontStyle.Normal, FontWeight.Normal)], (collection, _) =>
            {
                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, FontWeight.SemiBold,
                    FontStretch.Normal, out var semiBold));
                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, FontWeight.Black,
                    FontStretch.Normal, out var black));

                Assert.Equal(FontSimulations.Bold, semiBold.FontSimulations);
                Assert.Equal(FontWeight.Bold, semiBold.Weight);
                Assert.Same(semiBold, black);
            });
        }

        [Fact]
        public void Simulated_Bold_Should_Not_Report_Less_Than_The_Design()
        {
            Run([("Family", FontStyle.Normal, FontWeight.Black)], (collection, _) =>
            {
                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, FontWeight.ExtraBlack,
                    FontStretch.Normal, out var glyphTypeface));

                Assert.Equal(FontSimulations.Bold, glyphTypeface.FontSimulations);
                Assert.Equal(FontWeight.Black, glyphTypeface.Weight);
            });
        }

        [Fact]
        public void Should_Share_The_Font_Data_Between_A_Face_And_Its_Simulated_Variant()
        {
            Run([("Family", FontStyle.Normal, FontWeight.Normal)], (collection, _) =>
            {
                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, out var regular));
                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Italic, FontWeight.Bold,
                    FontStretch.Normal, out var boldItalic));

                Assert.Equal(FontSimulations.Bold | FontSimulations.Oblique, boldItalic.FontSimulations);
                Assert.Equal(FontWeight.Bold, boldItalic.Weight);
                Assert.Equal(FontStyle.Italic, boldItalic.Style);

                Assert.True(((SfntFace)regular.FontMemory).TryGetFontFileData(out var first, out var _));
                Assert.True(((SfntFace)boldItalic.FontMemory).TryGetFontFileData(out var second, out var _));
                Assert.True(first.Span == second.Span);
            });
        }

        [Fact]
        public void Should_Not_Simulate_A_Design_The_Font_File_Does_Not_Declare()
        {
            // Inter Regular stands in for a font such as Cooper Black, whose tables say regular.
            Run([("Family", FontStyle.Oblique, FontWeight.Bold)], (collection, _) =>
            {
                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Italic, FontWeight.SemiBold,
                    FontStretch.Normal, out var glyphTypeface));

                Assert.Equal(FontSimulations.None, glyphTypeface.FontSimulations);
                Assert.Equal(FontWeight.Bold, glyphTypeface.Weight);
                Assert.Equal(FontStyle.Oblique, glyphTypeface.Style);
            });
        }

        [Theory]
        [InlineData(FontStretch.Normal, FontStretch.Condensed)]
        [InlineData(FontStretch.Expanded, FontStretch.Expanded)]
        public void A_Condensed_Family_Should_Only_Change_Its_Width_On_Request(FontStretch requested, FontStretch expected)
        {
            RunFiles(1, files =>
            {
                using (var source = SfntFaceTestHelper.OpenAsset(BlankFontUri))
                using (var target = File.Create(files[0]))
                {
                    source.CopyTo(target);
                }

                return [new SystemFontFace("Family", FontStyle.Normal, FontWeight.Normal, FontStretch.Condensed, files[0], 0,
                    variationSettings: new FontVariationSettings([new FontVariation(OpenTypeTag.Parse("wdth"), 75)]))];
            }, (collection, _) =>
            {
                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, FontWeight.Normal, requested,
                    out var glyphTypeface));

                Assert.Equal(expected, glyphTypeface.Stretch);
            });
        }

        [Fact]
        public void Should_Ask_For_An_Unknown_Family_Once()
        {
            Run([("Family", FontStyle.Normal, FontWeight.Normal)], (collection, provider) =>
            {
                for (var i = 0; i < 2; i++)
                {
                    Assert.False(collection.TryGetGlyphTypeface("Unknown", FontStyle.Normal, FontWeight.Normal,
                        FontStretch.Normal, out _));
                }

                Assert.Equal(1, provider.MatchCount);
            });
        }

        [Fact]
        public void Should_Simulate_The_Styles_A_Character_Fallback_Lacks()
        {
            Run([("Family", FontStyle.Normal, FontWeight.Normal)], (collection, _) =>
            {
                Assert.True(collection.TryMatchCharacter('A', FontStyle.Italic, FontWeight.Bold, FontStretch.Normal,
                    null, null, out var match));
                Assert.True(collection.TryGetGlyphTypeface(match.FontFamily.Name, match.Style, match.Weight,
                    match.Stretch, out var glyphTypeface));

                Assert.Equal(FontSimulations.Bold | FontSimulations.Oblique, glyphTypeface.FontSimulations);
            });
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Faces_That_Report_The_Same_Properties_Should_Not_Replace_Each_Other(bool lightFirst)
        {
            // Both faces say they are regular, as two faces of a family do whose files declare one weight.
            RunFiles(2, files =>
            [
                new SystemFontFace("Family", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[0], 0),
                new SystemFontFace("Family", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[1], 0),
            ], (collection, provider) =>
            {
                provider.Match = (_, weight) => weight < FontWeight.Normal ? 0 : 1;

                GlyphTypeface Get(FontWeight weight)
                {
                    Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, weight, FontStretch.Normal,
                        out var glyphTypeface));

                    return glyphTypeface;
                }

                var first = Get(lightFirst ? FontWeight.Light : FontWeight.Normal);
                var second = Get(lightFirst ? FontWeight.Normal : FontWeight.Light);
                var (light, normal) = lightFirst ? (first, second) : (second, first);

                Assert.NotSame(light, normal);
                Assert.Same(light, Get(FontWeight.Light));
                Assert.Same(normal, Get(FontWeight.Normal));

                // The variants come from the face the provider matches, not from one that looks alike.
                Assert.False(ShareFontData(light.FontMemory, Get(FontWeight.Bold).FontMemory));
                Assert.True(ShareFontData(normal.FontMemory, Get(FontWeight.Bold).FontMemory));
            });
        }

        [Fact]
        public void A_Face_Matched_For_Several_Requests_Should_Be_Loaded_Once()
        {
            Run([("Family", FontStyle.Normal, FontWeight.Normal)], (collection, provider) =>
            {
                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, FontWeight.Light,
                    FontStretch.Normal, out var light));
                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, out var normal));

                Assert.Same(light, normal);

                var matchCount = provider.MatchCount;

                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, out _));
                Assert.Equal(matchCount, provider.MatchCount);
            });
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_Character_Should_Be_Matched_By_The_Provider_Whatever_Is_Loaded(bool load)
        {
            Run([("Matched", FontStyle.Normal, FontWeight.Normal), ("Loaded", FontStyle.Normal, FontWeight.Normal)],
                (collection, _) =>
                {
                    if (load)
                    {
                        Assert.True(collection.TryGetGlyphTypeface("Loaded", FontStyle.Normal, FontWeight.Normal,
                            FontStretch.Normal, out var _));
                    }

                    Assert.True(collection.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal,
                        FontStretch.Normal, null, null, out var match));

                    Assert.Equal("Matched", match.FontFamily.Name);
                });
        }

        [Fact]
        public void A_Character_Match_Should_Not_Answer_For_Its_Family()
        {
            RunFiles(2, files =>
            [
                new SystemFontFace("Inter", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[0], 0),
                new SystemFontFace("Inter", FontStyle.Normal, FontWeight.Bold, FontStretch.Normal, files[1], 0),
            ], (collection, provider) =>
            {
                // The provider answers the character with the regular face, although the family has a bold one.
                provider.Match = (_, weight) => weight == FontWeight.Bold ? 1 : 0;

                Assert.True(collection.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Bold, FontStretch.Normal,
                    null, null, out _));
                Assert.True(collection.TryGetGlyphTypeface("Inter", FontStyle.Normal, FontWeight.Bold,
                    FontStretch.Normal, out var bold));

                Assert.Equal(FontSimulations.None, bold.FontSimulations);
            });
        }

        [Fact]
        public void A_Character_Should_Be_Matched_With_The_Designed_Face_Of_Its_Family()
        {
            RunFiles(2, files =>
            [
                new SystemFontFace("Family", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[0], 0),
                new SystemFontFace("Family", FontStyle.Normal, FontWeight.Bold, FontStretch.Normal, files[1], 0),
            ], (collection, provider) =>
            {
                // The provider answers the character with the regular face, although the family has a bold one.
                provider.Match = (_, weight) => weight == FontWeight.Bold ? 1 : 0;

                Assert.True(((FontCollectionBase)collection).TryMatchCharacter('A', FontStyle.Normal, FontWeight.Bold,
                    FontStretch.Normal, null, null, Script.Unknown, false, out var match, out var matched));

                Assert.Equal(FontWeight.Bold, matched!.Weight);
                Assert.Equal(FontSimulations.None, matched.FontSimulations);

                // Looking the match up by its name finds the same face.
                Assert.True(collection.TryGetGlyphTypeface(match.FontFamily.Name, match.Style, match.Weight,
                    match.Stretch, out var resolved));
                Assert.Same(matched, resolved);
            });
        }

        [Theory]
        [InlineData(FontStyle.Italic, FontWeight.Normal)]
        [InlineData(FontStyle.Normal, FontWeight.Black)]
        public void A_Character_Match_Should_Not_Be_Replaced_By_A_Face_That_Is_No_Closer(FontStyle style,
            FontWeight weight)
        {
            // PingFang UI has a text and a display design under one name.
            RunFiles(2, files =>
            [
                new SystemFontFace("Family", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[0], 0),
                new SystemFontFace("Family", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[1], 0),
            ], (collection, provider) =>
            {
                provider.Match = (_, _) => 1;

                Assert.True(((FontCollectionBase)collection).TryMatchCharacter('A', style, weight,
                    FontStretch.Normal, null, null, Script.Unknown, false, out _, out var matched));
                Assert.True(collection.TryGetGlyphTypeface("Family", style, weight, FontStretch.Normal,
                    out var named));

                Assert.False(ShareFontData(matched!.FontMemory, named.FontMemory));
            });
        }

        [Fact]
        public void The_Provider_Should_Be_Asked_Once_For_A_Character()
        {
            Run([("Family", FontStyle.Normal, FontWeight.Normal)], (collection, provider) =>
            {
                for (var i = 0; i < 3; i++)
                {
                    Assert.True(collection.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal,
                        FontStretch.Normal, null, null, out _));

                    // The face the provider names for this one has no glyph for it.
                    Assert.False(collection.TryMatchCharacter(0xF0000, FontStyle.Normal, FontWeight.Normal,
                        FontStretch.Normal, null, null, out _));
                }

                Assert.Equal(2, provider.CharacterMatchCount);
            });
        }

        [Fact]
        public void The_Requested_Family_Should_Answer_For_Its_Characters()
        {
            Run([("Fallback", FontStyle.Normal, FontWeight.Normal), ("Family", FontStyle.Normal, FontWeight.Normal)],
                (collection, provider) =>
                {
                    Assert.True(collection.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal,
                        FontStretch.Normal, "Family", null, out var match));

                    Assert.Equal("Family", match.FontFamily.Name);
                    Assert.Equal(0, provider.CharacterMatchCount);
                });
        }

        [Fact]
        public void A_Character_Match_Outside_The_Listed_Families_Should_Resolve()
        {
            // Platforms have fallback fonts no family request finds.
            Run([("Hidden", FontStyle.Normal, FontWeight.Normal)], (collection, provider) =>
            {
                provider.HiddenFamily = "Hidden";

                Assert.False(collection.TryGetGlyphTypeface("Hidden", FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, out var _));
                Assert.True(collection.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                    null, null, out var match));
                Assert.True(collection.TryGetGlyphTypeface(match.FontFamily.Name, match.Style, match.Weight,
                    match.Stretch, out var glyphTypeface));

                Assert.True(glyphTypeface.CharacterToGlyphMap.ContainsGlyph('A'));
            });
        }

        [Fact]
        public void A_Loaded_Family_Should_Not_Answer_For_The_Start_Of_Its_Name()
        {
            Run([("Niagara Engraved", FontStyle.Normal, FontWeight.Normal)], (collection, _) =>
            {
                Assert.True(collection.TryGetGlyphTypeface("Niagara Engraved", FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, out var _));
                Assert.False(collection.TryGetGlyphTypeface("Niagara", FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, out var _));
            });
        }

        [Fact]
        public void Disposing_The_Collection_Should_Release_Every_Face()
        {
            RunFiles(2, files =>
            [
                new SystemFontFace("Family", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[0], 0),
                new SystemFontFace("Family", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[1], 0),
            ], (collection, provider) =>
            {
                provider.Match = (_, weight) => weight < FontWeight.Normal ? 0 : 1;
                _ = FontManager.Current;

                foreach (var weight in new[] { FontWeight.Light, FontWeight.Normal, FontWeight.Bold })
                {
                    Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Italic, weight, FontStretch.Normal, out _));
                    Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, weight, FontStretch.Normal, out _));
                }

                Assert.Equal(2, FontFileCache.GetSnapshot().Count);

                collection.Dispose();

                Assert.Empty(FontFileCache.GetSnapshot());
            });
        }

        private static bool ShareFontData(IFontMemory first, IFontMemory second)
        {
            Assert.True(((SfntFace)first).TryGetFontFileData(out var firstData, out _));
            Assert.True(((SfntFace)second).TryGetFontFileData(out var secondData, out _));

            return firstData.Span == secondData.Span;
        }

        private static void Run((string Family, FontStyle Style, FontWeight Weight)[] faces,
            Action<IFontCollection, TestProvider> test)
            => RunFiles(1, files => faces
                .Select(x => new SystemFontFace(x.Family, x.Style, x.Weight, FontStretch.Normal, files[0], 0)).ToArray(), test);

        private static void RunFiles(int count, Func<string[], SystemFontFace[]> createFaces,
            Action<IFontCollection, TestProvider> test)
        {
            var directory = Directory.CreateTempSubdirectory("avalonia-fonts-").FullName;
            var files = new string[count];

            try
            {
                for (var i = 0; i < count; i++)
                {
                    files[i] = Path.Combine(directory, i + ".ttf");

                    using var source = SfntFaceTestHelper.OpenAsset(InterFontUri);
                    using var target = File.Create(files[i]);

                    source.CopyTo(target);
                }

                var provider = new TestProvider(createFaces(files));

                using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new TestFontManager())))
                using (IFontCollection collection = new SystemFontCollection(new Uri("fonts:Test"), provider))
                {
                    test(collection, provider);
                }
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        private sealed class TestProvider(SystemFontFace[] faces) : ISystemFontProvider
        {
            public int MatchCount { get; private set; }

            public int CharacterMatchCount { get; private set; }

            public CharacterPresentation? LastPresentation { get; private set; }

            public string? HiddenFamily { get; set; }

            /// <summary>
            /// Picks the face for a family and weight by its index; the first face of the family otherwise.
            /// </summary>
            public Func<string, FontWeight, int>? Match { get; set; }

            public bool TryGetDefaultFontFace([NotNullWhen(true)] out SystemFontFace? face)
            {
                face = faces[0].FamilyName == HiddenFamily ? null : faces[0];

                return face is not null;
            }

            public IReadOnlyList<string> GetFontFamilyNames() => faces.Select(x => x.FamilyName).Distinct().ToArray();

            public bool TryMatchFamily(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
                [NotNullWhen(true)] out SystemFontFace? match)
            {
                MatchCount++;

                if (familyName == HiddenFamily)
                {
                    match = null;

                    return false;
                }

                match = Match is null || faces.All(x => x.FamilyName != familyName) ?
                    faces.FirstOrDefault(x => x.FamilyName == familyName) :
                    faces[Match(familyName, weight)];

                return match is not null;
            }

            public bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
                string? familyName, CultureInfo? culture, CharacterPresentation presentation,
                [NotNullWhen(true)] out SystemFontFace? match)
            {
                CharacterMatchCount++;
                LastPresentation = presentation;
                match = faces[0];

                return true;
            }

            public bool TryGetFamilyFaces(string familyName,
                [NotNullWhen(true)] out IReadOnlyList<SystemFontFace>? result)
            {
                result = faces.Where(x => x.FamilyName == familyName).ToArray();

                return result.Count > 0;
            }

            public void Dispose()
            {
            }
        }
    }
}
