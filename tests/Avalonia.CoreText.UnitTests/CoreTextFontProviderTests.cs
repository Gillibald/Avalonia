using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia.Base.UnitTests.Media.Fonts;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Media.Fonts.Tables.Hvgl;
using Avalonia.Platform;
using Xunit;

namespace Avalonia.CoreText.UnitTests
{
    public class MacOSFactAttribute : FactAttribute
    {
        public MacOSFactAttribute(
            [CallerFilePath] string? sourceFilePath = null,
            [CallerLineNumber] int sourceLineNumber = -1)
            : base(sourceFilePath, sourceLineNumber)
        {
            if (!OperatingSystem.IsMacOS())
            {
                Skip = "Requires CoreText on macOS.";
            }
        }
    }

    public class CoreTextFontProviderTests
    {
        [MacOSFact]
        public void Should_Enumerate_Installed_Families()
        {
            using var provider = new CoreTextFontProvider();

            var names = provider.GetFontFamilyNames();

            Assert.NotEmpty(names);
            Assert.Contains("Helvetica", names, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(names, static name => name.StartsWith('.'));
        }

        [MacOSFact]
        public void Should_Provide_Default_Face()
        {
            using var provider = new CoreTextFontProvider();

            Assert.True(provider.TryGetDefaultFontFace(out var face));
            Assert.False(string.IsNullOrEmpty(face.FamilyName));
            Assert.True(File.Exists(face.FilePath));

            // The system UI font (a hidden, dot-prefixed family) loads through the managed loader.
            Assert.True(face.TryOpenFontMemory(out var fontMemory));

            var glyphTypeface = new GlyphTypeface(fontMemory);

            Assert.False(string.IsNullOrEmpty(glyphTypeface.FamilyName));
            Assert.True(glyphTypeface.GlyphCount > 0);

            glyphTypeface.Dispose();
        }

        [MacOSFact]
        public void The_Family_Of_The_Default_Face_Should_Have_A_Bold_Face()
        {
            using var provider = new CoreTextFontProvider();

            Assert.True(provider.TryGetDefaultFontFace(out var regular));

            // CoreText's descriptors for this family name no font file.
            Assert.True(provider.TryMatchFamily(regular.FamilyName, FontStyle.Normal, FontWeight.Bold,
                FontStretch.Normal, out var bold));

            Assert.Equal(regular.FamilyName, bold.FamilyName);
            Assert.Equal(FontWeight.Bold, bold.Weight);
            Assert.True(File.Exists(bold.FilePath));
        }

        [MacOSFact]
        public void Should_Resolve_Ttc_Face_Index()
        {
            using var provider = new CoreTextFontProvider();

            // Helvetica ships inside a TrueType collection; the descriptor must carry the face
            // index resolved by PostScript name and the managed loader must load exactly that
            // face. The bold face proves a non-default index resolves.
            Assert.True(provider.TryMatchFamily("Helvetica", FontStyle.Normal, FontWeight.Bold,
                FontStretch.Normal, out var match));

            Assert.True(match.TryOpenFontMemory(out var fontMemory));

            var glyphTypeface = new GlyphTypeface(fontMemory);

            Assert.Equal("Helvetica", glyphTypeface.FamilyName);
            Assert.Equal(FontWeight.Bold, glyphTypeface.Weight);

            glyphTypeface.Dispose();
        }

        [MacOSFact]
        public void Should_Reject_Unknown_Family()
        {
            using var provider = new CoreTextFontProvider();

            Assert.False(provider.TryMatchFamily("Definitely Unknown Family 12345", FontStyle.Normal,
                FontWeight.Normal, FontStretch.Normal, out _));
        }

        [MacOSFact]
        public void Should_Match_Character_With_Coverage()
        {
            using var provider = new CoreTextFontProvider();

            Assert.True(provider.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                null, null, CharacterPresentation.Default, out var match));
            Assert.True(File.Exists(match.FilePath));

            // CJK fallback finds a font that can display the codepoint.
            Assert.True(provider.TryMatchCharacter(0x4E2D, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                null, null, CharacterPresentation.Default, out var cjkMatch));
            Assert.True(File.Exists(cjkMatch.FilePath));

            // Plane-16 private-use codepoints have no coverage anywhere.
            Assert.False(provider.TryMatchCharacter(0x10FF00, FontStyle.Normal, FontWeight.Normal,
                FontStretch.Normal, null, null, CharacterPresentation.Default, out _));
        }

