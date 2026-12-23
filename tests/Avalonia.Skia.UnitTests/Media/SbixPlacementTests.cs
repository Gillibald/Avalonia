using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Media;
using Avalonia.Media.Fonts.Rasterization;
using Avalonia.Media.Fonts.Tables.Bitmaps;
using Avalonia.UnitTests;
using SkiaSharp;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    /// <summary>
    /// Where sbix images land. The expected positions follow the OpenType sbix chapter and CoreText: the image's lower left corner sits at
    /// the glyph's side bearing and the bottom of its outline box, moved by the record's origin offsets.
    /// </summary>
    public class SbixPlacementTests
    {
        private const int Ppem = 32;
        private const int ImageWidth = 16;
        private const int ImageHeight = 12;

        [Theory]
        [InlineData('H', 0, 0)]
        [InlineData('g', 0, 0)]
        [InlineData('g', 5, 0)]
        [InlineData('g', 0, -7)]
        [InlineData('j', 3, 4)]
        public void An_Image_Sits_On_The_Lower_Left_Corner_Of_The_Outline_Box(char character, short offsetX,
            short offsetY)
        {
            using var scope = TextTestApplication.Enter();

            var font = LoadInter(out var probe);
            var glyph = probe.CharacterToGlyphMap[character];
            var (bearing, yMin) = GetOutlineCorner(font, glyph);

            var typeface = WithRecords(font, probe, (glyph, Png(offsetX, offsetY)));

            AssertPlacement(typeface, glyph, bearing + offsetX, yMin + offsetY);
        }

        [Fact]
        public void The_Side_Bearing_Places_The_Image_Where_It_Differs_From_The_Outline_Box()
        {
            using var scope = TextTestApplication.Enter();

            var font = LoadInter(out var probe);
            var glyph = probe.CharacterToGlyphMap['H'];
            var yMin = GetOutlineCorner(font, glyph).YMin;

            font = WithLeftSideBearing(font, glyph, 400);

            var typeface = WithRecords(font, probe, (glyph, Png(0, 0)));

            AssertPlacement(typeface, glyph, 400f * Ppem / probe.Metrics.DesignEmHeight, yMin);
        }

        [Fact]
        public void A_Glyph_Without_An_Outline_Places_Its_Image_From_The_Pen()
        {
            using var scope = TextTestApplication.Enter();

            var font = LoadInter(out var probe);
            var glyph = probe.CharacterToGlyphMap[' '];

            font = WithLeftSideBearing(font, glyph, 400);

            var typeface = WithRecords(font, probe, (glyph, Png(3, -2)));

            AssertPlacement(typeface, glyph, 3, -2);
        }

        private static BitmapGlyphPlacement AssertPlacement(GlyphTypeface typeface, ushort glyph, float left, float bottom)
        {
            Assert.True(TryPlace(typeface, glyph, out var placement), "the glyph has no image");
            Assert.Equal(left, placement.Left, 3);
            Assert.Equal(-(bottom + ImageHeight), placement.Top, 3);

            var source = typeface.BitmapSource!;

            Assert.True(source.TryGetImageBounds(source.SelectStrike(Ppem), glyph, out var bounds));
            Assert.Equal(left, (float)bounds.X, 3);
            Assert.Equal(-(bottom + ImageHeight), (float)bounds.Y, 3);
            Assert.Equal(ImageWidth, (int)bounds.Width);
            Assert.Equal(ImageHeight, (int)bounds.Height);

            return placement;
        }

        private static bool TryPlace(GlyphTypeface typeface, ushort glyph, out BitmapGlyphPlacement placement)
        {
            var source = typeface.BitmapSource!;

            return source.TryGetPlacement(source.SelectStrike(Ppem), glyph, new SkiaBitmapGlyphDecoder(), out placement);
        }

        private static SyntheticFont LoadInter(out GlyphTypeface probe)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);

            while (directory is not null && directory.Name != "tests")
            {
                directory = directory.Parent;
            }

            var font = SyntheticFont.FromBytes(File.ReadAllBytes(
                Path.Combine(directory!.FullName, "Avalonia.RenderTests", "Assets", "Inter-Regular.ttf")));

            probe = font.CreateGlyphTypeface();

            return font;
        }

        /// <summary>The side bearing and the bottom of the outline box, in strike pixels.</summary>
        private static (float Bearing, float YMin) GetOutlineCorner(SyntheticFont font, ushort glyph)
        {
            var head = font.GetTable("head");
            var loca = font.GetTable("loca");
            var offset = ReadInt16(head, 50) == 0
                ? 2 * (ushort)ReadInt16(loca, glyph * 2)
                : (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(loca.AsSpan(glyph * 4));
            var scale = (float)Ppem / (ushort)ReadInt16(head, 18);

            return (ReadInt16(font.GetTable("hmtx"), BearingOffset(font, glyph)) * scale,
                ReadInt16(font.GetTable("glyf"), offset + 4) * scale);
        }

        private static SyntheticFont WithLeftSideBearing(SyntheticFont font, ushort glyph, short bearing)
            => font.PatchUInt16("hmtx", BearingOffset(font, glyph), (ushort)bearing);

        private static int BearingOffset(SyntheticFont font, ushort glyph)
        {
            var full = (ushort)ReadInt16(font.GetTable("hhea"), 34);

            return glyph < full ? glyph * 4 + 2 : full * 4 + (glyph - full) * 2;
        }

        private static short ReadInt16(byte[] table, int offset)
            => System.Buffers.Binary.BinaryPrimitives.ReadInt16BigEndian(table.AsSpan(offset));

        private static byte[] Png(short offsetX, short offsetY)
        {
            using var bitmap = new SKBitmap(new SKImageInfo(ImageWidth, ImageHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(bitmap);

            canvas.Clear(SKColors.Red);
            canvas.ClipRect(new SKRect(ImageWidth / 2, 0, ImageWidth, ImageHeight));
            canvas.Clear(SKColors.Blue);
            canvas.Flush();

            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);

            return new BigEndianBuffer().Int16(offsetX).Int16(offsetY).Tag("png ").Bytes(data.ToArray()).ToArray();
        }

        private static GlyphTypeface WithRecords(SyntheticFont font, GlyphTypeface probe,
            params (ushort Glyph, byte[] Record)[] records)
        {
            var byGlyph = new Dictionary<int, byte[]>();

            foreach (var (glyph, record) in records)
            {
                byGlyph.Add(glyph, record);
            }

            var sbix = new BigEndianBuffer();
            var body = new BigEndianBuffer();

            sbix.UInt16(1).UInt16(1).UInt32(1).UInt32(12).UInt16(Ppem).UInt16(72);

            for (var g = 0; g <= probe.GlyphCount; g++)
            {
                sbix.UInt32((uint)(4 + (probe.GlyphCount + 1) * 4 + body.Position));

                if (byGlyph.TryGetValue(g, out var record))
                {
                    body.Bytes(record);
                }
            }

            return font.Replace("sbix", sbix.Bytes(body.ToArray()).ToArray()).CreateGlyphTypeface();
        }
    }
}
