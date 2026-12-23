using System;
using System.IO;
using System.Collections.Generic;
using Avalonia.Media;
using Avalonia.Media.Fonts.Rasterization;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.Skia.Helpers;
using Avalonia.UnitTests;
using SkiaSharp;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    /// <summary>
    /// CBDT strike bitmaps through the managed mask path: decoded via the registered Skia
    /// decoder and composed server-side into the run mask, with outline fallback preserved
    /// for glyphs the strike does not cover.
    /// </summary>
    public class BitmapGlyphRenderingTests
    {
        [Fact]
        public void Strike_Bitmaps_Compose_Into_The_Run_Mask()
        {
            using var scope = CreateEnvironment();
            var typeface = CreateBitmapTypeface(out var bitmapGlyph, out var plainGlyph);

            var run = CreateRun(typeface, new[] { plainGlyph, bitmapGlyph }, emSize: 32);

            var info = new SKImageInfo(120, 56, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);
            using var context = (DrawingContextImpl)DrawingContextHelper.WrapSkiaCanvas(canvas, new Vector(96, 96));

            canvas.Clear(SKColors.White);

            Assert.True(MaskGlyphRunRenderer.TryDraw(context, (ManagedGlyphRunImpl)run, Brushes.Black, TextRenderingMode.Antialias),
                "the mask path rejected a bitmap-strike draw");

            var pixels = bitmap.GetPixelSpan();
            var green = 0;
            var black = 0;

            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 1] > 150 && pixels[i + 2] < 100 && pixels[i] < 100)
                {
                    green++;
                }
                else if (pixels[i] < 60 && pixels[i + 1] < 60 && pixels[i + 2] < 60 && pixels[i + 3] == 255)
                {
                    black++;
                }
            }

            // The strike image is solid green (decoded and blitted at the pen), the neighboring
            // outline glyph renders black through the ordinary mask path in the same run.
            Assert.True(green > 20, $"expected green strike pixels, found {green}");
            Assert.True(black > 8, $"expected black outline pixels, found {black}");
        }

        [Fact]
        public void Backend_Mode_Splits_Bitmap_Glyphs_Through_Our_Drawings()
        {
            using var scope = CreateEnvironment(managed: false);
            var typeface = CreateBitmapTypeface(out var bitmapGlyph, out _);

            var run = new GlyphRun(typeface, 32, default,
                new List<GlyphInfo> { new(bitmapGlyph, 0, 24) }, new Point(8, 40));

            var info = new SKImageInfo(72, 56, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);
            using var contextImpl = (DrawingContextImpl)DrawingContextHelper.WrapSkiaCanvas(canvas, new Vector(96, 96));
            using var context = new PlatformDrawingContext(contextImpl, ownsImpl: false);

            canvas.Clear(SKColors.White);

            Assert.True(ColorGlyphRunSplitter.TryDraw(context, run, Brushes.Black),
                "backend mode declined a bitmap-strike run");

            var pixels = bitmap.GetPixelSpan();
            var green = 0;

            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 1] > 150 && pixels[i + 2] < 100 && pixels[i] < 100)
                {
                    green++;
                }
            }

            Assert.True(green > 20, $"expected green strike pixels via the drawing, found {green}");
        }

        [Fact]
        public void PixelSize_Selects_The_Strike_And_The_Drawing_Reports_Font_Unit_Bounds()
        {
            using var scope = CreateEnvironment();
            var typeface = CreateBitmapTypeface(out var bitmapGlyph, out _);

            var drawing = typeface.GetGlyphDrawing(bitmapGlyph, new GlyphDrawingOptions { PixelSize = 32 });

            Assert.NotNull(drawing);
            Assert.Equal(GlyphDrawingType.Bitmap, drawing!.Type);

            // 16px image in a 32ppem strike spans half the em, in font design units.
            var expected = typeface.Metrics.DesignEmHeight / 2.0;
            Assert.Equal(expected, drawing.Bounds.Width, 1);
        }

        [Fact]
        public void Compose_Decodes_Each_Strike_Glyph_Once()
        {
            using var scope = TextTestApplication.Enter();

            var counting = new CountingDecoder(new SkiaBitmapGlyphDecoder());
            AvaloniaLocator.CurrentMutable
                .Bind<IPlatformRenderInterface>().ToConstant(new DecodingRenderInterface(counting));

            var typeface = CreateBitmapTypeface(out var bitmapGlyph, out var plainGlyph);
            var run = CreateRun(typeface, new[] { plainGlyph, bitmapGlyph }, emSize: 32);

            var info = new SKImageInfo(120, 56, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);
            using var context = (DrawingContextImpl)DrawingContextHelper.WrapSkiaCanvas(canvas, new Vector(96, 96));

            // Two different tints force two composes; the decoded pixels memoise on the table.
            MaskGlyphRunRenderer.TryDraw(context, (ManagedGlyphRunImpl)run, Brushes.Black, TextRenderingMode.Antialias);
            MaskGlyphRunRenderer.TryDraw(context, (ManagedGlyphRunImpl)run, Brushes.Red, TextRenderingMode.Antialias);

            Assert.Equal(1, counting.Decodes);
            run.Dispose();
        }

        [Fact]
        public void Sbix_Strikes_Render_With_Y_Up_Origin_Placement()
        {
            using var scope = CreateEnvironment();
            var typeface = CreateSbixTypeface(out var bitmapGlyph);

            var run = CreateRun(typeface, new[] { bitmapGlyph }, emSize: 32);

            var info = new SKImageInfo(72, 56, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);
            using var context = (DrawingContextImpl)DrawingContextHelper.WrapSkiaCanvas(canvas, new Vector(96, 96));

            canvas.Clear(SKColors.White);

            Assert.True(MaskGlyphRunRenderer.TryDraw(context, (ManagedGlyphRunImpl)run, Brushes.Black, TextRenderingMode.Antialias));

            var pixels = bitmap.GetPixelSpan();
            var greenAbove = 0;
            var greenBelow = 0;

            for (var y = 0; y < info.Height; y++)
            {
                for (var x = 0; x < info.Width; x++)
                {
                    var i = (y * info.Width + x) * 4;

                    if (pixels[i + 1] > 150 && pixels[i + 2] < 100 && pixels[i] < 100)
                    {
                        if (y < 40)
                        {
                            greenAbove++;
                        }
                        else
                        {
                            greenBelow++;
                        }
                    }
                }
            }

            // sbix origin offsets are y-up from the pen: with originOffsetY = 0 the image's
            // bottom sits on the baseline (pen y = 40), so all ink lands above it.
            Assert.True(greenAbove > 20, $"expected green sbix pixels above the baseline, found {greenAbove}");
            Assert.Equal(0, greenBelow);

            run.Dispose();
        }

        [Fact]
        public void A_Glyph_The_Selected_Strike_Lacks_Composes_From_The_Next_Strike_That_Holds_It()
        {
            using var scope = CreateEnvironment();

            // At 30 px the 40 ppem strike is selected, and it has no record for the glyph; the
            // 80 ppem strike's full-em image, scaled to 30 px, sits on the baseline at the pen.
            var typeface = BackendBitmapStrikeTests.CreateIncompleteSbixTypeface(out var bitmapGlyph);
            var run = CreateRun(typeface, new[] { bitmapGlyph }, emSize: 30);

            var info = new SKImageInfo(72, 56, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);
            using var context = (DrawingContextImpl)DrawingContextHelper.WrapSkiaCanvas(canvas, new Vector(96, 96));

            canvas.Clear(SKColors.White);

            Assert.True(MaskGlyphRunRenderer.TryDraw(context, (ManagedGlyphRunImpl)run, Brushes.Black, TextRenderingMode.Antialias));

            var pixels = bitmap.GetPixelSpan();
            var inked = 0;

            for (var y = 10; y < 40; y++)
            {
                for (var x = 8; x < 38; x++)
                {
                    var i = (y * info.Width + x) * 4;

                    // The strike's red channel is a constant 60; white background has 255.
                    if (pixels[i + 2] < 100)
                    {
                        inked++;
                    }
                }
            }

            Assert.True(inked > 30 * 30 * 9 / 10, $"expected the strike image in the em box, found {inked} inked pixels");

            run.Dispose();
        }

        [Fact]
        public void Jpeg_Sbix_Records_Decode_Through_The_Seam()
        {
            using var scope = CreateEnvironment();

            // Format capability lives with the decoder: Skia's codec handles 'jpg ' records
            // today; 'tiff' would take the same route once a TIFF-capable decoder (the
            // universal bitmap infrastructure) owns the binding.
            using var source = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
            source.Erase(SKColors.Lime);
            using var image = SKImage.FromBitmap(source);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 95);

            var typeface = CreateSbixTypeface(out var bitmapGlyph, "jpg ", encoded.ToArray());
            var run = CreateRun(typeface, new[] { bitmapGlyph }, emSize: 32);

            var info = new SKImageInfo(72, 56, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using var canvas = new SKCanvas(bitmap);
            using var context = (DrawingContextImpl)DrawingContextHelper.WrapSkiaCanvas(canvas, new Vector(96, 96));

            canvas.Clear(SKColors.White);
            Assert.True(MaskGlyphRunRenderer.TryDraw(context, (ManagedGlyphRunImpl)run, Brushes.Black, TextRenderingMode.Antialias));

            var pixels = bitmap.GetPixelSpan();
            var green = 0;

            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 1] > 150 && pixels[i + 2] < 120 && pixels[i] < 120)
                {
                    green++;
                }
            }

            Assert.True(green > 20, $"expected green jpeg pixels, found {green}");
            run.Dispose();
        }

        internal static GlyphTypeface CreateSbixTypeface(out ushort bitmapGlyph,
            string graphicType = "png ", byte[]? imageBytes = null)
        {
            var font = SyntheticFont.FromBytes(LoadFontBytes("Inter-Regular.ttf"));
            var probe = font.TryCreateGlyphTypeface();
            Assert.NotNull(probe);

            bitmapGlyph = probe!.CharacterToGlyphMap['H'];
            var glyphCount = probe.GlyphCount;
            var png = imageBytes ?? EncodeSolidPng(16, 16, SKColors.Lime);

            // sbix: header + one 32ppem strike; per-glyph offsets relative to the strike start,
            // one 'png ' record for the target glyph (originOffsetX/Y = 0).
            var strikeHeaderSize = 4 + (glyphCount + 1) * 4;
            var recordSize = 8 + png.Length;

            var sbix = new BigEndianBuffer();
            sbix.UInt16(1).UInt16(0).UInt32(1).UInt32(12);

            sbix.UInt16(32).UInt16(72);

            for (ushort g = 0; g <= glyphCount; g++)
            {
                var offset = g <= bitmapGlyph ? strikeHeaderSize : strikeHeaderSize + recordSize;
                sbix.UInt32((uint)offset);
            }

            sbix.Int16(0).Int16(0);
            foreach (var c in graphicType) sbix.UInt8((byte)c);
            foreach (var b in png) sbix.UInt8(b);

            // An sbix image starts at the side bearing of the glyph's outline; without one it starts at the pen.
            var grafted = font.Replace("sbix", sbix.ToArray()).PatchUInt16("hmtx", bitmapGlyph * 4 + 2, 0).ToBytes();

            using var skData = SKData.CreateCopy(grafted);
            var skTypeface = SKTypeface.FromData(skData);
            Assert.NotNull(skTypeface);

            var typeface = TestGlyphTypefaces.FromSKTypeface(skTypeface!);
            Assert.Null(typeface.BitmapTable);
            Assert.NotNull(typeface.BitmapSource);
            return typeface;
        }

        private sealed class CountingDecoder : IBitmapGlyphDecoder
        {
            private readonly IBitmapGlyphDecoder _inner;

            public CountingDecoder(IBitmapGlyphDecoder inner) => _inner = inner;

            public int Decodes { get; private set; }

            public bool TryDecode(ReadOnlyMemory<byte> encoded, out DecodedGlyphBitmap bitmap)
            {
                Decodes++;
                return _inner.TryDecode(encoded, out bitmap);
            }
        }

        internal static GlyphTypeface CreateBitmapTypeface(out ushort bitmapGlyph, out ushort plainGlyph)
        {
            var font = SyntheticFont.FromBytes(LoadFontBytes("Inter-Regular.ttf"));
            var probe = font.TryCreateGlyphTypeface();
            Assert.NotNull(probe);

            bitmapGlyph = probe!.CharacterToGlyphMap['H'];
            plainGlyph = probe.CharacterToGlyphMap['A'];

            // One 32px strike covering just the bitmap glyph, image format 17, real PNG bytes
            // (16x16 solid green) so the Skia decoder path runs for real.
            var png = EncodeSolidPng(16, 16, SKColors.Lime);

            var cbdt = new BigEndianBuffer();
            cbdt.UInt16(3).UInt16(0);
            cbdt.UInt8(16).UInt8(16).Int8(0).Int8(16).UInt8(18);
            cbdt.UInt32((uint)png.Length);
            foreach (var b in png) cbdt.UInt8(b);
            var imageLength = 5 + 4 + png.Length;

            const int header = 8;
            const int records = 48;
            var arrayOffset = header + records;

            var cblc = new BigEndianBuffer();
            cblc.UInt16(3).UInt16(0).UInt32(1);
            cblc.UInt32((uint)arrayOffset).UInt32(24).UInt32(1).UInt32(0);
            for (var i = 0; i < 24; i++) cblc.UInt8(0);
            cblc.UInt16(bitmapGlyph).UInt16(bitmapGlyph).UInt8(32).UInt8(32).UInt8(32).Int8(1);
            cblc.UInt16(bitmapGlyph).UInt16(bitmapGlyph).UInt32(8);
            cblc.UInt16(1).UInt16(17).UInt32(4);
            cblc.UInt32(0).UInt32((uint)imageLength);

            var grafted = font.Replace("CBLC", cblc.ToArray()).Replace("CBDT", cbdt.ToArray()).ToBytes();

            using var skData = SKData.CreateCopy(grafted);
            var skTypeface = SKTypeface.FromData(skData);
            Assert.NotNull(skTypeface);

            var typeface = TestGlyphTypefaces.FromSKTypeface(skTypeface!);
            Assert.NotNull(typeface.BitmapTable);
            return typeface;
        }

        private static byte[] EncodeSolidPng(int width, int height, SKColor color)
        {
            using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
            bitmap.Erase(color);
            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            return encoded.ToArray();
        }

        private static IGlyphRunImpl CreateRun(GlyphTypeface typeface, ushort[] glyphs, double emSize)
        {
            var scale = emSize / typeface.Metrics.DesignEmHeight;
            var infos = new List<GlyphInfo>();
            var cluster = 0;

            foreach (var glyph in glyphs)
            {
                typeface.TryGetGlyphMetrics(glyph, out var metrics);
                infos.Add(new GlyphInfo(glyph, cluster++, Math.Max(metrics.AdvanceWidth * scale, 20)));
            }

            return new ManagedGlyphRunImpl(typeface, emSize, infos, new Point(8, 40));
        }

        private static IDisposable CreateEnvironment(bool managed = true)
        {
            var scope = TextTestApplication.Enter();

            AvaloniaLocator.CurrentMutable
                .Bind<IPlatformRenderInterface>().ToConstant(new PlatformRenderInterface());

            // Managed is the framework default now, so backend-mode tests must opt out
            // explicitly rather than relying on unregistered options.
            AvaloniaLocator.CurrentMutable
                .Bind<GlyphRasterizationOptions>().ToConstant(new GlyphRasterizationOptions
                {
                    TextRasterizationMode = managed
                        ? TextRasterizationMode.Managed
                        : TextRasterizationMode.Backend,
                });

            return scope;
        }

        private static byte[] LoadFontBytes(string fileName)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);

            while (directory is not null && directory.Name != "tests")
            {
                directory = directory.Parent;
            }

            Assert.NotNull(directory);

            return File.ReadAllBytes(Path.Combine(directory!.FullName, "Avalonia.RenderTests", "Assets", fileName));
        }
    }
}