        [MacOSFact]
        public void Should_Prefer_The_Requested_Presentation()
        {
            using var provider = new CoreTextFontProvider();

            // The collection holds two families, "Apple Color Emoji" and the hidden ".Apple Color Emoji UI".
            const string emojiFile = "Apple Color Emoji.ttc";

            // U+231A WATCH is an emoji by default, U+2600 BLACK SUN WITH RAYS a text symbol.
            foreach (var codepoint in new[] { 0x231A, 0x2600 })
            {
                Assert.True(provider.TryMatchCharacter(codepoint, FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, null, null, CharacterPresentation.Emoji, out var emoji));
                Assert.Equal(emojiFile, Path.GetFileName(emoji.FilePath));

                Assert.True(provider.TryMatchCharacter(codepoint, FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, null, null, CharacterPresentation.Text, out var text));
                Assert.NotEqual(emojiFile, Path.GetFileName(text.FilePath));
            }
        }

        [MacOSFact]
        public void Text_Presentation_Should_Keep_A_Family_That_Has_The_Character()
        {
            using var provider = new CoreTextFontProvider();

            // DIGIT ONE and COPYRIGHT SIGN can be followed by a variation selector and are in Helvetica.
            foreach (var codepoint in new[] { 0x0031, 0x00A9 })
            {
                Assert.True(provider.TryMatchCharacter(codepoint, FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, "Helvetica", null, CharacterPresentation.Text, out var match));
                Assert.Equal("Helvetica", match.FamilyName);
            }
        }

        [MacOSFact]
        public void Text_Presentation_Should_Not_Change_The_Match_Of_A_Character_Without_A_Text_Form()
        {
            using var provider = new CoreTextFontProvider();

            // U+1F600 GRINNING FACE is only in the emoji font.
            Assert.True(provider.TryMatchCharacter(0x1F600, FontStyle.Normal, FontWeight.Normal,
                FontStretch.Normal, "Helvetica", null, CharacterPresentation.Default, out var expected));
            Assert.True(provider.TryMatchCharacter(0x1F600, FontStyle.Normal, FontWeight.Normal,
                FontStretch.Normal, "Helvetica", null, CharacterPresentation.Text, out var match));

            Assert.Equal((expected.FilePath, expected.FaceIndex), (match.FilePath, match.FaceIndex));
        }

        [MacOSFact]
        public void Should_Match_Characters_Across_Locales_With_One_Provider()
        {
            using var provider = new CoreTextFontProvider();

            // Han unification: the language steers the pick, so both must resolve (typically to
            // different fonts, which is not asserted). The second call exercises the cached
            // language swap.
            Assert.True(provider.TryMatchCharacter(0x4E2D, FontStyle.Normal, FontWeight.Normal,
                FontStretch.Normal, null, CultureInfo.GetCultureInfo("ja-JP"), CharacterPresentation.Default, out var japaneseMatch));
            Assert.True(File.Exists(japaneseMatch.FilePath));

            Assert.True(provider.TryMatchCharacter(0x4E2D, FontStyle.Normal, FontWeight.Normal,
                FontStretch.Normal, null, CultureInfo.GetCultureInfo("zh-TW"), CharacterPresentation.Default, out var chineseMatch));
            Assert.True(File.Exists(chineseMatch.FilePath));

            // A lone surrogate is not a valid codepoint; the match may miss or resolve to a
            // replacement, but it must not throw.
            provider.TryMatchCharacter(0xD800, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                null, null, CharacterPresentation.Default, out _);
        }

        [MacOSFact]
        public void Han_Fallback_Should_Load_The_Face_CoreText_Matched()
        {
            using var provider = new CoreTextFontProvider();

            // The cascade answers each Chinese locale with its own face of a collection of
            // variable fonts (PingFang UI on current macOS); the descriptor must load that face,
            // not the collection's first.
            foreach (var culture in new[] { "zh-Hans", "zh-Hant", "zh-HK", "ja-JP" })
            {
                Assert.True(provider.TryMatchCharacter(0x4E2D, FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, null, CultureInfo.GetCultureInfo(culture), CharacterPresentation.Default, out var match));
                Assert.True(match.TryOpenFontMemory(out var fontMemory));

                var glyphTypeface = new GlyphTypeface(fontMemory);

                Assert.Equal(match.FamilyName, glyphTypeface.FamilyName);

                glyphTypeface.Dispose();
            }
        }

