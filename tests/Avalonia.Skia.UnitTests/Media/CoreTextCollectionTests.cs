using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    public class CoreTextCollectionTests
    {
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
