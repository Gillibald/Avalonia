using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Avalonia.Media.Fonts.Rasterization;
using Avalonia.Media.Fonts.Tables.Glyf;
using Avalonia.Media.Fonts.Tables.Metrics;

namespace Avalonia.Media.Fonts.Tables.Bitmaps
{
    /// <summary>
    /// The Apple color bitmap format: per-strike encoded glyph records ('png ', 'jpg ',
    /// 'tiff') plus one indirection: 'dupe' draws another glyph's image, 'flip' draws it mirrored
    /// left to right. Format capability lives with the registered
    /// <see cref="IBitmapGlyphDecoder"/>, not here: the table hands every image payload
    /// through, so the Skia decoder covers PNG/JPEG today and TIFF lights up when a codec
    /// that handles it (the universal bitmap infrastructure) takes over the binding — an
    /// undecodable payload degrades to no-image and the outline fallback renders. Offsets
    /// are validated in long arithmetic; strike counts are capped; malformed shapes never
    /// throw — the same hardening rules as the CBDT facade.
    /// </summary>
    internal sealed class SbixTable : IBitmapGlyphSource
    {
        private const int MaxStrikes = 64;
        private const uint PngTag = 0x706E6720;    // 'png '
        private const uint JpgTag = 0x6A706720;    // 'jpg '
        private const uint TiffTag = 0x74696666;   // 'tiff'
        private const uint DupeTag = 0x64757065;   // 'dupe'
        private const uint FlipTag = 0x666C6970;   // 'flip', used by Apple Color Emoji but in neither specification
        private const ulong PngSignature = 0x89504E470D0A1A0A;
        private const uint IhdrType = 0x49484452;  // 'IHDR'

        internal static OpenTypeTag Tag { get; } = OpenTypeTag.Parse("sbix");

        private readonly ReadOnlyMemory<byte> _data;
        private readonly int _glyphCount;
        private readonly (uint Offset, ushort Ppem)[] _strikes;
        private readonly DecodedBitmapCache _decoded;
        private readonly GlyfTable? _glyf;
        private readonly HorizontalMetricsTable? _hmtx;
        private readonly int _unitsPerEm;

        private SbixTable(ReadOnlyMemory<byte> data, int glyphCount, (uint, ushort)[] strikes, GlyphTypeface owner,
            GlyfTable? glyf, HorizontalMetricsTable? hmtx, int unitsPerEm)
        {
            _glyf = glyf;
            _hmtx = hmtx;
            _unitsPerEm = unitsPerEm;
            _data = data;
            _glyphCount = glyphCount;
            _strikes = strikes;
            _decoded = new DecodedBitmapCache(owner);
        }

        /// <summary>Drops the decoded images of a typeface that draws no more.</summary>
        public void ReleaseDecoded() => _decoded.Release();

        /// <param name="glyphTypeface">The typeface whose font data holds the table.</param>
        /// <param name="glyf">The outlines the images are placed on; <c>null</c> for a font without them.</param>
        /// <param name="hmtx">The side bearings of the outlines.</param>
        /// <param name="unitsPerEm">The design units of the em square.</param>
        /// <param name="table">The loaded table.</param>
        public static bool TryLoad(GlyphTypeface glyphTypeface, GlyfTable? glyf, HorizontalMetricsTable? hmtx,
            int unitsPerEm, [NotNullWhen(true)] out SbixTable? table)
        {
            table = null;

            if (!glyphTypeface.FontMemory.TryGetTable(Tag, out var data))
            {
                return false;
            }

            var span = data.Span;

            if (span.Length < 8 || BinaryPrimitives.ReadUInt16BigEndian(span) != 1)
            {
                return false;
            }

            var numStrikes = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(4));
            var glyphCount = glyphTypeface.GlyphCount;

            if (numStrikes == 0 || numStrikes > MaxStrikes ||
                8 + (long)numStrikes * 4 > span.Length || glyphCount <= 0)
            {
                return false;
            }

            var strikes = new (uint, ushort)[(int)numStrikes];
            var count = 0;

            for (var i = 0; i < numStrikes; i++)
            {
                var offset = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(8 + i * 4));

