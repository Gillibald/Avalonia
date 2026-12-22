using System;
using System.Collections.Concurrent;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using SkiaSharp;

namespace Avalonia.Skia
{
    /// <summary>
    /// The font data of a face together with the typeface Skia matched for it.
    /// </summary>
    /// <remarks>
    /// Skia can only create the default instance of a variable font from font data, while the matched
    /// typeface has the named instance applied. Drawing with the matched typeface keeps the instance,
    /// and the tables still come from the data all faces of the file share, if Skia can open the file.
    /// </remarks>
    internal sealed class SkiaFontMemory : ISharedFontMemory, IPlatformVariableInstance
    {
        private readonly SfntFace? _face;

        // The typeface is never disposed here: SkiaSharp hands out one wrapper per native typeface,
        // so another face can hold the same one.
        private readonly SkiaTypeface _matched;

        // Skia copies a table for every read, so without a font file all copies of this memory share the
        // tables read from the typeface. Null stands for a table the font does not have.
        private readonly ConcurrentDictionary<OpenTypeTag, ReadOnlyMemory<byte>?>? _tables;

        /// <param name="face">The shared font data, or null to read the tables from the matched typeface.</param>
        /// <param name="matched">The typeface Skia matched, without any simulation.</param>
        public SkiaFontMemory(SfntFace? face, SKTypeface matched)
            : this(face, new SkiaTypeface(matched, FontSimulations.None, FontSimulations.None,
                matched.FontStyle.Slant.ToAvalonia(), (FontWeight)matched.FontWeight, (FontStretch)matched.FontWidth,
                ownsTypeface: false, mayBeNamedInstance: true),
                face is null ? new ConcurrentDictionary<OpenTypeTag, ReadOnlyMemory<byte>?>() : null)
        {
        }

        private SkiaFontMemory(SfntFace? face, SkiaTypeface matched,
            ConcurrentDictionary<OpenTypeTag, ReadOnlyMemory<byte>?>? tables)
        {
            _face = face;
            _matched = matched;
            _tables = tables;
        }

        public bool MayBeNamedInstance => true;

        public FontWeight InstanceWeight => _matched.InstanceWeight;

        public FontStretch InstanceStretch => _matched.InstanceStretch;

        public string? InstancePostScriptName => _matched.InstancePostScriptName;

        public bool TryGetNamedInstanceIndex(out int instanceIndex) => _matched.TryGetNamedInstanceIndex(out instanceIndex);

        public bool TryGetGlyphAdvances(ReadOnlySpan<ushort> glyphIndices, Span<float> advances)
            => _matched.TryGetGlyphAdvances(glyphIndices, advances);

        public bool TryGetTable(OpenTypeTag tag, out ReadOnlyMemory<byte> table)
        {
            if (_tables is null)
            {
                return _face!.TryGetTable(tag, out table);
            }

            var cached = _tables.GetOrAdd(tag,
                static (key, matched) => matched.TryGetTable(key, out var read) ? read : (ReadOnlyMemory<byte>?)null,
                _matched);

            table = cached.GetValueOrDefault();

            return cached.HasValue;
        }

        public IFontMemory Share() => new SkiaFontMemory(_face?.Clone(), _matched, _tables);

        public SkiaTypeface CreateTypeface(GlyphTypeface glyphTypeface)
            => new(_matched.SKTypeface, glyphTypeface.FontSimulations, FontSimulations.None, glyphTypeface.Style,
                glyphTypeface.Weight, glyphTypeface.Stretch, ownsTypeface: false, mayBeNamedInstance: true);

        public void Dispose() => _face?.Dispose();
    }
}
