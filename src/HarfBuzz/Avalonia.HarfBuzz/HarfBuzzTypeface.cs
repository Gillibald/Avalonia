using System;
using Avalonia.Media;
using HarfBuzzSharp;
using Buffer = HarfBuzzSharp.Buffer;

namespace Avalonia.Harfbuzz
{
    internal class HarfBuzzTypeface : ITextShaperTypeface
    {
        private static readonly uint s_trakTag = new Tag('t', 'r', 'a', 'k');

        private readonly bool _ownsFace;
        private readonly NormalizedVariationPosition _variationPosition;

        // Serializes setting the point size and shaping, so a concurrent call at another size
        // cannot change the point size between the two. Null for faces without trak.
        private readonly object? _shapeLock;

        public HarfBuzzTypeface(GlyphTypeface glyphTypeface)
        {
            GlyphTypeface = glyphTypeface;

            HBFace = new Face(GetTable) { UnitsPerEm = glyphTypeface.Metrics.DesignEmHeight };

            HBFont = new Font(HBFace);

            HBFont.SetFunctionsOpenType();

            _ownsFace = true;

            // HarfBuzz evaluates the AAT trak table at the font's point size and falls back to
            // 12 pt when none is set. OpenType shaping reads the point size for nothing else,
            // so fonts without trak shape every size without setting it.
            if (glyphTypeface.FontMemory.TryGetTable(s_trakTag, out _))
            {
                _shapeLock = new object();
            }
        }

        private HarfBuzzTypeface(HarfBuzzTypeface source, Font font, NormalizedVariationPosition variation)
        {
            GlyphTypeface = source.GlyphTypeface;
            HBFace = source.HBFace;
            HBFont = font;

            _variationPosition = variation;

            if (source._shapeLock is not null)
            {
                _shapeLock = new object();
            }
        }

        public GlyphTypeface GlyphTypeface { get; }
        public Face HBFace { get; }
        public Font HBFont { get; }

        NormalizedVariationPosition ITextShaperTypeface.VariationPosition => _variationPosition;

        /// <summary>
        /// Shapes <paramref name="buffer"/> with <see cref="HBFont"/> at
        /// <paramref name="fontRenderingEmSize"/>.
        /// </summary>
        /// <param name="buffer">The buffer to shape.</param>
        /// <param name="features">The OpenType features to apply.</param>
        /// <param name="fontRenderingEmSize">The em size in device-independent pixels.</param>
        /// <remarks>
        /// The point size given to HarfBuzz is the em size in device-independent pixels. On
        /// macOS a point and a device-independent pixel are the same unit, which matches how
        /// Core Text applies trak at the size a font is created with.
        /// </remarks>
        public void Shape(Buffer buffer, Feature[] features, double fontRenderingEmSize)
        {
            if (_shapeLock is null)
            {
                HBFont.Shape(buffer, features);

                return;
            }

            lock (_shapeLock)
            {
                HarfBuzzNative.TrySetPtem(HBFont.Handle, (float)fontRenderingEmSize);

                HBFont.Shape(buffer, features);
            }
        }

        ITextShaperTypeface ITextShaperTypeface.WithVariation(NormalizedVariationPosition variation)
        {
            if (variation == _variationPosition)
            {
                return this;
            }

            var axes = GlyphTypeface.VariationAxes;

            if (axes.Count == 0)
            {
                return this;
            }

            Span<int> coords = axes.Count <= 16 ? stackalloc int[axes.Count] : new int[axes.Count];

            for (var i = 0; i < axes.Count; i++)
            {
                variation.TryGetCoordinate(axes[i].Tag, out var value);
                coords[i] = (int)MathF.Round(value * 16384f);
            }

            var font = new Font(HBFont);

            // A sub-font delegates glyph advances to its parent, which evaluates HVAR at the
            // parent's coordinates. Installing the OpenType functions on the sub-font itself
            // makes advances and extents follow its own coordinates.
            font.SetFunctionsOpenType();

            if (!HarfBuzzNative.TrySetVarCoordsNormalized(font.Handle, coords))
            {
                font.Dispose();
                return this;
            }

            return new HarfBuzzTypeface(this, font, variation);
        }

        private Blob? GetTable(Face face, Tag tag)
        {
            if (!GlyphTypeface.FontMemory.TryGetTable((uint)tag, out var table) || table.Length == 0)
            {
                return null;
            }

            // Pinning works for managed arrays and mapped font files alike, so no table is copied.
            var handle = table.Pin();

            unsafe
            {
                return new Blob((IntPtr)handle.Pointer, table.Length, MemoryMode.ReadOnly,
                    new ReleaseDelegate(() => handle.Dispose()));
            }
        }

        public void Dispose()
        {
            HBFont.Dispose();

            // A variation instance shares the face with the typeface it was derived from.
            if (_ownsFace)
            {
                HBFace.Dispose();
            }
        }

    }
}
