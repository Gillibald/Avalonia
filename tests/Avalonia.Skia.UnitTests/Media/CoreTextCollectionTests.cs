using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Media.TextFormatting.Unicode;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    public class CoreTextCollectionTests
    {
        [MacOSFact("Requires CoreText")]
        public void A_Face_Of_A_Collection_File_Past_The_First_Should_Be_Drawable()
        {
            using var application = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(),
                fontManagerImpl: new RasterInputProbe.Native(new CoreTextFontProvider())));

            Assert.True(FontManager.Current.SystemFonts.TryGetGlyphTypeface("Thonburi", FontStyle.Normal,
                FontWeight.Bold, FontStretch.Normal, out var glyphTypeface));

            // Skia loads only the first face of a collection file on macOS.
            Assert.NotEqual(0, Assert.IsType<SfntFace>(glyphTypeface.FontMemory).FaceIndex);

            var typeface = Assert.IsType<SkiaTypeface>(glyphTypeface.PlatformTypeface);
            var glyph = glyphTypeface.CharacterToGlyphMap[0x0E01];

            using var font = typeface.CreateSKFont(100);
            using var path = font.GetGlyphPath(glyph);

            Assert.NotEqual(0, glyph);
            Assert.False(path.IsEmpty);
        }

        [MacOSFact("Requires CoreText")]
        public void A_Character_Matched_In_The_System_Font_Should_Use_Its_Designed_Bold()
        {
            using var application = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(),
                fontManagerImpl: new RasterInputProbe.Native(new CoreTextFontProvider())));
            var collection = (FontCollectionBase)FontManager.Current.SystemFonts;

            Assert.True(collection.TryMatchCharacter(0x2192, FontStyle.Normal, FontWeight.Bold, FontStretch.Normal,
                null, null, Script.Unknown, out _, out var glyphTypeface));

            Assert.Equal(FontWeight.Bold, glyphTypeface!.Weight);
            Assert.Equal(FontSimulations.None, glyphTypeface.FontSimulations);
        }

        [MacOSFact("Requires CoreText")]
        public void A_Bold_Face_Whose_File_Declares_A_Regular_Weight_Should_Be_Used_Unsimulated()
        {
            using var application = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                renderInterface: new PlatformRenderInterface(),
                fontManagerImpl: new RasterInputProbe.Native(new CoreTextFontProvider())));
            var collection = FontManager.Current.SystemFonts;

            foreach (var familyName in new[] { "Bangla MN", "Corsiva Hebrew" })
            {
                // The regular face is loaded first, so it could answer the bold request from the cache.
                Assert.True(collection.TryGetGlyphTypeface(familyName, FontStyle.Normal, FontWeight.Normal,
                    FontStretch.Normal, out var regular));
                Assert.True(collection.TryGetGlyphTypeface(familyName, FontStyle.Normal, FontWeight.Bold,
                    FontStretch.Normal, out var bold));

                Assert.NotSame(regular, bold);
                Assert.Equal(FontWeight.Bold, bold.Weight);
                Assert.Equal(FontSimulations.None, bold.FontSimulations);
            }
        }
    }
}
