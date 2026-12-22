#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.UnitTests;
using SkiaSharp;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    public class SkiaFontProviderTests
    {
        [Fact]
        public void Every_Listed_Family_Should_Be_Matched()
        {
            var provider = new SkiaFontProvider();

            Assert.All(provider.GetFontFamilyNames().Where(x => x.Length > 0), name =>
                Assert.True(provider.TryMatchFamily(name, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out _)));
        }

        [Theory]
        [InlineData('A', true)]
        [InlineData(0x10FFFF, false)]
        public void Installed_Families_Should_Be_Searched_For_A_Character(int codepoint, bool isExpected)
        {
            var typeface = SkiaFontProvider.FindFamilyWithCharacter(SKFontManager.Default, codepoint, SKFontStyle.Normal);

            Assert.Equal(isExpected, typeface is not null);
            Assert.Equal(isExpected, typeface?.ContainsGlyph(codepoint) ?? false);
        }

        [Theory]
        [InlineData("1d##fallback", "")]
        [InlineData("Noto Sans", "Noto Sans")]
        [InlineData("", "")]
        public void Names_Skia_Makes_Up_For_Fallback_Families_Should_Not_Be_Reported(string name, string expected)
        {
            Assert.Equal(expected, SkiaFontProvider.GetReportedFamilyName(name));
        }

        [MacOSFact("macOS specific font")]
        public void Requests_Without_An_Exact_Face_Should_Not_Break_The_System_Font()
        {
            const string systemFamily = ".AppleSystemUIFont";

            var provider = new SkiaFontProvider();

            foreach (var weight in new[] { FontWeight.Normal, FontWeight.Bold })
            {
                Assert.True(provider.TryMatchFamily(systemFamily, FontStyle.Italic, weight, FontStretch.Normal,
                    out var italic));
                Assert.Equal(FontStyle.Italic, italic.Style);
                Assert.Equal(weight, italic.Weight);
            }

            // U+4E2D is not in the system font.
            Assert.True(provider.TryMatchCharacter(0x4E2D, FontStyle.Italic, FontWeight.Bold, FontStretch.Normal,
                systemFamily, null, default, out var fallback));
            Assert.True(fallback.Weight >= FontWeight.Bold);
            Assert.True(provider.TryMatchFamily(systemFamily, FontStyle.Normal, FontWeight.Normal, FontStretch.Expanded,
                out _));
            Assert.True(provider.TryMatchFamily(systemFamily, FontStyle.Normal, FontWeight.Bold, FontStretch.Normal,
                out var upright));
            Assert.Equal(FontStyle.Normal, upright.Style);
        }

        [Fact]
        public void Should_Not_Match_An_Unknown_Family()
        {
            Assert.False(new SkiaFontProvider().TryGetFamilyFaces("No Such Family 42", out _));
        }

        [Win32Fact("Windows specific font")]
        public void Should_Describe_The_Face_DirectWrite_Slanted_As_Upright()
        {
            Assert.True(new SkiaFontProvider().TryMatchFamily("Tahoma", FontStyle.Italic, FontWeight.Bold,
                FontStretch.Normal, out var match));

            Assert.Equal(FontStyle.Normal, match.Style);
            Assert.Equal(FontWeight.Bold, match.Weight);
        }

        [Win32Fact("Windows specific font")]
        public void Should_Draw_A_Named_Instance_With_The_Typeface_Of_That_Instance()
        {
            using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface
                       .With(renderInterface: new PlatformRenderInterface(), fontManagerImpl: new FontManagerImpl())))
            {
                Assert.True(FontManager.Current.TryGetGlyphTypeface(
                    new Typeface("Bahnschrift", FontStyle.Normal, FontWeight.SemiBold), out var semiBold));

                Assert.Equal(FontSimulations.None, semiBold.FontSimulations);
                Assert.Equal(600, ((SkiaTypeface)semiBold.PlatformTypeface).SKTypeface.FontWeight);
            }
        }

        [Win32Fact("Windows specific font")]
        public void Faces_Of_One_File_Should_Share_Their_Font_Data()
        {
            var provider = new SkiaFontProvider();
            var glyf = OpenTypeTag.Parse("glyf");

            Assert.True(provider.TryMatchFamily("Bahnschrift", FontStyle.Normal, FontWeight.Light, FontStretch.Normal, out var light));
            Assert.True(provider.TryMatchFamily("Bahnschrift", FontStyle.Normal, FontWeight.Bold, FontStretch.Normal, out var bold));
            Assert.True(light.TryOpenFontMemory(out var lightMemory));
            Assert.True(bold.TryOpenFontMemory(out var boldMemory));

            using (lightMemory)
            using (boldMemory)
            {
                Assert.True(lightMemory.TryGetTable(glyf, out var first));
                Assert.True(boldMemory.TryGetTable(glyf, out var second));
                Assert.True(first.Span == second.Span);
            }
        }

        [Fact]
        public void Copies_Of_A_Font_Memory_Without_A_File_Should_Share_Their_Tables()
        {
            using var stream = typeof(SkiaFontProviderTests).Assembly
                .GetManifestResourceStream("Avalonia.Skia.UnitTests.Assets.Inter-Regular.ttf")!;
            using var typeface = SKTypeface.FromStream(stream);
            using var memory = new SkiaFontMemory(null, typeface);
            using var copy = memory.Share();

            var glyf = OpenTypeTag.Parse("glyf");

            Assert.True(memory.TryGetTable(glyf, out var table));
            Assert.True(copy.TryGetTable(glyf, out var shared));
            Assert.True(table.Equals(shared));
            Assert.False(copy.TryGetTable(OpenTypeTag.Parse("none"), out _));
        }

        [MacOSFact("CoreText specific font data")]
        public void Tables_Should_Be_Read_From_The_Typeface_On_MacOS()
        {
            using var provider = new SkiaFontProvider();

            Assert.True(provider.TryMatchFamily("Helvetica", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                out var face));
            Assert.True(face.TryOpenFontMemory(out var fontMemory));

            using (fontMemory)
            {
                Assert.True(fontMemory.TryGetTable(OpenTypeTag.Parse("cmap"), out var table));

                // A table of a whole font file in native memory has no array.
                Assert.True(MemoryMarshal.TryGetArray(table, out var array));
                Assert.Equal(table.Length, array.Array!.Length);
            }
        }

        [Fact]
        public void Every_Family_Face_With_OpenType_Data_Should_Open()
        {
            using var provider = new SkiaFontProvider();

            var failures = new List<string>();

            foreach (var family in provider.GetFontFamilyNames())
            {
                // The distinct file faces of Skia's own typefaces of the family whose data the
                // managed loader can read; fonts without OpenType tables (Type 1 fonts listed by
                // fontconfig) do not count, and simulated variants of one face count once.
                var fileFaces = new HashSet<(long, string, int)>();

                using (var styleSet = SKFontManager.Default.GetFontStyles(family))
                {
                    for (var i = 0; i < styleSet.Count; i++)
                    {
                        using var typeface = styleSet.CreateTypeface(i);

                        var ttcIndex = 0;
                        using var stream = typeface?.OpenStream(out ttcIndex);

                        if (stream is not null && IsOpenTypeData(stream, out var head))
                        {
                            fileFaces.Add((stream.Length, head, ttcIndex));
                        }
                    }
                }

                var expected = fileFaces.Count;

                var opened = 0;

                if (provider.TryGetFamilyFaces(family, out var faces))
                {
                    foreach (var face in faces)
                    {
                        if (face.TryOpenFontMemory(out var fontMemory))
                        {
                            opened++;
                            fontMemory.Dispose();
                        }
                    }
                }

                if (opened < expected)
                {
                    failures.Add($"{family}: {opened} of {expected} faces opened");
                }
            }

            Assert.Empty(failures);

            static bool IsOpenTypeData(SKStreamAsset stream, out string head)
            {
                var header = new byte[(int)Math.Min(stream.Length, 4096)];

                head = string.Empty;

                if (header.Length < 4 || stream.Read(header, header.Length) != header.Length)
                {
                    return false;
                }

                head = Convert.ToHexString(header);

                var tag = (uint)(header[0] << 24 | header[1] << 16 | header[2] << 8 | header[3]);

                // TrueType, CFF (OTTO), Apple TrueType (true) and collections (ttcf).
                return tag is 0x00010000 or 0x4F54544F or 0x74727565 or 0x74746366;
            }
        }
    }
}