        [MacOSFact]
        public void Han_Fallback_Should_Return_Faces_With_Outlines_The_Font_System_Draws()
        {
            using var provider = new CoreTextFontProvider();

            // macOS 26 answers Chinese text with PingFang UI, whose glyphs exist only in Apple's
            // hvgl table, drawn only where the system has an hvgl renderer; the match must be a
            // face the text can be drawn with.
            foreach (var culture in new[] { "zh-Hans", "zh-Hant", "zh-HK", "ja-JP", "ko-KR", "en-US" })
            {
                Assert.True(provider.TryMatchCharacter(0x4E2D, FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, null, CultureInfo.GetCultureInfo(culture), CharacterPresentation.Default, out var match), culture);
                Assert.True(match.TryOpenFontMemory(out var fontMemory), culture);

                var glyphTypeface = new GlyphTypeface(fontMemory);

                Assert.True(glyphTypeface.OutlineType != GlyphOutlineType.None || glyphTypeface.BitmapSource is not null,
                    $"{culture}: {match.FamilyName} has no outlines the font system draws");
                Assert.NotEqual(0, glyphTypeface.CharacterToGlyphMap[0x4E2D]);

                glyphTypeface.Dispose();
            }
        }

        [MacOSFact]
        public void Han_Fallback_Should_Keep_The_Hvgl_Face_CoreText_Matched()
        {
            Assert.SkipUnless(HvglTable.IsSupported, "The system has no hvgl renderer (macOS 15.4 or later).");

            using var provider = new CoreTextFontProvider();

            // The system answers Chinese text with PingFang UI, whose glyphs are hvgl outlines the
            // font system draws through the system's renderer; the public PingFang faces exist
            // only where the font asset was downloaded, and never on iOS.
            foreach (var culture in new[] { "zh-Hans", "zh-Hant", "zh-HK" })
            {
                Assert.True(provider.TryMatchCharacter(0x4E2D, FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, null, CultureInfo.GetCultureInfo(culture), CharacterPresentation.Default, out var match), culture);

                Assert.StartsWith(".PingFangUI", match.PostScriptName);
            }
        }

        [MacOSFact]
        public void Should_Get_Family_Faces_With_Designed_Properties()
        {
            using var provider = new CoreTextFontProvider();

            Assert.True(provider.TryGetFamilyFaces("Helvetica", out var faces));
            Assert.NotEmpty(faces);

            foreach (var face in faces)
            {
                Assert.True(File.Exists(face.FilePath));
            }

            // Helvetica ships a designed bold face; family faces never carry simulations.
            Assert.Contains(faces, static f => f.Weight == FontWeight.Bold && f.Style == FontStyle.Normal);
        }

        [MacOSFact]
        public void Static_Faces_Should_Report_The_Stretch_And_Slant_Of_Their_Files()
        {
            using var provider = new CoreTextFontProvider();

            // CoreText's width trait disagrees with the file for some faces, such as Arial Narrow, which
            // is condensed in its file and normal by trait. The weight is CoreText's, because the file
            // of a bold face can declare a regular weight.
            var mismatches = new List<string>();
            var faceCount = 0;

            foreach (var familyName in provider.GetFontFamilyNames())
            {
                if (!provider.TryGetFamilyFaces(familyName, out var faces))
                {
                    continue;
                }

                foreach (var face in faces)
                {
                    if (face.VariationSettings is not null || !face.TryOpenFontMemory(out var fontMemory))
                    {
                        continue;
                    }

                    var glyphTypeface = new GlyphTypeface(fontMemory);

                    // A face of a variable font describes one of its instances, which its file's
                    // default values do not; those report the instance CoreText describes.
                    if (glyphTypeface.VariationAxes.Count > 0)
                    {
                        glyphTypeface.Dispose();
                        continue;
                    }

                    faceCount++;

                    if (face.Stretch != glyphTypeface.Stretch ||
                        (glyphTypeface.Style != FontStyle.Normal && face.Style != glyphTypeface.Style))
                    {
                        mismatches.Add($"{face.PostScriptName}: provider {(int)face.Weight} {face.Stretch} {face.Style}, " +
                                       $"file {(int)glyphTypeface.Weight} {glyphTypeface.Stretch} {glyphTypeface.Style}");
                    }

                    glyphTypeface.Dispose();
                }
            }

            Assert.True(faceCount > 100, $"only {faceCount} faces checked");
            Assert.True(mismatches.Count == 0,
                $"{mismatches.Count} of {faceCount} faces differ:\n" + string.Join("\n", mismatches.Take(40)));
        }

