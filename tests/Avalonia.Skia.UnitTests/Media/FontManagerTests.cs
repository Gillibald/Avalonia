using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using Avalonia.Fonts.Inter;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Media.TextFormatting.Unicode;
using Avalonia.Platform;
using Avalonia.UnitTests;
using SkiaSharp;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    public class FontManagerTests
    {
        private static string s_fontUri = "resm:Avalonia.Skia.UnitTests.Assets?assembly=Avalonia.Skia.UnitTests#Noto Mono";

        [Fact]
        public void Should_Create_Typeface_From_Fallback()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                var fontManager = FontManager.Current;

                var glyphTypeface = new Typeface(new FontFamily("A, B, " + FontFamily.DefaultFontFamilyName)).GlyphTypeface;

                Assert.Equal(SKTypeface.Default.FamilyName, glyphTypeface.FamilyName);
            }
        }

        [Fact]
        public void Should_Create_Typeface_From_Fallback_Bold()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                var glyphTypeface = new Typeface(new FontFamily($"A, B, Arial"), weight: FontWeight.Bold).GlyphTypeface;

                Assert.True((int)glyphTypeface.Weight >= 600);
            }
        }

        [Fact]
        public void Should_Yield_Default_GlyphTypeface_For_Invalid_FamilyName()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                var glyphTypeface = new Typeface(new FontFamily("Unknown")).GlyphTypeface;

                Assert.Equal(FontManager.Current.DefaultFontFamily.Name, glyphTypeface.FamilyName);
            }
        }

        [Fact]
        public void Should_Load_Typeface_From_Resource()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                var glyphTypeface = new Typeface(s_fontUri).GlyphTypeface;

                Assert.Equal("Noto Mono", glyphTypeface.FamilyName);
            }
        }

        [Fact]
        public void Should_Load_Nearest_Matching_Font()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                var glyphTypeface = new Typeface(s_fontUri, FontStyle.Italic, FontWeight.Black).GlyphTypeface;

                Assert.Equal("Noto Mono", glyphTypeface.FamilyName);
            }
        }

        [Fact]
        public void Should_Throw_For_Invalid_Custom_Font()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                Assert.Throws<InvalidOperationException>(() => new Typeface("resm:Avalonia.Skia.UnitTests.Assets?assembly=Avalonia.Skia.UnitTests#Unknown").GlyphTypeface);
            }
        }

        [Fact]
        public void Should_Return_False_For_Unregistered_FontCollection_Uri()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                var result = FontManager.Current.TryGetGlyphTypeface(new Typeface("fonts:invalid#Something"), out _);

                Assert.False(result);
            }
        }

        [Fact]
        public void Should_Only_Try_To_Create_GlyphTypeface_Once()
        {
            var fontManagerImpl = new TestFontManager();

            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: fontManagerImpl)))
            {
                Assert.True(FontManager.Current.TryGetGlyphTypeface(Typeface.Default, out _));

                var countBefore = fontManagerImpl.TryCreateGlyphTypefaceCount;

                for (int i = 0; i < 10; i++)
                {
                    FontManager.Current.TryGetGlyphTypeface(new Typeface("Unknown"), out _);
                }

                Assert.Equal(countBefore + 1, fontManagerImpl.TryCreateGlyphTypefaceCount);
            }
        }

        [Fact]
        public void Should_Cache_MatchCharacter()
        {
            var fontManagerImpl = new CustomFontManagerImpl();

            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: fontManagerImpl)))
            {
                var emoji = Codepoint.ReadAt("😀", 0, out _);

                Assert.True(FontManager.Current.TryMatchCharacter((int)emoji, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out var firstMatch));

                var firstGlyphTypeface = firstMatch.GlyphTypeface;

                Assert.True(FontManager.Current.TryMatchCharacter((int)emoji, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out var secondMatch));

                var secondGlyphTypeface = secondMatch.GlyphTypeface;

                Assert.Equal(firstGlyphTypeface, secondGlyphTypeface);
            }
        }

        [Fact]
        public void Should_Load_Embedded_DefaultFontFamily()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    AvaloniaLocator.CurrentMutable.BindToSelf(new FontManagerOptions { DefaultFamilyName = s_fontUri });

                    var result = FontManager.Current.TryGetGlyphTypeface(Typeface.Default, out var glyphTypeface);

                    Assert.True(result);
                    Assert.NotNull(glyphTypeface);
                    Assert.Equal("Noto Mono", glyphTypeface.FamilyName);
                }
            }
        }

        [Fact]
        public void Should_Return_False_For_Invalid_DefaultFontFamily()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    AvaloniaLocator.CurrentMutable.BindToSelf(new FontManagerOptions { DefaultFamilyName = "avares://resm:Avalonia.Skia.UnitTests.Assets?assembly=Avalonia.Skia.UnitTests#Unknown" });

                    var result = FontManager.Current.TryGetGlyphTypeface(Typeface.Default, out _);

                    Assert.False(result);
                }
            }
        }

        [Fact]
        public void Should_Load_Embedded_Fallbacks()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    var fontFamily = FontFamily.Parse("NotFound, " + s_fontUri);

                    var typeface = new Typeface(fontFamily);

                    var glyphTypeface = typeface.GlyphTypeface;

                    Assert.NotNull(glyphTypeface);

                    Assert.Equal("Noto Mono", glyphTypeface.FamilyName);
                }
            }
        }

        [Fact]
        public void Should_Match_Chararcter_Width_Embedded_Fallbacks()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    var fontFamily = FontFamily.Parse("NotFound, " + s_fontUri);

                    Assert.True(FontManager.Current.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, fontFamily, null, out var typeface));

                    var glyphTypeface = typeface.GlyphTypeface;

                    Assert.NotNull(glyphTypeface);

                    Assert.Equal("Noto Mono", glyphTypeface.FamilyName);
                }
            }
        }

        [Fact]
        public void Should_Match_Chararcter_From_SystemFonts()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    Assert.True(FontManager.Current.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out var typeface));

                    var glyphTypeface = typeface.GlyphTypeface;

                    Assert.NotNull(glyphTypeface);

                    Assert.Equal(FontManager.Current.DefaultFontFamily.Name, glyphTypeface.FamilyName);
                }
            }
        }

        [Theory]
        [InlineData("NotFound, Unknown", null)] // system fonts
        [InlineData("/#NotFound, /#Unknown", "avares://some/path")] // embedded fonts
        public void Should_Match_Character_With_Fallbacks(string familyName, string? baseUri)
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    var fontFamily = FontFamily.Parse(familyName, baseUri is null ? null : new Uri(baseUri));

                    Assert.True(FontManager.Current.TryMatchCharacter('A', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, fontFamily, null, out var typeface));

                    var glyphTypeface = typeface.GlyphTypeface;

                    Assert.NotNull(glyphTypeface);

                    Assert.Equal(FontManager.Current.DefaultFontFamily.Name, glyphTypeface.FamilyName);
                }
            }
        }

        [Fact]
        public void Should_Use_Custom_SystemFont()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    FontManager.Current.AddFontCollection(new EmbeddedFontCollection(FontManager.SystemFontsKey,
                        new Uri(s_fontUri, UriKind.Absolute)));

                    Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("Noto Mono"), out var glyphTypeface));

                    Assert.Equal("Noto Mono", glyphTypeface.FamilyName);
                }
            }
        }


        [Fact]
        public void Should_Get_Nearest_Match_For_Custom_SystemFont()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    FontManager.Current.AddFontCollection(new EmbeddedFontCollection(FontManager.SystemFontsKey,
                        new Uri(s_fontUri, UriKind.Absolute)));

                    Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("Noto Mono", FontStyle.Italic), out var glyphTypeface));

                    Assert.Equal("Noto Mono", glyphTypeface.FamilyName);
                }
            }
        }

        [Fact]
        public void Should_Get_Implicit_Typeface()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    FontManager.Current.AddFontCollection(new EmbeddedFontCollection(FontManager.SystemFontsKey,
                        new Uri(s_fontUri, UriKind.Absolute)));

                    Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("Noto Mono Italic"),
                        out var glyphTypeface));

                    Assert.Equal("Noto Mono", glyphTypeface.FamilyName);

                    Assert.Equal(FontStyle.Italic, glyphTypeface.Style);
                }
            }
        }

        [Fact]
        public void Should_Create_Synthetic_Typeface()
        {
            // The Skia render interface is required: it derives the render typefaces this test
            // inspects from the glyph typefaces' font data.
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    FontManager.Current.AddFontCollection(new EmbeddedFontCollection(FontManager.SystemFontsKey,
                        new Uri(s_fontUri, UriKind.Absolute)));

                    Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("Noto Mono", FontStyle.Italic, FontWeight.Bold),
                        out var italicBoldTypeface));

                    Assert.Equal("Noto Mono", italicBoldTypeface.FamilyName);

                    Assert.IsType<SkiaTypeface>(italicBoldTypeface.PlatformTypeface);

                    Assert.True(italicBoldTypeface.FontSimulations.HasFlag(FontSimulations.Bold));

                    Assert.True(italicBoldTypeface.FontSimulations.HasFlag(FontSimulations.Oblique));

                    Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("Noto Mono", FontStyle.Normal, FontWeight.Normal),
                       out var regularTypeface));

                    // The synthetic is a view of the regular face: the renderer applies the simulations per
                    // draw, so both share one render typeface.
                    Assert.NotSame(regularTypeface, italicBoldTypeface);
                    Assert.Same(regularTypeface.PlatformTypeface, italicBoldTypeface.PlatformTypeface);
                }
            }
        }

        [Win32Fact("Requires Windows Fonts")]
        public void Should_Get_GlyphTypeface_By_Localized_FamilyName()
        {
            using (TextTestApplication.Start(
                       TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("微軟正黑體"), out var glyphTypeface));

                    Assert.Equal("Microsoft JhengHei", glyphTypeface.FamilyName);
                }
            }
        }

        [Fact]
        public void Should_Get_FontFeatures()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    FontManager.Current.AddFontCollection(new InterFontCollection());

                    Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("fonts:Inter#Inter"),
                        out var glyphTypeface));

                    Assert.Equal("Inter", glyphTypeface.FamilyName);

                    var features = glyphTypeface.SupportedFeatures;

                    Assert.NotEmpty(features);
                }
            }
        }

        [Fact]
        public void Should_Map_FontFamily()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    AvaloniaLocator.CurrentMutable.BindToSelf(new FontManagerOptions
                    {
                        DefaultFamilyName = s_fontUri,
                        FontFamilyMappings = new Dictionary<string, FontFamily>
                        {
                            { "Segoe UI", new FontFamily("fonts:Inter#Inter") }
                        }
                    });

                    FontManager.Current.AddFontCollection(new InterFontCollection());

                    var result = FontManager.Current.TryGetGlyphTypeface(new Typeface("Abc, Segoe UI"), out var glyphTypeface);

                    Assert.True(result);
                    Assert.NotNull(glyphTypeface);
                    Assert.Equal("Inter", glyphTypeface.FamilyName);
                }
            }
        }

        [Fact]
        public void Should_Map_FontFamily_Regardless_Of_Casing()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    AvaloniaLocator.CurrentMutable.BindToSelf(new FontManagerOptions
                    {
                        DefaultFamilyName = s_fontUri,
                        FontFamilyMappings = new Dictionary<string, FontFamily>
                        {
                            { "Segoe UI", new FontFamily("fonts:Inter#Inter") }
                        }
                    });

                    FontManager.Current.AddFontCollection(new InterFontCollection());

                    // The mapping table is configuration; its casing has nothing to do with the casing
                    // a control asks in. Both the composite and the plain family path must still find
                    // the mapping.
                    Assert.True(FontManager.Current.TryGetGlyphTypeface(
                        new Typeface("Abc, segoe ui"), out var fromComposite));

                    Assert.Equal("Inter", fromComposite.FamilyName);

                    Assert.True(FontManager.Current.TryGetGlyphTypeface(
                        new Typeface("SEGOE UI"), out var fromPlainFamily));

                    Assert.Equal("Inter", fromPlainFamily.FamilyName);
                }
            }
        }

        [Fact]
        public void Should_Get_FamilyTypefaces()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    FontManager.Current.AddFontCollection(new InterFontCollection());

                    var familyTypefaces = FontManager.Current.GetFamilyTypefaces(new FontFamily("fonts:Inter#Inter"));

                    Assert.Equal(6, familyTypefaces.Count);
                }
            }
        }

        [Fact]
        public void Should_Use_FontCollection_MatchCharacter()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    FontManager.Current.AddFontCollection(
                        new EmbeddedFontCollection(
                            new Uri("fonts:MyCollection"), //key
                            new Uri("resm:Avalonia.Skia.UnitTests.Assets?assembly=Avalonia.Skia.UnitTests"))); //source

                    var fontFamily = new FontFamily("fonts:MyCollection#Noto Mono");

                    var character = "א";

                    var codepoint = Codepoint.ReadAt(character, 0, out _);

                    Assert.True(FontManager.Current.TryMatchCharacter(codepoint, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, fontFamily, null, out var typeface));

                    //Typeface should come from the font collection
                    Assert.NotNull(typeface.FontFamily.Key);

                    Assert.Equal("Noto Sans Hebrew", typeface.GlyphTypeface.FamilyName);
                }
            }
        }

        [Fact]
        public void Should_Use_Last_Resort_Font_Last_MatchCharacter()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    FontManager.Current.AddFontCollection(
                        new EmbeddedFontCollection(
                            new Uri("fonts:MyCollection"), //key
                            new Uri("resm:Avalonia.Skia.UnitTests.Assets?assembly=Avalonia.Skia.UnitTests"))); //source

                    var fontFamily = new FontFamily("fonts:MyCollection#Noto Sans");

                    const string characters = "א𪜶";

                    var codepoint1 = Codepoint.ReadAt(characters, 0, out _);
                    Assert.Equal(0x5D0, codepoint1); // א

                    // Typeface should come from the font collection - falling back to Noto Sans Hebrew
                    Assert.True(FontManager.Current.TryMatchCharacter(codepoint1, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, fontFamily, null, out var typeface1));
                    Assert.NotNull(typeface1.FontFamily.Key);
                    Assert.Equal("Noto Sans Hebrew", typeface1.GlyphTypeface.FamilyName);

                    var codepoint2 = Codepoint.ReadAt(characters, 1, out _);
                    Assert.Equal(0x2A736, codepoint2); // 𪜶

                    // Typeface should come from the font collection - falling back to Adobe Blank 2 VF R as a last resort
                    Assert.True(FontManager.Current.TryMatchCharacter(codepoint2, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, fontFamily, null, out var typeface2));
                    Assert.NotNull(typeface2.FontFamily.Key);
                    Assert.Equal("Adobe Blank 2 VF R", typeface2.GlyphTypeface.FamilyName);
                }
            }
        }

        [InlineData("Arial")]
        [InlineData("#Arial")]
        [Win32Theory("Windows specific font")]
        public void Should_Get_SystemFont_With_BaseUri(string name)
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    var fontFamily = new FontFamily(new Uri("avares://Avalonia.Skia.UnitTests/NotFound"), name);

                    var glyphTypeface = new Typeface(fontFamily).GlyphTypeface;

                    Assert.Equal("Arial", glyphTypeface.FamilyName);
                }
            }
        }


        [Win32Fact("Windows specific font")]
        public void Should_Get_Regular_Font_After_Matching_Italic_Font()
        {
            // The Skia render interface is required: the test builds glyph outlines of the matched
            // glyph typefaces.
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    Assert.True(FontManager.Current.TryMatchCharacter('こ', FontStyle.Italic, FontWeight.Normal, FontStretch.Normal, null, null, out var italicTypeface));

                    // Yu Gothic UI has no italic face, so the fallback resolves the requested style by
                    // simulating the matched face.
                    Assert.Equal(FontSimulations.Oblique, italicTypeface.GlyphTypeface.FontSimulations);

                    Assert.Equal("Yu Gothic UI", italicTypeface.GlyphTypeface.FamilyName);

                    Assert.NotEqual(FontStyle.Normal, italicTypeface.Style);

                    Assert.True(FontManager.Current.TryMatchCharacter('こ', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out var regularTypeface));

                    Assert.Equal("Yu Gothic UI", regularTypeface.GlyphTypeface.FamilyName);

                    Assert.Equal(FontStyle.Normal, regularTypeface.Style);

                    // Yu Gothic UI has no italic face: the italic request gets its regular face with
                    // oblique simulation, the regular request the regular face itself.
                    var italic = italicTypeface.GlyphTypeface;
                    var regular = regularTypeface.GlyphTypeface;

                    Assert.Equal(FontSimulations.Oblique, italic.FontSimulations);
                    Assert.Equal(FontSimulations.None, regular.FontSimulations);
                    Assert.Equal(FontStyle.Normal, regular.Style);

                    var italicFace = Assert.IsType<SkiaFontMemory>(italic.FontMemory).Face!;
                    var regularFace = Assert.IsType<SkiaFontMemory>(regular.FontMemory).Face!;

                    Assert.Equal(regularFace.FaceIndex, italicFace.FaceIndex);
                    Assert.True(italicFace.TryGetFontFileData(out var italicData, out _));
                    Assert.True(regularFace.TryGetFontFileData(out var regularData, out _));
                    Assert.True(italicData.Span == regularData.Span);

                    AssertSlantedWhenDrawn(italicTypeface.GlyphTypeface);
                }
            }
        }

        [Win32Theory("Windows specific font")]
        [InlineData(FontWeight.SemiBold)]
        [InlineData(FontWeight.Bold)]
        public void Should_Not_Report_A_Simulation_For_A_Variable_Font_Instance(FontWeight weight)
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    // Bahnschrift is a variable font whose weight axis covers SemiBold and Bold, while
                    // its OS/2 table holds the weight class of the default instance.
                    Assert.True(FontManager.Current.TryGetGlyphTypeface(
                        new Typeface("Bahnschrift", FontStyle.Normal, weight), out var glyphTypeface));

                    Assert.Equal("Bahnschrift", glyphTypeface.FamilyName);
                    Assert.Equal((int)weight, ((SkiaTypeface)glyphTypeface.PlatformTypeface).SKTypeface.FontWeight);

                    Assert.Equal(FontSimulations.None, glyphTypeface.FontSimulations);
                }
            }
        }

        [Win32Fact("Windows specific font")]
        public void Should_Get_The_Bold_Instance_Of_A_Variable_Font_After_Its_SemiBold_Instance()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    Assert.True(FontManager.Current.TryGetGlyphTypeface(
                        new Typeface("Bahnschrift", FontStyle.Normal, FontWeight.Normal), out _));

                    Assert.True(FontManager.Current.TryGetGlyphTypeface(
                        new Typeface("Bahnschrift", FontStyle.Normal, FontWeight.SemiBold), out var semiBold));

                    Assert.True(FontManager.Current.TryGetGlyphTypeface(
                        new Typeface("Bahnschrift", FontStyle.Normal, FontWeight.Bold), out var bold));

                    Assert.Equal((int)FontWeight.SemiBold, ((SkiaTypeface)semiBold.PlatformTypeface).SKTypeface.FontWeight);
                    Assert.Equal((int)FontWeight.Bold, ((SkiaTypeface)bold.PlatformTypeface).SKTypeface.FontWeight);
                    Assert.NotSame(semiBold, bold);
                }
            }
        }

        [Win32Fact("Windows specific font")]
        public void Should_Slant_A_Variable_Font_Without_A_Slant_Axis_When_It_Is_Drawn()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    // Bahnschrift varies weight and width only.
                    Assert.True(FontManager.Current.TryGetGlyphTypeface(
                        new Typeface("Bahnschrift", FontStyle.Italic, FontWeight.Normal), out var italic));

                    Assert.Equal(FontSimulations.Oblique, italic.FontSimulations);

                    AssertSlantedWhenDrawn(italic);
                }
            }
        }

        /// <summary>
        /// DirectWrite and fontconfig hand out a typeface they slanted themselves for a family without
        /// an italic face. Drawing that one with a skew would slant the text twice.
        /// </summary>
        private static void AssertSlantedWhenDrawn(GlyphTypeface glyphTypeface)
        {
            var platformTypeface = (SkiaTypeface)glyphTypeface.PlatformTypeface;

            Assert.Equal(SKFontStyleSlant.Upright, platformTypeface.SKTypeface.FontStyle.Slant);

            using var font = platformTypeface.CreateSKFont(12, glyphTypeface.FontSimulations);

            Assert.NotEqual(0, font.SkewX);
        }

        [LinuxFact("Linux specific font")]
        public void Should_Slant_A_Face_Without_An_Oblique_Variant_When_It_Is_Drawn_On_Linux()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    Assert.True(FontManager.Current.TryGetGlyphTypeface(
                        new Typeface("DejaVu Sans", FontStyle.Italic, FontWeight.Normal), out var italic));

                    // An installed DejaVu Sans Oblique face is slanted by design.
                    Assert.SkipWhen(((SkiaTypeface)italic.PlatformTypeface).SKTypeface.PostScriptName != "DejaVuSans",
                        "DejaVu Sans has an installed oblique face");

                    Assert.Equal(FontSimulations.Oblique, italic.FontSimulations);

                    AssertSlantedWhenDrawn(italic);
                }
            }
        }

        [MacOSFact("macOS specific font")]
        public void Should_Not_Report_A_Platform_Simulation_For_A_Face_Whose_Traits_Disagree_With_Its_OS2_Table()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    // Apple Chancery is designed italic, while its OS/2 table sets neither the italic
                    // nor the oblique bit. CoreText takes the slant from the face's traits and never
                    // simulates inside a typeface.
                    Assert.True(FontManager.Current.TryGetGlyphTypeface(
                        new Typeface("Apple Chancery", FontStyle.Italic, FontWeight.Normal), out var italic));

                    Assert.Equal("Apple Chancery", italic.FamilyName);
                    Assert.Equal(SKFontStyleSlant.Italic,
                        ((SkiaTypeface)italic.PlatformTypeface).SKTypeface.FontStyle.Slant);
                    Assert.Equal(FontSimulations.None, italic.FontSimulations);
                }
            }
        }

        [Win32Fact("Windows specific font")]
        public void Should_Get_An_Upright_SemiBold_Font_After_Matching_A_Simulated_Italic_Font()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    // Tahoma has a regular and a bold face only; DirectWrite answers an italic
                    // request with the regular face slanted inside the typeface.
                    Assert.True(FontManager.Current.TryGetGlyphTypeface(
                        new Typeface("Tahoma", FontStyle.Italic, FontWeight.Normal), out var italic));

                    Assert.Equal(FontSimulations.Oblique, italic.FontSimulations);

                    Assert.True(FontManager.Current.TryGetGlyphTypeface(
                        new Typeface("Tahoma", FontStyle.Normal, FontWeight.SemiBold), out var semiBold));

                    Assert.Equal("Tahoma", semiBold.FamilyName);
                    Assert.Equal(FontStyle.Normal, semiBold.Style);
                    Assert.Equal(FontSimulations.None, semiBold.FontSimulations & FontSimulations.Oblique);
                    Assert.Equal(SKFontStyleSlant.Upright,
                        ((SkiaTypeface)semiBold.PlatformTypeface).SKTypeface.FontStyle.Slant);
                }
            }
        }

        [Win32Theory("Windows specific font")]
        [InlineData(FontStyle.Normal, FontWeight.Bold, FontSimulations.Bold)]
        [InlineData(FontStyle.Italic, FontWeight.Normal, FontSimulations.Oblique)]
        [InlineData(FontStyle.Italic, FontWeight.Bold, FontSimulations.Bold | FontSimulations.Oblique)]
        public void Should_Simulate_A_Colour_Emoji_Character_Fallback_On_The_Designed_Face(FontStyle style,
            FontWeight weight, FontSimulations expectedSimulations)
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    const int grinningFace = 0x1F600;

                    Assert.True(FontManager.Current.TryMatchCharacter(grinningFace, style, weight, FontStretch.Normal,
                        null, null, out var match));

                    var glyphTypeface = match.GlyphTypeface;
                    var skTypeface = ((SkiaTypeface)glyphTypeface.PlatformTypeface).SKTypeface;

                    Assert.Equal("Segoe UI Emoji", glyphTypeface.FamilyName);

                    // Segoe UI Emoji has a single regular face. The simulations are applied when its
                    // outline glyphs are drawn, so the typeface itself is the face as designed; a
                    // weight or slant it reports would be a simulation DirectWrite applies to every
                    // glyph, colour glyphs included.
                    Assert.Equal(expectedSimulations, glyphTypeface.FontSimulations);
                    Assert.Equal((int)FontWeight.Normal, skTypeface.FontWeight);
                    Assert.Equal(SKFontStyleSlant.Upright, skTypeface.FontStyle.Slant);
                }
            }
        }

        [Win32Fact("Windows specific font")]
        public void Oblique_Simulation_Should_Slant_Glyph_Outlines()
        {
            using (TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(), systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    Assert.True(FontManager.Current.TryMatchCharacter('こ', FontStyle.Italic, FontWeight.Normal, FontStretch.Normal, null, null, out var italicTypeface));
                    Assert.True(FontManager.Current.TryMatchCharacter('こ', FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, null, null, out var regularTypeface));

                    var italic = GetOutlineBounds(italicTypeface.GlyphTypeface, 'こ');
                    var regular = GetOutlineBounds(regularTypeface.GlyphTypeface, 'こ');

                    // A slant keeps the ink's height and moves its upper part right in proportion
                    // to the height above the baseline, so the ink widens by a share of its height.
                    Assert.Equal(regular.Height, italic.Height, 1);
                    Assert.True(italic.Width > regular.Width + 0.1 * regular.Height,
                        $"Oblique ink {italic} is not slanted against upright ink {regular}.");
                }
            }

            static Rect GetOutlineBounds(GlyphTypeface glyphTypeface, char character)
            {
                Assert.True(glyphTypeface.CharacterToGlyphMap.TryGetGlyph(character, out var glyph));

                var glyphRun = new GlyphRun(glyphTypeface, 100, new[] { character }.AsMemory(), new[] { glyph });

                return new PlatformRenderInterface().BuildGlyphRunGeometry(glyphRun).Bounds;
            }
        }

        [Fact]
        public void Should_Fallback_When_Font_Family_Is_Empty()
        {
            using (TextTestApplication.Start(
                TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider())))
            {
                using (AvaloniaLocator.EnterScope())
                {
                    var typeface = new Typeface(string.Empty);
                    Assert.NotNull(typeface.FontFamily);
                }
            }
        }

        [Fact]
        public void TryGetGlyphTypeface_Should_Return_False_For_Font_Without_Supported_Cmap()
        {
            const string fontUri = "resm:Avalonia.Skia.UnitTests.Fonts.TestFontNoCmap412.ttf?assembly=Avalonia.Skia.UnitTests#TestFontNoCmap412";

            using var app = TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider()));
            using var scope = AvaloniaLocator.EnterScope();

            // Skia can load the font
            AssertCanCreatePlatformTypeface();

            // But Avalonia can't, because it has no supported cmap subtable
            AssertCannotCreateGlyphTypeface();

            void AssertCanCreatePlatformTypeface()
            {
                var assetLoader = AvaloniaLocator.Current.GetRequiredService<IAssetLoader>();

                using var stream = assetLoader.Open(new Uri(fontUri));

                using var skTypeface = SKTypeface.FromStream(stream);

                Assert.NotNull(skTypeface);
                Assert.Equal("TestFontNoCmap412", skTypeface.FamilyName);
            }

            void AssertCannotCreateGlyphTypeface()
            {
                string? loggedTemplate = null;
                object?[] loggedValues = [];

                using var logSinkScope = TestLogSink.Start((level, area, _, template, values) =>
                {
                    if (level == LogEventLevel.Warning && area == LogArea.Fonts)
                    {
                        loggedTemplate = template;
                        loggedValues = values;
                    }
                });

                Assert.False(FontManager.Current.TryGetGlyphTypeface(new Typeface(fontUri), out _));
                Assert.Equal(loggedTemplate, "Could not create glyph typeface from font memory with simulations {Simulations}: {Exception}");
                Assert.Equal(2, loggedValues.Length);
                Assert.Equal("No suitable cmap subtable found.", Assert.IsType<InvalidOperationException>(loggedValues[1]).Message);
            }
        }

        [Theory]
        [InlineData(FontWeight.Normal, "Inter")]
        [InlineData(FontWeight.Bold, "Inter")]
        [InlineData(FontWeight.SemiBold, "Inter SemiBold")]
        [InlineData(FontWeight.SemiLight, "Inter Light")]
        public void TryMatchCharacter_Should_Return_Correct_Weight(FontWeight requestedWeight, string expectedFamilyName)
        {
            using var app = TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider()));
            using var scope = AvaloniaLocator.EnterScope();

            FontManager.Current.AddFontCollection(new InterFontCollection());

            Assert.True(FontManager.Current.TryMatchCharacter(
                'A', FontStyle.Normal, requestedWeight, FontStretch.Normal, new FontFamily("fonts:Inter#Inter"), null, out var typeface));

            Assert.NotNull(typeface);
            Assert.Equal(expectedFamilyName, typeface.GlyphTypeface.FamilyName);
            Assert.Equal(requestedWeight, typeface.Weight);
        }

        [Theory]
        [InlineData(FontStretch.Normal)]
        [InlineData(FontStretch.Condensed)]
        [InlineData(FontStretch.Expanded)]
        [InlineData(FontStretch.SemiCondensed)]
        [InlineData(FontStretch.SemiExpanded)]
        public void TryMatchCharacter_Should_Return_Correct_Stretch(FontStretch requestedStretch)
        {
            using var app = TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new SkiaFontProvider()));
            using var scope = AvaloniaLocator.EnterScope();

            FontManager.Current.AddFontCollection(new InterFontCollection());

            Assert.True(FontManager.Current.TryMatchCharacter(
                'A', FontStyle.Normal, FontWeight.Normal, requestedStretch, new FontFamily("fonts:Inter#Inter"), null, out var typeface));

            Assert.NotNull(typeface);
            Assert.Equal("Inter", typeface.GlyphTypeface.FamilyName);
            Assert.Equal(requestedStretch, typeface.Stretch);
        }

        [Fact]
        public void TryGetGlyphTypeface_Should_Use_Perfect_Match_In_Collection_Before_Nearest_Match()
        {
            using var app = TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: new CustomFontManagerImpl()));
            using var scope = AvaloniaLocator.EnterScope();

            // Load bold font (Inter-Bold.ttf) first
            Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("Inter", FontStyle.Normal, FontWeight.Bold), out var boldGlyphTypeface));
            Assert.NotNull(boldGlyphTypeface);
            Assert.Equal("Inter", boldGlyphTypeface.FamilyName);
            Assert.Equal(FontWeight.Bold, boldGlyphTypeface.Weight);

            // Normal font (Inter-Regular.ttf) should be loaded since it's a perfect match, instead of falling back
            Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("Inter", FontStyle.Normal, FontWeight.Normal), out var regularGlyphTypeface));
            Assert.NotNull(regularGlyphTypeface);
            Assert.NotSame(regularGlyphTypeface, boldGlyphTypeface);
            Assert.Equal("Inter", regularGlyphTypeface.FamilyName);
            Assert.Equal(FontWeight.Normal, regularGlyphTypeface.Weight);

            // Nearest match should still work (650 falls back to 700 Bold)
            Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("Inter", FontStyle.Normal, (FontWeight)650), out var nearestMatchTypeface));
            Assert.Same(boldGlyphTypeface, nearestMatchTypeface);
        }

        [Fact]
        public void TryGetGlyphTypeface_Should_Cache_Matched_GlyphTypeface_Under_Requested_FamilyName()
        {
            var fontManagerImpl = new FamilyRemappingFontManagerImpl("NotInstalled", "Noto Mono");
            using var app = TextTestApplication.Start(TestServices.MockPlatformRenderInterface.With(systemFontProvider: fontManagerImpl));

            // "NotInstalled" is not installed, so the platform substitutes it with a different
            // family ("Noto Mono"), much like requesting "Arial" yields "Liberation Sans" on some Linux distributions.
            Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("NotInstalled"), out var first));
            Assert.Equal("Noto Mono", first.FamilyName);

            // The substitute should now be cached under the requested "NotInstalled" name, so a second
            // lookup must resolve from the cache instead of asking the platform again.
            Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface("NotInstalled"), out var second));
            Assert.Same(first, second);
            Assert.Equal(1, fontManagerImpl.RequestedFamilyCreateCount);
        }

        /// <summary>
        /// A font provider whose every by-name lookup resolves to a single matched font whose
        /// family name differs from the requested one.
        /// </summary>
        private sealed class FamilyRemappingFontManagerImpl(string requestedFamilyName, string matchedFamilyName)
            : ISystemFontProvider
        {
            private StaticFontProvider? _inner;

            public int RequestedFamilyCreateCount { get; private set; }

            public bool TryGetDefaultFontFace([NotNullWhen(true)] out SystemFontFace? face)
                => GetInner().TryGetDefaultFontFace(out face);

            public IReadOnlyList<string> GetFontFamilyNames() => new[] { matchedFamilyName };

            public bool TryMatchFamily(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
                [NotNullWhen(true)] out SystemFontFace? match)
            {
                if (string.Equals(familyName, requestedFamilyName, StringComparison.OrdinalIgnoreCase))
                    RequestedFamilyCreateCount++;

                // Every lookup substitutes the matched family, like platform font systems do for
                // unknown families on some systems.
                return GetInner().TryMatchFamily(matchedFamilyName, style, weight, stretch, out match);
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

            public void Dispose() => _inner?.Dispose();

            private StaticFontProvider GetInner()
            {
                return _inner ??= new StaticFontProvider(new Uri(s_fontUri))
                {
                    DefaultFamilyName = matchedFamilyName,
                };
            }
        }
    }
}
