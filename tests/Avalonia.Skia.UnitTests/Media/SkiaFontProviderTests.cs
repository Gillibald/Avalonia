#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia.Base.UnitTests.Media.Fonts;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;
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
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface
                       .With(renderInterface: new PlatformRenderInterface(), systemFontProvider: new SkiaFontProvider())))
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
        public void Should_Enumerate_Installed_Families()
        {
            using var provider = new SkiaFontProvider();

            Assert.NotEmpty(provider.GetFontFamilyNames());
        }

        [Fact]
        public void Should_Provide_Default_Face()
        {
            using var provider = new SkiaFontProvider();

            Assert.True(provider.TryGetDefaultFontFace(out var face));
            Assert.False(string.IsNullOrEmpty(face.FamilyName));

            // The default face loads through the managed loader end to end.
            Assert.True(face.TryOpenFontMemory(out var fontMemory));

            var glyphTypeface = new GlyphTypeface(fontMemory);

            Assert.True(glyphTypeface.GlyphCount > 0);

            glyphTypeface.Dispose();
        }

        [Win32Fact("Requires Windows fonts")]
        public void Should_Resolve_Ttc_Face_Through_Managed_Loader()
        {
            using var provider = new SkiaFontProvider();

            // Yu Gothic UI lives inside a TrueType collection; OpenStream reports the collection
            // face index, and the managed loader must resolve exactly that face.
            Assert.True(provider.TryMatchFamily("Yu Gothic UI", FontStyle.Normal, FontWeight.Normal,
                FontStretch.Normal, out var match));

            Assert.True(match.TryOpenFontMemory(out var fontMemory));

            var glyphTypeface = new GlyphTypeface(fontMemory);

            Assert.Equal("Yu Gothic UI", glyphTypeface.FamilyName);

            glyphTypeface.Dispose();
        }

        [Win32Fact("Requires Windows fonts")]
        public void Should_Report_Designed_Properties_Of_Simulated_Matches()
        {
            using var provider = new SkiaFontProvider();

            // Gabriola has a regular face only; DirectWrite answers a bold request with a
            // simulated bold variant of it, and Impact answers italic with a simulated oblique.
            Assert.True(provider.TryMatchFamily("Gabriola", FontStyle.Normal, FontWeight.Bold,
                FontStretch.Normal, out var gabriola));
            Assert.True(provider.TryMatchFamily("Impact", FontStyle.Italic, FontWeight.Normal,
                FontStretch.Normal, out var impact));

            Assert.Equal(FontWeight.Normal, gabriola.Weight);
            Assert.Equal(FontStyle.Normal, impact.Style);
        }

        [Win32Fact("Requires Windows fonts")]
        public void Simulated_Matches_Should_Get_The_Collection_Simulation()
        {
            var collection = new SystemFontCollection(FontManager.SystemFontsKey, new SkiaFontProvider());

            try
            {
                Assert.True(collection.TryGetGlyphTypeface("Gabriola", FontStyle.Normal, FontWeight.Bold,
                    FontStretch.Normal, out var gabriola));
                Assert.True(collection.TryGetGlyphTypeface("Impact", FontStyle.Italic, FontWeight.Normal,
                    FontStretch.Normal, out var impact));

                Assert.Equal(FontSimulations.Bold, gabriola.FontSimulations);
                Assert.Equal(FontSimulations.Oblique, impact.FontSimulations);
            }
            finally
            {
                ((IDisposable)collection).Dispose();
            }
        }

        [Win32Fact("Requires Windows fonts")]
        public void Should_Match_Designed_Bold_Face()
        {
            using var provider = new SkiaFontProvider();

            Assert.True(provider.TryMatchFamily("Arial", FontStyle.Normal, FontWeight.Bold,
                FontStretch.Normal, out var bold));

            Assert.Equal(FontWeight.Bold, bold.Weight);
        }

        [Fact]
        public void Should_Match_Character_With_Coverage()
        {
            using var provider = new SkiaFontProvider();

            Assert.True(provider.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                null, null, CharacterPresentation.Default, out var match));

            Assert.True(match.TryOpenFontMemory(out var fontMemory));

            var glyphTypeface = new GlyphTypeface(fontMemory);

            Assert.True(glyphTypeface.CharacterToGlyphMap.TryGetGlyph('A', out _));

            glyphTypeface.Dispose();
        }

        [Fact]
        public void Descriptors_Of_One_Face_Should_Share_A_Stable_Identity()
        {
            using var provider = new SkiaFontProvider();

            Assert.True(provider.TryGetDefaultFontFace(out var first));
            Assert.True(provider.TryMatchFamily(first.FamilyName, first.Style, first.Weight, first.Stretch,
                out var second));

            Assert.Equal(first.Id, second.Id);
        }

        [Win32Fact("Requires Windows fonts")]
        public void Faces_Of_One_Collection_File_Should_Have_Distinct_Identities()
        {
            using var provider = new SkiaFontProvider();

            // Yu Gothic UI and Yu Gothic are faces of one TrueType collection file.
            Assert.True(provider.TryMatchFamily("Yu Gothic UI", FontStyle.Normal, FontWeight.Normal,
                FontStretch.Normal, out var ui));
            Assert.True(provider.TryMatchFamily("Yu Gothic", FontStyle.Normal, FontWeight.Normal,
                FontStretch.Normal, out var text));

            Assert.NotEqual(ui.Id, text.Id);
        }

        [Fact]
        public void Should_Get_Family_Faces()
        {
            using var provider = new SkiaFontProvider();

            Assert.True(provider.TryGetDefaultFontFace(out var defaultFace));
            Assert.True(provider.TryGetFamilyFaces(defaultFace.FamilyName, out var faces));
            Assert.NotEmpty(faces);
        }

        [Fact]
        public void Family_Faces_Should_List_Each_Position_Of_A_File_Face_Once()
        {
            using var provider = new SkiaFontProvider();

            var duplicates = new List<string>();

            foreach (var family in provider.GetFontFamilyNames())
            {
                if (!provider.TryGetFamilyFaces(family, out var faces))
                {
                    continue;
                }

                // Held open together, faces of one file share one data owner. A named instance of
                // a variable font reports its own position's properties, so it is a face of its own.
                var opened = new List<IFontMemory>();
                var seen = new HashSet<(MemoryManager<byte>, int, FontWeight, FontStyle, FontStretch)>();

                try
                {
                    foreach (var face in faces)
                    {
                        if (!face.TryOpenFontMemory(out var fontMemory))
                        {
                            continue;
                        }

                        opened.Add(fontMemory);

                        // Type 1 fonts have no table directory and no file view.
                        if (Assert.IsType<SkiaFontMemory>(fontMemory).Face is not { } sfntFace)
                        {
                            continue;
                        }

                        Assert.True(sfntFace.TryGetFontFileData(out var data, out _));
                        Assert.True(MemoryMarshal.TryGetMemoryManager(data, out MemoryManager<byte>? owner));

                        if (!seen.Add((owner!, sfntFace.FaceIndex, face.Weight, face.Style, face.Stretch)))
                        {
                            duplicates.Add($"{family}: face {sfntFace.FaceIndex} listed again as {(int)face.Weight} {face.Style} {face.Stretch}");
                        }
                    }
                }
                finally
                {
                    opened.ForEach(x => x.Dispose());
                }
            }

            Assert.Empty(duplicates);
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

    public class SkiaFontProviderContractTests : SystemFontProviderContractTests
    {
        protected override ISystemFontProvider CreateProvider() => new SkiaFontProvider();

        protected override string KnownFamilyName
        {
            get
            {
                using var provider = new SkiaFontProvider();

                return provider.TryGetDefaultFontFace(out var face) ? face.FamilyName : "Arial";
            }
        }
    }
}