        [MacOSFact]
        public void The_System_Font_Should_Reach_Its_Weights_Along_Its_Axes()
        {
            using var provider = new CoreTextFontProvider();
            var collection = new SystemFontCollection(FontManager.SystemFontsKey, provider);

            // The system font is a variable font (SFNS) behind a hidden family name; its bold is an
            // instance of the same file, not a synthetic emboldening of the regular.
            Assert.True(collection.TryGetDefaultFontFamily(out var family));

            // CoreText answers with the instance of the requested name: Apple's Light is at 274, its Semibold
            // at 590.
            foreach (var weight in new[] { FontWeight.Light, FontWeight.Normal, FontWeight.SemiBold, FontWeight.Bold })
            {
                Assert.True(collection.TryGetGlyphTypeface(family.Name, FontStyle.Normal, weight, FontStretch.Normal,
                    out var glyphTypeface), $"{weight}");

                Assert.Equal(FontSimulations.None, glyphTypeface.FontSimulations);
                Assert.InRange((int)glyphTypeface.Weight, (int)weight - 50, (int)weight + 50);
            }
        }

        [MacOSFact]
        public void Localized_Family_Names_Should_Resolve_To_Their_Public_Family()
        {
            using var provider = new CoreTextFontProvider();

            // CoreText matches the Korean name of Apple SD Gothic Neo to the hidden interface
            // variant .Apple SD Gothic NeoI; a name the user can see must give a family the
            // family list shows.
            foreach (var (localized, expected) in new[]
                     {
                         ("Apple SD 산돌고딕 Neo", "Apple SD Gothic Neo"), ("ヒラギノ角ゴシック", "Hiragino Sans"),
                         ("苹方-简", "PingFang SC"),
                     })
            {
                Assert.SkipUnless(provider.GetFontFamilyNames().Contains(expected), $"{expected} is not installed.");
                Assert.True(provider.TryMatchFamily(localized, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                    out var match), localized);
                Assert.Equal(expected, match.FamilyName);
            }
        }

        [MacOSFact]
        public void Condensed_Faces_Should_Report_The_Width_Class_Of_Their_File()
        {
            using var provider = new CoreTextFontProvider();

            Assert.SkipUnless(provider.TryGetFamilyFaces("Avenir Next Condensed", out var faces),
                "Avenir Next Condensed is not installed.");

            foreach (var face in faces!)
            {
                Assert.True(face.TryOpenFontMemory(out var fontMemory));

                var glyphTypeface = new GlyphTypeface(fontMemory);

                Assert.Equal(FontStretch.Condensed, glyphTypeface.Stretch);
                Assert.Equal(glyphTypeface.Stretch, face.Stretch);

                glyphTypeface.Dispose();
            }
        }

        [MacOSFact]
        public void Variable_Font_Instance_Should_Report_Its_Position()
        {
            using var provider = new CoreTextFontProvider();

            Assert.SkipUnless(provider.TryMatchFamily("Skia", FontStyle.Normal, FontWeight.Bold, FontStretch.Normal,
                out var bold), "Skia is not installed.");

            var weightTag = OpenTypeTag.Parse("wght");

            Assert.True(bold!.Weight > FontWeight.Normal);
            Assert.NotNull(bold.VariationSettings);
            Assert.True(bold.VariationSettings.TryGetValue(weightTag, out var position));
            Assert.True(bold.TryOpenFontMemory(out var fontMemory));

            var glyphTypeface = new GlyphTypeface(fontMemory);

            try
            {
                // The axis of this font runs from about 0.5 to 3.2 with the regular weight at 1.
                Assert.True(position > 1);
                Assert.Contains(glyphTypeface.NamedInstances, x =>
                    x.Coordinates.TryGetValue(weightTag, out var value) && Math.Abs(value - position) < 0.01);
            }
            finally
            {
                glyphTypeface.Dispose();
            }
        }

