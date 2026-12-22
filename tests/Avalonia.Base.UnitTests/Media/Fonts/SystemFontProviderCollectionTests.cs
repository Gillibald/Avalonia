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

        private static void Run((string Family, FontStyle Style, FontWeight Weight)[] faces,
            Action<IFontCollection, TestProvider> test)
        {
            var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".ttf");

            using (var source = SfntFaceTestHelper.OpenAsset(InterFontUri))
            using (var target = File.Create(path))
            {
                source.CopyTo(target);
            }

            try
            {
                var provider = new TestProvider(faces
                    .Select(x => new SystemFontFace(x.Family, x.Style, x.Weight, FontStretch.Normal, path, 0)).ToArray());

                using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface.With(fontManagerImpl: provider)))
                using (var collection = new SystemFontCollection(provider))
                {
                    test(collection, provider);
                }
            }
            finally
            {
                File.Delete(path);
            }
        }

        private sealed class TestProvider(SystemFontFace[] faces) : TestFontManager, ISystemFontProvider
        {
            public int MatchCount { get; private set; }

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
                match = faces.FirstOrDefault(x => x.FamilyName == familyName);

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
