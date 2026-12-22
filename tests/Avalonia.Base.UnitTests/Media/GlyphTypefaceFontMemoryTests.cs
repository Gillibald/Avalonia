using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.UnitTests;
using Avalonia.Base.UnitTests.Media.Fonts;
using Xunit;

namespace Avalonia.Base.UnitTests.Media
{
    public class GlyphTypefaceFontMemoryTests
    {
        private const string InterFontUri = "resm:Avalonia.Base.UnitTests.Assets.Inter-Regular.ttf?assembly=Avalonia.Base.UnitTests";

        [Fact]
        public void Should_Create_GlyphTypeface_From_Font_Memory()
        {
            using var stream = SfntFaceTestHelper.OpenAsset(InterFontUri);

            Assert.True(SfntFace.TryLoad(stream, out var face));

            var glyphTypeface = new GlyphTypeface(face, FontSimulations.None, "Test", FontStyle.Normal, FontWeight.Normal);

            Assert.Equal("Inter", glyphTypeface.FamilyName);
            Assert.Same(face, glyphTypeface.FontMemory);
            Assert.Equal(FontWeight.Normal, glyphTypeface.Weight);
            Assert.Equal(FontStyle.Normal, glyphTypeface.Style);
            Assert.True(glyphTypeface.GlyphCount > 0);
        }

        [Fact]
        public void Simulations_Should_Be_Applied_To_Memory_Backed_GlyphTypeface()
        {
            using var stream = SfntFaceTestHelper.OpenAsset(InterFontUri);

            Assert.True(SfntFace.TryLoad(stream, out var face));

            var glyphTypeface = new GlyphTypeface(face, FontSimulations.Bold | FontSimulations.Oblique, "Test", FontStyle.Normal, FontWeight.Normal);

            Assert.Equal(FontWeight.Bold, glyphTypeface.Weight);
            Assert.Equal(FontStyle.Italic, glyphTypeface.Style);
            Assert.Equal(FontSimulations.Bold | FontSimulations.Oblique, glyphTypeface.FontSimulations);
        }

        [Fact]
        public void Dispose_Should_Cascade_To_Font_Memory()
        {
            using var stream = SfntFaceTestHelper.OpenAsset(InterFontUri);

            Assert.True(SfntFace.TryLoad(stream, out var face));

            var glyphTypeface = new GlyphTypeface(face, FontSimulations.None, "Test", FontStyle.Normal, FontWeight.Normal);

            glyphTypeface.Dispose();

            Assert.False(face.TryGetTable(new OpenTypeTag('n', 'a', 'm', 'e'), out _));
        }

        [Fact]
        public void PlatformTypeface_Should_Be_Created_By_Render_Interface()
        {
            using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
            {
                using var stream = SfntFaceTestHelper.OpenAsset(InterFontUri);

                Assert.True(SfntFace.TryLoad(stream, out var face));

                var glyphTypeface = new GlyphTypeface(face, FontSimulations.None, "Test", FontStyle.Normal, FontWeight.Normal);

                var platformTypeface = glyphTypeface.PlatformTypeface;

                Assert.NotNull(platformTypeface);
                Assert.Same(platformTypeface, glyphTypeface.PlatformTypeface);

                glyphTypeface.Dispose();

                // The cascade disposes the render typeface and the font memory.
                Assert.False(face.TryGetTable(new OpenTypeTag('n', 'a', 'm', 'e'), out _));
            }
        }
    }
}