        [MacOSFact]
        public void Leaning_Faces_Without_An_Italic_Trait_Should_Report_Oblique()
        {
            using var provider = new CoreTextFontProvider();

            var checkedCount = 0;

            foreach (var familyName in new[] { "Herculanum", "SignPainter", "Trattatello", "Savoye LET" })
            {
                if (!provider.TryMatchFamily(familyName, FontStyle.Italic, FontWeight.Normal, FontStretch.Normal,
                        out var match))
                {
                    continue;
                }

                Assert.True(match.Style == FontStyle.Oblique, $"{familyName}: {match.Style}");
                checkedCount++;
            }

            Assert.SkipWhen(checkedCount == 0, "None of the fonts is installed.");
        }

        [MacOSFact]
        public void Upright_Faces_Should_Not_Report_A_Slant()
        {
            using var provider = new CoreTextFontProvider();

            foreach (var familyName in new[] { "Helvetica", "Helvetica Neue", "Times New Roman", "Courier New", "Menlo" })
            {
                Assert.True(provider.TryMatchFamily(familyName, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                    out var match), familyName);
                Assert.True(match.Style == FontStyle.Normal, $"{familyName}: {match.Style}");
            }
        }

        [MacOSFact]
        public void Heavy_Italic_Request_Should_Match_A_Designed_Italic()
        {
            using var provider = new CoreTextFontProvider();

            // CoreText itself answers these with an upright face.
            foreach (var (familyName, weight) in new[]
                     {
                         ("Helvetica Neue", FontWeight.Black), ("Gill Sans", FontWeight.Black),
                         ("Optima", FontWeight.Black), ("Bodoni 72", FontWeight.Bold), ("Futura", FontWeight.Bold),
                     })
            {
                if (!provider.TryMatchFamily(familyName, FontStyle.Italic, weight, FontStretch.Normal, out var match))
                {
                    continue;
                }

                Assert.True(match.Style != FontStyle.Normal, $"{familyName}: {match.PostScriptName}");
                Assert.True(match.Stretch == FontStretch.Normal, $"{familyName}: {match.PostScriptName}");
            }
        }

