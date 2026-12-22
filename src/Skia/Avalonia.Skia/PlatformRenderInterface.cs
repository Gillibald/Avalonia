using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Media.Fonts.Rasterization;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Metal;
using Avalonia.OpenGL;
using Avalonia.Platform;
using Avalonia.Skia.Metal;
using Avalonia.Skia.Vulkan;
using Avalonia.Vulkan;
using SkiaSharp;

namespace Avalonia.Skia
{
    /// <summary>
    /// Skia platform render interface. It also decodes the embedded glyph images of bitmap fonts
    /// for managed glyph rasterization, through Skia's codecs.
    /// </summary>
    internal class PlatformRenderInterface : IPlatformRenderInterface, IBitmapGlyphDecoder
    {
        private readonly SkiaBitmapGlyphDecoder _bitmapGlyphDecoder = new();
        private readonly long? _maxResourceBytes;
        private readonly bool? _useStencilBuffers;
        private readonly bool _residentGlyphPages;

        /// <param name="maxResourceBytes">The GPU resource cache limit (<see cref="SkiaOptions.MaxGpuResourceSizeBytes"/>).</param>
        /// <param name="useStencilBuffers">See <see cref="SkiaOptions.UseStencilBuffers"/>.</param>
        /// <param name="residentGlyphPages">See <see cref="SkiaOptions.ResidentGlyphPages"/>.</param>
        public PlatformRenderInterface(long? maxResourceBytes = null, bool? useStencilBuffers = null,
            bool residentGlyphPages = true)
        {
            _maxResourceBytes = maxResourceBytes;
            _useStencilBuffers = useStencilBuffers;
            _residentGlyphPages = residentGlyphPages;
            DefaultPixelFormat = SKImageInfo.PlatformColorType.ToPixelFormat();
        }

        /// <inheritdoc/>
        public bool TryDecode(ReadOnlyMemory<byte> encoded, out DecodedGlyphBitmap bitmap)
            => _bitmapGlyphDecoder.TryDecode(encoded, out bitmap);


        public IPlatformRenderInterfaceContext CreateBackendContext(IPlatformGraphicsContext? graphicsContext)
        {
            if (graphicsContext == null)
                return new SkiaContext(null);
            if (graphicsContext is ISkiaGpu skiaGpu)
                return new SkiaContext(skiaGpu);
            if (graphicsContext is IGlContext gl)
                return new SkiaContext(new GlSkiaGpu(gl, _maxResourceBytes, _useStencilBuffers, _residentGlyphPages));
            if (graphicsContext is IMetalDevice metal)
                return new SkiaContext(new SkiaMetalGpu(metal, _maxResourceBytes, _useStencilBuffers, _residentGlyphPages));
            if (graphicsContext is IVulkanPlatformGraphicsContext vulkanContext)
                return new SkiaContext(new VulkanSkiaGpu(vulkanContext, _maxResourceBytes, _useStencilBuffers,
                    _residentGlyphPages));
            throw new ArgumentException("Graphics context of type is not supported");
        }

        public bool SupportsIndividualRoundRects => true;

        public AlphaFormat DefaultAlphaFormat => AlphaFormat.Premul;

        public PixelFormat DefaultPixelFormat { get; }

        public bool IsSupportedBitmapPixelFormat(PixelFormat format) =>
            format == PixelFormats.Rgb565
            || format == PixelFormats.Bgra8888
            || format == PixelFormats.Rgba8888;

        public bool SupportsRegions => true;
        public IPlatformRenderInterfaceRegion CreateRegion() => new SkiaRegionImpl();

        public IGeometryImpl CreateEllipseGeometry(Rect rect) => new EllipseGeometryImpl(rect);

        public IGeometryImpl CreateLineGeometry(Point p1, Point p2) => new LineGeometryImpl(p1, p2);

        public IGeometryImpl CreateRectangleGeometry(Rect rect) => new RectangleGeometryImpl(rect);

        public IStreamGeometryBuilder CreateStreamGeometryBuilder(IGeometryImpl? source)
            => new StreamGeometryBuilder(source);

        public IGeometryImpl CreateGeometryGroup(FillRule fillRule, IReadOnlyList<IGeometryImpl> children)
        {
            return new GeometryGroupImpl(fillRule, children);
        }