                // A strike needs its 4-byte header plus glyphCount + 1 data offsets.
                if (offset + 4 + ((long)glyphCount + 1) * 4 > span.Length)
                {
                    continue;
                }

                strikes[count++] = (offset, BinaryPrimitives.ReadUInt16BigEndian(span.Slice((int)offset)));
            }

            if (count == 0)
            {
                return false;
            }

            Array.Resize(ref strikes, count);
            table = new SbixTable(data, glyphCount, strikes, glyphTypeface, glyf, hmtx, unitsPerEm);
            return true;
        }

        public BitmapStrike SelectStrike(float pixelsPerEm)
        {
            var best = 0;
            var bestAtOrAbove = -1;

            for (var i = 0; i < _strikes.Length; i++)
            {
                var ppem = _strikes[i].Ppem;

                if (ppem >= pixelsPerEm && (bestAtOrAbove < 0 || ppem < _strikes[bestAtOrAbove].Ppem))
                {
                    bestAtOrAbove = i;
                }

                if (ppem > _strikes[best].Ppem)
                {
                    best = i;
                }
            }

            var index = bestAtOrAbove >= 0 ? bestAtOrAbove : best;
            var selected = (byte)Math.Min(_strikes[index].Ppem, byte.MaxValue);

            return new BitmapStrike(index, selected, selected);
        }

        public int StrikeCount => _strikes.Length;

        public BitmapStrike GetStrike(int index)
        {
            var ppem = (byte)Math.Min(_strikes[index].Ppem, byte.MaxValue);

            return new BitmapStrike(index, ppem, ppem);
        }

        /// <summary>
        /// The size of a PNG record comes from its IHDR chunk; JPEG and TIFF records report no
        /// bounds before decoding.
        /// </summary>
        public bool TryGetImageBounds(in BitmapStrike strike, ushort glyphIndex, out Rect bounds)
        {
            bounds = default;

            if ((uint)strike.Index >= (uint)_strikes.Length ||
                !TryGetRecord(strike.Index, glyphIndex, 0, out var image, out var originX, out var originY, out _))
            {
                return false;
            }

            // The signature (8), then the IHDR chunk's length (4) and type (4), width (4), height (4).
            var span = image.Span;

            if (span.Length < 24 || BinaryPrimitives.ReadUInt64BigEndian(span) != PngSignature ||
                BinaryPrimitives.ReadUInt32BigEndian(span.Slice(12)) != IhdrType)
            {
                return false;
            }

            var width = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(16));
            var height = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(20));

            if (width == 0 || height == 0 || width > short.MaxValue || height > short.MaxValue)
            {
                return false;
            }

            var (left, bottom) = GetOutlineCorner(strike, glyphIndex);

            bounds = new Rect(left + originX, -(bottom + originY + height), width, height);
            return true;
        }

        public bool HasGlyphImage(ushort glyphIndex)
        {
            for (var i = 0; i < _strikes.Length; i++)
            {
                if (TryGetRecord(i, glyphIndex, 0, out _, out _, out _, out _))
                {
                    return true;
                }
            }

            return false;
        }

        public bool HasGlyphImage(in BitmapStrike strike, ushort glyphIndex)
            => (uint)strike.Index < (uint)_strikes.Length && TryGetRecord(strike.Index, glyphIndex, 0, out _, out _,
                out _, out _);

        public bool TryGetPlacement(in BitmapStrike strike, ushort glyphIndex, IBitmapGlyphDecoder decoder,
            out BitmapGlyphPlacement placement)
        {
            placement = default;

            if ((uint)strike.Index >= (uint)_strikes.Length)
            {
                return false;
            }

            var key = DecodedBitmapCache.Key(strike.Index, glyphIndex);

            if (_decoded.TryGet(key, out placement))
            {
                return true;
            }

            if (!TryGetRecord(strike.Index, glyphIndex, 0, out var png, out var originX, out var originY,
                    out var mirrored) ||
                !TextRasterCounters.Decode(decoder, png, out var decoded))
            {
                return false;
            }

            if (mirrored)
            {
                decoded = Mirror(decoded);
            }

            // sbix origin offsets are the bitmap's lower-left corner from that of the outline,
            // y-up; normalize to the pipeline's pen-relative y-down top-left.
            var (left, bottom) = GetOutlineCorner(strike, glyphIndex);

            placement = new BitmapGlyphPlacement(decoded, left + originX, -(bottom + originY + decoded.Height));

            _decoded.Add(key, placement);
            return true;
        }

        /// <summary>
        /// The point the origin offsets of a glyph's image count from, relative to the pen in strike
        /// pixels with y up: the lower left corner of its outline, or the pen itself for a glyph
        /// without contours.
        /// </summary>
        /// <remarks>
        /// The specification names the outline box's xMin. The side bearing is where the outline's
        /// left edge is drawn, and CoreText places the image by it where a font lets the two differ.
        /// </remarks>
        private (float Left, float Bottom) GetOutlineCorner(in BitmapStrike strike, ushort glyphIndex)
        {
            if (_glyf is null || _unitsPerEm <= 0 || _glyf.IsEmptyGlyph(glyphIndex) ||
                !_glyf.TryGetGlyphBounds(glyphIndex, out var xMin, out var yMin, out _, out _))
            {
                return default;
            }

            var left = _hmtx is not null && _hmtx.TryGetMetrics(glyphIndex, out var metric)
                ? metric.LeftSideBearing
                : xMin;
            var scale = (float)strike.PpemY / _unitsPerEm;

            return (left * scale, yMin * scale);
        }

        /// <summary>A copy of the image with every row reversed.</summary>
        private static DecodedGlyphBitmap Mirror(in DecodedGlyphBitmap image)
        {
            var mirrored = new byte[image.Width * image.Height * 4];
            var source = MemoryMarshal.Cast<byte, uint>(image.Bgra.AsSpan(0, mirrored.Length));
            var target = MemoryMarshal.Cast<byte, uint>(mirrored.AsSpan());

            source.CopyTo(target);

            for (var y = 0; y < image.Height; y++)
            {
                target.Slice(y * image.Width, image.Width).Reverse();
            }

            return new DecodedGlyphBitmap(mirrored, image.Width, image.Height);
        }

        private bool TryGetRecord(int strikeIndex, ushort glyphIndex, int depth,
            out ReadOnlyMemory<byte> png, out short originX, out short originY, out bool mirrored)
        {
            mirrored = false;
            png = default;
            originX = 0;
            originY = 0;

            if (glyphIndex >= _glyphCount || depth > 1)
            {
                return false;   // one hop only — hostile chains stop here
            }

            var span = _data.Span;
            var strikeOffset = _strikes[strikeIndex].Offset;
            var offsetsBase = strikeOffset + 4;
            var position = offsetsBase + (long)glyphIndex * 4;

            var start = strikeOffset + BinaryPrimitives.ReadUInt32BigEndian(span.Slice((int)position));
            var end = strikeOffset + BinaryPrimitives.ReadUInt32BigEndian(span.Slice((int)position + 4));

            // A record needs origin offsets (4) plus a graphic type tag (4).
            if (end <= start || end > span.Length || end - start < 8)
            {
                return false;
            }

            var record = span.Slice((int)start, (int)(end - start));
            var graphicType = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(4));

            if (graphicType is DupeTag or FlipTag)
            {
                // The origin offsets are those of the record that holds the image, as in CoreText.
                if (record.Length < 10 ||
                    !TryGetRecord(strikeIndex, BinaryPrimitives.ReadUInt16BigEndian(record.Slice(8)), depth + 1,
                        out png, out originX, out originY, out _))
                {
                    return false;
                }

                mirrored = graphicType == FlipTag;
                return true;
            }

            if (graphicType != PngTag && graphicType != JpgTag && graphicType != TiffTag)
            {
                return false;   // unknown graphic types stay opaque — future tags are not images
            }

            originX = BinaryPrimitives.ReadInt16BigEndian(record);
            originY = BinaryPrimitives.ReadInt16BigEndian(record.Slice(2));
            png = _data.Slice((int)start + 8, (int)(end - start) - 8);
            return true;
        }
    }
}
