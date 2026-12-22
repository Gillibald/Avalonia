#nullable enable

using System;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.UnitTests;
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
    }
}