        public IGeometryImpl CreateCombinedGeometry(GeometryCombineMode combineMode, IGeometryImpl g1, IGeometryImpl g2)
        {
            return CombinedGeometryImpl.ForceCreate(combineMode, g1, g2);
        }

        public IPlatformTypeface CreateTypeface(GlyphTypeface glyphTypeface)
        {
            switch (glyphTypeface.FontMemory)
            {
                // The matched typeface draws the instance the platform applied inside it. Another
                // position of the font is not in it, so it is loaded like a font file.
                case SkiaFontMemory matched when matched.Face is null || glyphTypeface.VariationAxes.Count == 0 ||
                                                 glyphTypeface.VariationPosition.Equals(glyphTypeface.GetPlatformInstancePosition()):
                    return new SkiaTypeface(matched.MatchedTypeface, ownsTypeface: false);

                case SkiaFontMemory matched:
                    return new SkiaTypeface(CreateSKTypeface(matched.Face!));

                case SfntFace face:
                    return new SkiaTypeface(CreateSKTypeface(face));

                default:
                    throw new InvalidOperationException("The glyph typeface has no font data Skia can draw from.");
            }
        }

        private static SKTypeface CreateSKTypeface(SfntFace source)
        {
            // Skia reads the font data for as long as it uses the typeface, so the release callback
            // holds a reference to it.
            var face = source.Clone();

            if (!face.TryGetFontFileData(out var data, out var faceIndex))
            {
                face.Dispose();

                throw new InvalidOperationException("The font data has been disposed.");
            }

            if (CreateSKTypeface(data, faceIndex, face) is { } typeface)
            {
                return typeface;
            }

            // On macOS Skia creates a typeface only for the first face of a collection file, so the face is
            // made the first in a private view of the file.
            if (source.TryMapAsFirstFace(out var mapped) &&
                CreateSKTypeface(mapped.Memory, 0, mapped) is { } mappedTypeface)
            {
                return mappedTypeface;
            }

            // A font that was not loaded from a file is copied. The tables of one face are a font file of
            // their own.
            if (source.TryCreateStandaloneFontData(out var standalone) &&
                CreateSKTypeface(standalone, 0, null) is { } standaloneTypeface)
            {
                return standaloneTypeface;
            }

            throw new InvalidOperationException("Skia could not create a typeface from the font data.");
        }

        /// <summary>
        /// Creates a typeface that reads the font data in place. The owner is disposed when Skia no longer
        /// uses the data, also if it creates no typeface.
        /// </summary>
        private static unsafe SKTypeface? CreateSKTypeface(ReadOnlyMemory<byte> data, int faceIndex, IDisposable? owner)
        {
            var handle = data.Pin();

            using var skData = SKData.Create((IntPtr)handle.Pointer, data.Length, (_, _) =>
            {
                handle.Dispose();
                owner?.Dispose();
            });

            return SKTypeface.FromData(skData, faceIndex);
        }

        public IGeometryImpl BuildGlyphRunGeometry(GlyphRun glyphRun)
        {
            if (ManagedGlyphOutlines.AreRequired(glyphRun.GlyphTypeface) ||
                !glyphRun.GlyphTypeface.TryGetPlatformTypeface(out var platformTypeface))
            {
                return BuildManagedGlyphRunGeometry(glyphRun);
            }

            if (platformTypeface is not SkiaTypeface skiaTypeface)
            {
                throw new InvalidOperationException("PlatformImpl can't be null.");
            }

            var fontRenderingEmSize = (float)glyphRun.FontRenderingEmSize;

            using var skFont = skiaTypeface.CreateSKFont(fontRenderingEmSize, glyphRun.GlyphTypeface.FontSimulations);

            skFont.Hinting = SKFontHinting.None;

            SKPath path = new SKPath();

            var (currentX, currentY) = glyphRun.BaselineOrigin;

            for (var i = 0; i < glyphRun.GlyphInfos.Count; i++)
            {
                var glyph = glyphRun.GlyphInfos[i].GlyphIndex;
                var glyphPath = skFont.GetGlyphPath(glyph);

                if (glyphPath is not null && !glyphPath.IsEmpty)
                {
                    path.AddPath(glyphPath, (float)currentX, (float)currentY);
                }

                currentX += glyphRun.GlyphInfos[i].GlyphAdvance;
            }

            return new SimpleGeometryImpl(path, path);
        }