        [Fact]
        public void Facts_Read_From_A_Font_File_Do_Not_Outlive_The_Provider()
        {
            var path = Path.Combine(Path.GetTempPath(), $"avalonia-coretext-test-{Guid.NewGuid():N}.ttf");

            try
            {
                using (var source = SfntNameReaderTests.OpenResource("Inter-Regular.ttf"))
                using (var target = File.Create(path))
                {
                    source.CopyTo(target);
                }

                var face = new SystemFontFace("Inter", FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, path, 0);

                using (var first = new CoreTextFontProvider())
                {
                    Assert.True(first.IsDrawable(face));
                    Assert.True(first.TryGetStaticFaceProperties(path, 0, out _));
                }

                // The file is replaced by one the font system cannot load.
                File.WriteAllBytes(path, new byte[64]);

                using (var second = new CoreTextFontProvider())
                {
                    Assert.False(second.IsDrawable(face));
                    Assert.False(second.TryGetStaticFaceProperties(path, 0, out _));
                }
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    public class CTMappingTests
    {
        [Fact]
        public void Variation_Entries_Should_Map_Packed_Axis_Identifiers_To_Tags()
        {
            // Axis identifiers are the tags packed big-endian: 'wght', 'opsz', 'XOPQ'.
            var axisValues = CTMapping.ToAxisValues(new (int, double)[]
            {
                (0x77676874, 700.0),
                (0x6F70737A, 17.5),
                (0x584F5051, 88.0),
            });

            Assert.NotNull(axisValues);
            Assert.Equal(3, axisValues.Count);
            Assert.Equal(700f, axisValues[OpenTypeTag.Parse("wght")]);
            Assert.Equal(17.5f, axisValues[OpenTypeTag.Parse("opsz")]);
            Assert.Equal(88f, axisValues[OpenTypeTag.Parse("XOPQ")]);
        }

        [Fact]
        public void Width_Traits_Should_Map_To_The_Width_Classes_CoreText_Derives_Them_From()
        {
            // CoreText reports a tenth of the distance from the normal width class: the condensed
            // faces shipped with macOS (usWidthClass 3) all carry -0.2.
            Assert.Equal(FontStretch.Condensed, CTMapping.WidthToFontStretch(-0.2));
            Assert.Equal(FontStretch.Normal, CTMapping.WidthToFontStretch(0));
            Assert.Equal(FontStretch.Expanded, CTMapping.WidthToFontStretch(0.2));

            foreach (var stretch in Enum.GetValues<FontStretch>())
            {
                Assert.Equal(stretch, CTMapping.WidthToFontStretch(CTMapping.WidthFromFontStretch(stretch)));
            }

            Assert.Equal(-0.2, CTMapping.WidthFromFontStretch(FontStretch.Condensed), 6);
        }

        [Fact]
        public void Slant_Trait_Should_Mark_A_Face_Oblique_Unless_It_Is_Italic()
        {
            Assert.Equal(FontStyle.Italic, CTMapping.ToFontStyle(true, 0));
            Assert.Equal(FontStyle.Italic, CTMapping.ToFontStyle(true, 0.061));
            Assert.Equal(FontStyle.Oblique, CTMapping.ToFontStyle(false, 0.017));
            Assert.Equal(FontStyle.Oblique, CTMapping.ToFontStyle(false, 0.144));
            Assert.Equal(FontStyle.Normal, CTMapping.ToFontStyle(false, 0));
            Assert.Equal(FontStyle.Normal, CTMapping.ToFontStyle(false, 0.001));
        }

        [Fact]
        public void Closest_Face_Should_Be_Chosen_By_Width_Then_Weight()
        {
            var faces = new[]
            {
                (FontWeight.Black, FontStretch.Condensed), (FontWeight.Light, FontStretch.Normal),
                (FontWeight.Normal, FontStretch.Normal), (FontWeight.Bold, FontStretch.Normal),
            };

            Assert.Equal(3, CTMapping.FindClosest(faces, FontWeight.Black, FontStretch.Normal));
            Assert.Equal(0, CTMapping.FindClosest(faces, FontWeight.Normal, FontStretch.Condensed));
            Assert.Equal(1, CTMapping.FindClosest(faces, FontWeight.Thin, FontStretch.Normal));
            Assert.Equal(-1, CTMapping.FindClosest(Array.Empty<(FontWeight, FontStretch)>(), FontWeight.Normal,
                FontStretch.Normal));

            var tie = new[] { (FontWeight.Medium, FontStretch.Normal), (FontWeight.Bold, FontStretch.Normal) };

            Assert.Equal(1, CTMapping.FindClosest(tie, FontWeight.SemiBold, FontStretch.Normal));

            tie = new[] { (FontWeight.Medium, FontStretch.Normal), (FontWeight.Light, FontStretch.Normal) };

            Assert.Equal(1, CTMapping.FindClosest(tie, FontWeight.Normal, FontStretch.Normal));
        }

        [Fact]
        public void Empty_Variation_Should_Report_No_Position()
        {
            Assert.Null(CTMapping.ToAxisValues(ReadOnlySpan<(int, double)>.Empty));
        }
    }

    /// <summary>
    /// The PostScript-name face resolution is pure managed code over the loader, so it validates
    /// on every platform against a synthesized TrueType collection.
    /// </summary>
    public class SfntNameReaderTests
    {
        [Fact]
        public void Should_Read_PostScript_Names_From_Single_Fonts()
        {
            using var inter = LoadFace("Inter-Regular.ttf");
            using var noto = LoadFace("NotoMono-Regular.ttf");

            Assert.True(SfntNameReader.TryGetPostScriptName(inter, out var interName));
            Assert.True(SfntNameReader.TryGetPostScriptName(noto, out var notoName));

            Assert.False(string.IsNullOrEmpty(interName));
            Assert.False(string.IsNullOrEmpty(notoName));
            Assert.NotEqual(interName, notoName);
        }

        [Fact]
        public void Should_Resolve_Face_Index_By_PostScript_Name()
        {
            string interName, notoName;

            using (var inter = LoadFace("Inter-Regular.ttf"))
            using (var noto = LoadFace("NotoMono-Regular.ttf"))
            {
                Assert.True(SfntNameReader.TryGetPostScriptName(inter, out interName!));
                Assert.True(SfntNameReader.TryGetPostScriptName(noto, out notoName!));
            }

            var path = BuildTtcFile("Inter-Regular.ttf", "NotoMono-Regular.ttf");

            try
            {
                Assert.True(SfntNameReader.TryResolveFaceIndex(path, interName, out var interIndex));
                Assert.Equal(0, interIndex);

                Assert.True(SfntNameReader.TryResolveFaceIndex(path, notoName, out var notoIndex));
                Assert.Equal(1, notoIndex);

                Assert.False(SfntNameReader.TryResolveFaceIndex(path, "NoSuchPostScriptName", out _));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void Should_Resolve_Face_Index_By_Named_Instance_PostScript_Name()
        {
            // CoreText names a face of a variable font by the PostScript name of the named
            // instance it describes, which the fvar table carries, while the face's own name
            // (id 6) is the default instance's: AdobeVFPrototype-Default here.
            var path = BuildTtcFile("Inter-Regular.ttf", "AdobeVFPrototype-Subset.otf");

            try
            {
                Assert.True(SfntNameReader.TryResolveFaceIndex(path, "AdobeVFPrototype-Default", out var defaultIndex));
                Assert.Equal(1, defaultIndex);

                Assert.True(SfntNameReader.TryResolveFaceIndex(path, "AdobeVFPrototype-Regular", out var regularIndex));
                Assert.Equal(1, regularIndex);

                Assert.True(SfntNameReader.TryResolveFaceIndex(path, "AdobeVFPrototype-Light", out var lightIndex));
                Assert.Equal(1, lightIndex);

                Assert.False(SfntNameReader.TryResolveFaceIndex(path, "AdobeVFPrototype-NoSuchInstance", out _));
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static SfntFace LoadFace(string resourceName)
        {
            using var stream = OpenResource(resourceName);

            Assert.True(SfntFace.TryLoad(stream, out var face));

            return face!;
        }

        internal static Stream OpenResource(string resourceName)
        {
            var stream = typeof(SfntNameReaderTests).Assembly.GetManifestResourceStream(resourceName);

            Assert.NotNull(stream);

            return stream!;
        }

        /// <summary>
        /// Writes a two-face collection from the embedded fonts. Table offsets are absolute file
        /// offsets in collections as well, so each embedded font's table directory is rebased to
        /// its position in the collection.
        /// </summary>
        private static string BuildTtcFile(string firstResource, string secondResource)
        {
            byte[] first, second;

            using (var stream = OpenResource(firstResource))
            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                first = buffer.ToArray();
            }

            using (var stream = OpenResource(secondResource))
            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                second = buffer.ToArray();
            }

            const int header = 12 + 4 * 2;
            var result = new byte[header + first.Length + second.Length];

            WriteUInt32(result, 0, 0x74746366); // 'ttcf'
            WriteUInt32(result, 4, 0x00010000);
            WriteUInt32(result, 8, 2);
            WriteUInt32(result, 12, header);
            WriteUInt32(result, 16, (uint)(header + first.Length));

            first.CopyTo(result, header);
            second.CopyTo(result, header + first.Length);

            RebaseTableOffsets(result, header);
            RebaseTableOffsets(result, header + first.Length);

            var path = Path.Combine(Path.GetTempPath(), $"avalonia-coretext-test-{Guid.NewGuid():N}.ttc");

            File.WriteAllBytes(path, result);

            return path;
        }

        private static void RebaseTableOffsets(byte[] collection, int directoryOffset)
        {
            int numTables = (collection[directoryOffset + 4] << 8) | collection[directoryOffset + 5];

            for (var i = 0; i < numTables; i++)
            {
                // Table record: tag (4), checksum (4), offset (4), length (4).
                var offsetPosition = directoryOffset + 12 + i * 16 + 8;
                var offset = (uint)((collection[offsetPosition] << 24) | (collection[offsetPosition + 1] << 16) |
                                    (collection[offsetPosition + 2] << 8) | collection[offsetPosition + 3]);

                WriteUInt32(collection, offsetPosition, offset + (uint)directoryOffset);
            }
        }

        private static void WriteUInt32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }
    }

    public class CoreTextFontProviderMemoryTests
    {
        [MacOSFact]
        public void Every_System_Face_Should_Map_Its_Font_File_Once()
        {
            SystemFontMemoryGuard.AssertOneMappedDataPerFile(() => new CoreTextFontProvider());
        }
    }

    public class CoreTextProviderContractTests : SystemFontProviderContractTests
    {
        protected override bool IsSupported => OperatingSystem.IsMacOS();

        protected override ISystemFontProvider CreateProvider() => new CoreTextFontProvider();

        protected override string KnownFamilyName => "Helvetica";
    }
}
