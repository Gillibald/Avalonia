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
    /// Where sbix images land and what the records that refer to another glyph draw. The expected
    /// positions follow the OpenType sbix chapter and CoreText: the image's lower left corner sits at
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

        [Theory]
        [InlineData("flip", true)]
        [InlineData("dupe", false)]
        public void A_Reference_Draws_The_Other_Glyphs_Image_At_Its_Own_Outline(string type, bool mirrored)
        {
            using var scope = TextTestApplication.Enter();

            var font = LoadInter(out var probe);
            var target = probe.CharacterToGlyphMap['H'];
            var glyph = probe.CharacterToGlyphMap['g'];
            var (bearing, yMin) = GetOutlineCorner(font, glyph);

            // CoreText takes the origin offsets of the record that holds the image and ignores those
            // of the record that refers to it.
            var typeface = WithRecords(font, probe,
                (target, Png(5, 3)), (glyph, Reference(type, target, 9, 9)));

            Assert.True(typeface.BitmapSource!.HasGlyphImage(glyph), "the reference has no image");

            var placement = AssertPlacement(typeface, glyph, bearing + 5, yMin + 3);

            // The image is red on the left half and blue on the right half.
            Assert.Equal(mirrored ? SKColors.Blue : SKColors.Red, PixelAt(placement.Bitmap, 1, 1));
            Assert.Equal(mirrored ? SKColors.Red : SKColors.Blue, PixelAt(placement.Bitmap, ImageWidth - 2, 1));
        }

        [Fact]
        public void A_Mirrored_Glyph_Leaves_The_Image_It_Refers_To_As_It_Is()
        {
            using var scope = TextTestApplication.Enter();

            var font = LoadInter(out var probe);
            var target = probe.CharacterToGlyphMap['H'];
            var glyph = probe.CharacterToGlyphMap['g'];

            var typeface = WithRecords(font, probe,
                (target, Png(0, 0)), (glyph, Reference("flip", target, 0, 0)));

            Assert.True(TryPlace(typeface, glyph, out _));
            Assert.True(TryPlace(typeface, target, out var placement));
            Assert.Equal(SKColors.Red, PixelAt(placement.Bitmap, 1, 1));
        }

        [Theory]
        [InlineData("flip", "flip")]
        [InlineData("flip", "dupe")]
        [InlineData("dupe", "flip")]
        public void A_Reference_To_A_Reference_Has_No_Image(string outer, string inner)
        {
            using var scope = TextTestApplication.Enter();

            var font = LoadInter(out var probe);
            var target = probe.CharacterToGlyphMap['H'];
            var middle = probe.CharacterToGlyphMap['g'];
            var glyph = probe.CharacterToGlyphMap['j'];

            var typeface = WithRecords(font, probe, (target, Png(0, 0)),
                (middle, Reference(inner, target, 0, 0)), (glyph, Reference(outer, middle, 0, 0)));

            Assert.False(TryPlace(typeface, glyph, out _));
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

        private static SKColor PixelAt(DecodedGlyphBitmap bitmap, int x, int y)
        {
            var i = (y * bitmap.Width + x) * 4;

            return new SKColor(bitmap.Bgra[i + 2], bitmap.Bgra[i + 1], bitmap.Bgra[i], bitmap.Bgra[i + 3]);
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

        private static byte[] Reference(string type, ushort target, short offsetX, short offsetY)
            => new BigEndianBuffer().Int16(offsetX).Int16(offsetY).Tag(type).UInt16(target).ToArray();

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
