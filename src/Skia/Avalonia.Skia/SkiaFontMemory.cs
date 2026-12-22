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
    /// typeface has the named instance applied. The tables still come from the data all faces of the
    /// file share.
    /// </remarks>
    internal sealed class SkiaFontMemory : ISharedFontMemory, IPlatformVariableInstance
    {
        // The matched typeface is never disposed here: SkiaSharp hands out one wrapper per native
        // typeface, so another face can hold the same one.

        /// <param name="face">The shared font data, or null for a font without a table directory.</param>
        /// <param name="matched">The typeface Skia matched, without any simulation.</param>
        public SkiaFontMemory(SfntFace? face, SKTypeface matched)
        {
            Face = face;
            MatchedTypeface = matched;
        }

        public SfntFace? Face { get; }

        public SKTypeface MatchedTypeface { get; }

        public bool MayBeNamedInstance => true;

        public FontWeight InstanceWeight => (FontWeight)MatchedTypeface.FontWeight;

        public FontStretch InstanceStretch => (FontStretch)MatchedTypeface.FontWidth;

        /// <remarks>
        /// CoreText gives every named instance a PostScript name of its own. The other platforms report
        /// the name of the default instance or identify the instance by its index.
        /// </remarks>
        public string? InstancePostScriptName => IsApplePlatform ? MatchedTypeface.PostScriptName : null;

        private static bool IsApplePlatform => OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ||
                                               OperatingSystem.IsMacCatalyst() || OperatingSystem.IsTvOS();

        public bool TryGetNamedInstanceIndex(out int instanceIndex)
        {
            instanceIndex = -1;

            // FreeType, which Skia's fontconfig font manager draws with, carries a named instance
            // in the high 16 bits of the face index, one-based. DirectWrite always reports 0, and
            // CoreText builds a whole font file to answer, so neither is asked.
            if (OperatingSystem.IsWindows() || IsApplePlatform)
            {
                return false;
            }

            using var stream = MatchedTypeface.OpenStream(out var ttcIndex);

            if (stream is null || ttcIndex >> 16 == 0)
            {
                return false;
            }

            instanceIndex = (ttcIndex >> 16) - 1;

            return true;
        }

        public bool TryGetGlyphAdvances(ReadOnlySpan<ushort> glyphIndices, Span<float> advances)
        {
            var unitsPerEm = MatchedTypeface.UnitsPerEm;

            if (unitsPerEm <= 0)
            {
                return false;
            }

            // Measured at one unit per pixel, unhinted, so the widths are the design advances of
            // the instance the platform draws.
            using var font = new SKFont(MatchedTypeface, unitsPerEm)
            {
                LinearMetrics = true, Subpixel = true, Hinting = SKFontHinting.None
            };

            font.GetGlyphWidths(glyphIndices, advances, Span<SKRect>.Empty);

            return true;
        }

        public bool TryGetTable(OpenTypeTag tag, out ReadOnlyMemory<byte> table)
        {
            if (Face is not null)
            {
                return Face.TryGetTable(tag, out table);
            }

            table = default;

            if (!MatchedTypeface.TryGetTableData(tag, out var data))
            {
                return false;
            }

            table = data;

            return true;
        }

        public IFontMemory Share() => new SkiaFontMemory(Face?.Clone(), MatchedTypeface);

        public void Dispose() => Face?.Dispose();
    }
}