        private static IGeometryImpl BuildManagedGlyphRunGeometry(GlyphRun glyphRun)
        {
            var typeface = glyphRun.GlyphTypeface;
            var path = ManagedGlyphOutlines.CreatePath();
            var (originX, originY) = glyphRun.BaselineOrigin;
            var currentX = 0.0;

            foreach (var info in glyphRun.GlyphInfos)
            {
                ManagedGlyphOutlines.AddGlyph(path, typeface, glyphRun.FontRenderingEmSize, info.GlyphIndex,
                    (float)(originX + currentX + info.GlyphOffset.X), (float)(originY + info.GlyphOffset.Y));

                currentX += info.GlyphAdvance;
            }

            return new SimpleGeometryImpl(path, path);
        }

        /// <inheritdoc />
        public IBitmapImpl LoadBitmap(string fileName)
        {
            using (var stream = File.OpenRead(fileName))
            {
                return LoadBitmap(stream);
            }
        }

        /// <inheritdoc />
        public IBitmapImpl LoadBitmap(Stream stream)
        {
            return new ImmutableBitmap(stream);
        }

        public IWriteableBitmapImpl LoadWriteableBitmapToWidth(Stream stream, int width,
            BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality)
        {
            return new WriteableBitmapImpl(stream, width, true, interpolationMode);
        }

        public IWriteableBitmapImpl LoadWriteableBitmapToHeight(Stream stream, int height,
            BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality)
        {
            return new WriteableBitmapImpl(stream, height, false, interpolationMode);
        }

        public IWriteableBitmapImpl LoadWriteableBitmap(string fileName)
        {
            using (var stream = File.OpenRead(fileName))
            {
                return LoadWriteableBitmap(stream);
            }
        }

        public IWriteableBitmapImpl LoadWriteableBitmap(Stream stream)
        {
            return new WriteableBitmapImpl(stream);
        }

        /// <inheritdoc />
        public IBitmapImpl LoadBitmap(PixelFormat format, AlphaFormat alphaFormat, IntPtr data, PixelSize size, Vector dpi, int stride)
        {
            return new ImmutableBitmap(size, dpi, stride, format, alphaFormat, data);
        }

        /// <inheritdoc />
        public IBitmapImpl LoadBitmapToWidth(Stream stream, int width, BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality)
        {
            return new ImmutableBitmap(stream, width, true, interpolationMode);
        }

        /// <inheritdoc />
        public IBitmapImpl LoadBitmapToHeight(Stream stream, int height, BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality)
        {
            return new ImmutableBitmap(stream, height, false, interpolationMode);
        }

        /// <inheritdoc />
        public IBitmapImpl ResizeBitmap(IBitmapImpl bitmapImpl, PixelSize destinationSize, BitmapInterpolationMode interpolationMode = BitmapInterpolationMode.HighQuality)
        {
            if (bitmapImpl is ImmutableBitmap ibmp)
            {
                return new ImmutableBitmap(ibmp, destinationSize, interpolationMode);
            }
            else
            {
                throw new Exception("Invalid source bitmap type.");
            }
        }

        /// <inheritdoc />
        public IRenderTargetBitmapImpl CreateRenderTargetBitmap(PixelSize size, Vector dpi)
        {
            if (size.Width < 1)
            {
                throw new ArgumentException("Width can't be less than 1", nameof(size));
            }

            if (size.Height < 1)
            {
                throw new ArgumentException("Height can't be less than 1", nameof(size));
            }

            return new RenderTargetBitmapImpl(size, dpi);
        }

        /// <inheritdoc />
        public IWriteableBitmapImpl CreateWriteableBitmap(PixelSize size, Vector dpi, PixelFormat format, AlphaFormat alphaFormat)
        {
            return new WriteableBitmapImpl(size, dpi, format, alphaFormat);
        }

        public IGlyphRunImpl CreateGlyphRun(GlyphTypeface glyphTypeface, double fontRenderingEmSize,
            IReadOnlyList<GlyphInfo> glyphInfos, Point baselineOrigin)
        {
            // Managed-mode runs are created backend-neutrally in GlyphRun itself; what
            // reaches the platform interface is explicit Backend mode and typefaces the
            // managed rasterizer has nothing to rasterize for.
            return new GlyphRunImpl(glyphTypeface, fontRenderingEmSize, glyphInfos, baselineOrigin);
        }
    }
}
