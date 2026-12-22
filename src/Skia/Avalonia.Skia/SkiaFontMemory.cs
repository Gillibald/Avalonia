using System;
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
    /// and the tables still come from the data all faces of the file share.
    /// </remarks>
    internal sealed class SkiaFontMemory : ISharedFontMemory, IPlatformVariableInstance
    {
        private readonly SfntFace? _face;

        // The typeface is never disposed here: SkiaSharp hands out one wrapper per native typeface,
        // so another face can hold the same one.
        private readonly SkiaTypeface _matched;

        /// <param name="face">The shared font data, or null for a font without a table directory.</param>
        /// <param name="matched">The typeface Skia matched, without any simulation.</param>
        public SkiaFontMemory(SfntFace? face, SKTypeface matched)
            : this(face, new SkiaTypeface(matched, FontSimulations.None, FontSimulations.None,
                matched.FontStyle.Slant.ToAvalonia(), (FontWeight)matched.FontWeight, (FontStretch)matched.FontWidth,
                ownsTypeface: false, mayBeNamedInstance: true))
        {
        }

        private SkiaFontMemory(SfntFace? face, SkiaTypeface matched)
        {
            _face = face;
            _matched = matched;
        }

        public bool MayBeNamedInstance => true;

        public FontWeight InstanceWeight => _matched.InstanceWeight;

        public FontStretch InstanceStretch => _matched.InstanceStretch;

        public bool TryGetNamedInstanceIndex(out int instanceIndex) => _matched.TryGetNamedInstanceIndex(out instanceIndex);

        public bool TryGetGlyphAdvances(ReadOnlySpan<ushort> glyphIndices, Span<float> advances)
            => _matched.TryGetGlyphAdvances(glyphIndices, advances);

        public bool TryGetTable(OpenTypeTag tag, out ReadOnlyMemory<byte> table)
            => _face?.TryGetTable(tag, out table) ?? _matched.TryGetTable(tag, out table);

        public IFontMemory Share() => new SkiaFontMemory(_face?.Clone(), _matched);

        public SkiaTypeface CreateTypeface(GlyphTypeface glyphTypeface)
            => new(_matched.SKTypeface, glyphTypeface.FontSimulations, FontSimulations.None, glyphTypeface.Style,
                glyphTypeface.Weight, glyphTypeface.Stretch, ownsTypeface: false, mayBeNamedInstance: true);

        public void Dispose() => _face?.Dispose();
    }
}
