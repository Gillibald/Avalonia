#nullable enable

using System;
using System.Buffers.Binary;
using System.IO;
using Avalonia.Media.Fonts;
using SkiaSharp;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    public class StandaloneFontDataTests
    {
        [Fact]
        public void Skia_Should_Load_A_Collection_Face_Mapped_As_The_First()
        {
            var first = ReadAsset("Inter-Regular.ttf");
            var second = ReadAsset("NotoSansTamil-Regular.ttf");
            var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".ttc");

            File.WriteAllBytes(path, BuildCollection(first, second));

            try
            {
                Assert.True(SfntFace.TryLoad(path, 1, out var face));

                using (face)
                {
                    Assert.True(face.TryMapAsFirstFace(out var memory));

                    using (memory)
                    {
                        using var data = SKData.CreateCopy(memory.Memory.Span);
                        using var expectedData = SKData.CreateCopy(second);
                        using var actual = SKTypeface.FromData(data);
                        using var expected = SKTypeface.FromData(expectedData);

                        AssertSameOutlines(expected, actual);
                    }
                }
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Theory]
        [InlineData("Inter-Regular.ttf")]
        [InlineData("NotoSansTamil-Regular.ttf")]
        public void Skia_Should_Load_A_Face_Written_As_A_Standalone_Font(string name)
        {
            var font = ReadAsset(name);

            Assert.True(SfntFace.TryLoad(new MemoryStream(font), 0, out var face));

            using (face)
            {
                Assert.True(face.TryCreateStandaloneFontData(out var standalone));

                using var expectedData = SKData.CreateCopy(font);
                using var actualData = SKData.CreateCopy(standalone);
                using var expected = SKTypeface.FromData(expectedData);
                using var actual = SKTypeface.FromData(actualData);

                AssertSameOutlines(expected, actual);
            }
        }

        private static void AssertSameOutlines(SKTypeface expected, SKTypeface? actual)
        {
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

        private static byte[] ReadAsset(string name)
        {
            using var source = typeof(StandaloneFontDataTests).Assembly
                .GetManifestResourceStream("Avalonia.Skia.UnitTests.Assets." + name)!;
            using var buffer = new MemoryStream();

            source.CopyTo(buffer);

            return buffer.ToArray();
        }

        private static byte[] BuildCollection(params byte[][] fonts)
        {
            var header = 12 + 4 * fonts.Length;
            using var result = new MemoryStream();

            result.Write(new byte[header]);

            var offsets = new int[fonts.Length];

            for (var i = 0; i < fonts.Length; i++)
            {
                result.SetLength((result.Length + 3) & ~3L);
                result.Position = result.Length;
                offsets[i] = (int)result.Length;
                result.Write(fonts[i]);
            }

            var data = result.ToArray();

            BinaryPrimitives.WriteUInt32BigEndian(data, 0x74746366); // 'ttcf'
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), 0x00010000);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), (uint)fonts.Length);

            for (var i = 0; i < fonts.Length; i++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12 + 4 * i), (uint)offsets[i]);

                // Table offsets are absolute file offsets, in collections as well.
                var numTables = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offsets[i] + 4));

                for (var table = 0; table < numTables; table++)
                {
                    var record = data.AsSpan(offsets[i] + 12 + table * 16 + 8);

                    BinaryPrimitives.WriteUInt32BigEndian(record,
                        BinaryPrimitives.ReadUInt32BigEndian(record) + (uint)offsets[i]);
                }
            }

            return data;
        }
    }
}
