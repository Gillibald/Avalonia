#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Base.UnitTests.Media.Fonts
{
    public class SystemFontProviderCollectionTests
    {
        private const string InterFontUri =
            "resm:Avalonia.Base.UnitTests.Assets.Inter-Regular.ttf?assembly=Avalonia.Base.UnitTests";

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
        public void Should_Keep_Families_Apart_That_Share_A_Name_In_Their_Font_File()
        {
            // The optical sizes of a font are families of their own.
            Run([("Small", FontStyle.Normal, FontWeight.Normal), ("Display", FontStyle.Normal, FontWeight.Normal)],
                (collection, _) =>
                {
                    Assert.True(collection.TryGetGlyphTypeface("Small", FontStyle.Normal, FontWeight.Bold,
                        FontStretch.Normal, out var small));
                    Assert.True(collection.TryGetGlyphTypeface("Display", FontStyle.Normal, FontWeight.Bold,
                        FontStretch.Normal, out var display));

                    Assert.NotSame(small, display);
                    Assert.Equal("Small", small.PlatformFamilyName);
                    Assert.Equal("Display", display.PlatformFamilyName);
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
        public void Instances_Of_One_Font_File_Should_Be_Different_Faces()
        {
            RunFiles(1, files =>
            [
                new SystemFontFace("Family", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[0], 0,
                    variationSettings: FontVariationSettings.Parse("opsz=8")),
                new SystemFontFace("Family", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[0], 0,
                    variationSettings: FontVariationSettings.Parse("opsz=36")),
            ], (collection, provider) =>
            {
                provider.Match = (_, weight) => weight < FontWeight.Normal ? 0 : 1;

                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, FontWeight.Light,
                    FontStretch.Normal, out var light));
                Assert.True(collection.TryGetGlyphTypeface("Family", FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, out var normal));

                Assert.NotSame(light, normal);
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

        [Fact]
        public void A_Character_Match_Should_Be_The_Face_Its_Typeface_Resolves_To()
        {
            RunFiles(2, files =>
            [
                new SystemFontFace("Inter", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[0], 0),
                new SystemFontFace("Inter", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, files[1], 0),
            ], (collection, provider) =>
            {
                // The font file cache belongs to the font manager.
                _ = FontManager.Current;

                // Only the first face is said to cover the character, but the family matches the second.
                provider.Match = (_, _) => 1;

                Assert.True(collection.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                    null, null, out var match));
                Assert.True(collection.TryGetGlyphTypeface(match.FontFamily.Name, match.Style, match.Weight,
                    match.Stretch, out var glyphTypeface));

                Assert.True(SfntFace.TryLoad(provider.Faces[0].FilePath!, 0, out var expected));

                using (expected)
                {
                    Assert.True(ShareFontData(expected, glyphTypeface.FontMemory));
                }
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

                using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface.With(fontManagerImpl: provider)))
                using (var collection = new SystemFontCollection(provider))
                {
                    test(collection, provider);
                }
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        private sealed class TestProvider(SystemFontFace[] faces) : TestFontManager, ISystemFontProvider
        {
            public int MatchCount { get; private set; }

            public SystemFontFace[] Faces => faces;

            /// <summary>
            /// Picks the face for a family and weight by its index; the first face of the family otherwise.
            /// </summary>
            public Func<string, FontWeight, int>? Match { get; set; }

            public bool TryGetDefaultFontFace([NotNullWhen(true)] out SystemFontFace? face)
            {
                face = faces[0];

                return true;
            }

            public IReadOnlyList<string> GetFontFamilyNames() => faces.Select(x => x.FamilyName).Distinct().ToArray();

            public bool TryMatchFamily(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
                [NotNullWhen(true)] out SystemFontFace? match)
            {
                MatchCount++;
                match = Match is null || faces.All(x => x.FamilyName != familyName) ?
                    faces.FirstOrDefault(x => x.FamilyName == familyName) :
                    faces[Match(familyName, weight)];

                return match is not null;
            }

            public bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
                string? familyName, CultureInfo? culture, [NotNullWhen(true)] out SystemFontFace? match)
            {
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
