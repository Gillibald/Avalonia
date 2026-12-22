#nullable enable

using System.IO;
using Avalonia.Media.Fonts;
using SkiaSharp;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    public class StandaloneFontDataTests
    {
        [Theory]
        [InlineData("Inter-Regular.ttf")]
        [InlineData("NotoSansTamil-Regular.ttf")]
        public void Skia_Should_Load_A_Face_Written_As_A_Standalone_Font(string name)
        {
            using var source = typeof(StandaloneFontDataTests).Assembly
                .GetManifestResourceStream("Avalonia.Skia.UnitTests.Assets." + name)!;
            using var buffer = new MemoryStream();

            source.CopyTo(buffer);

            Assert.True(SfntFace.TryLoad(new MemoryStream(buffer.ToArray()), 0, out var face));

            using (face)
            {
                Assert.True(face.TryCreateStandaloneFontData(out var standalone));

                using var expectedData = SKData.CreateCopy(buffer.ToArray());
                using var actualData = SKData.CreateCopy(standalone);
                using var expected = SKTypeface.FromData(expectedData);
                using var actual = SKTypeface.FromData(actualData);

                Assert.NotNull(actual);
                Assert.Equal(expected.FamilyName, actual.FamilyName);
                Assert.Equal(expected.GlyphCount, actual.GlyphCount);

                using var expectedFont = new SKFont(expected, 100);
                using var actualFont = new SKFont(actual, 100);

                for (ushort glyph = 0; glyph < 100; glyph++)
                {
                    using var expectedPath = expectedFont.GetGlyphPath(glyph);
                    using var actualPath = actualFont.GetGlyphPath(glyph);

                    Assert.Equal(expectedPath?.ToSvgPathData(), actualPath?.ToSvgPathData());
                }
            }
        }
    }
}
