using System;
using Avalonia.Media;
using SkiaSharp;

namespace Avalonia.Skia
{
    /// <summary>
    /// Skia's render typeface: the SKTypeface plus an SKFont factory applying a glyph typeface's
    /// algorithmic style simulations. Produced by <see cref="PlatformRenderInterface.CreateTypeface"/>
    /// from the glyph typeface's font data and consumed by the glyph run and geometry paths. The
    /// simulations are a draw-time parameter, so every simulated variant of a face shares one
    /// render typeface.
    /// </summary>
    internal class SkiaTypeface : IPlatformTypeface
    {
        private readonly bool _ownsTypeface;

        /// <param name="typeface">The Skia typeface.</param>
        /// <param name="ownsTypeface">
        /// Whether disposing this instance disposes <paramref name="typeface"/>. SkiaSharp hands out one
        /// wrapper per native typeface, so one the platform matched can be in use elsewhere.
        /// </param>
        public SkiaTypeface(SKTypeface typeface, bool ownsTypeface = true)
        {
            SKTypeface = typeface ?? throw new ArgumentNullException(nameof(typeface));
            _ownsTypeface = ownsTypeface;
        }

        public SKTypeface SKTypeface { get; }

        public string FamilyName => SKTypeface.FamilyName;

        public SKFont CreateSKFont(float size, FontSimulations simulations)
        {
            var skewX = (simulations & FontSimulations.Oblique) != 0 ? -FontSimulationConstants.ObliqueSlant : 0.0f;

            return new(SKTypeface, size, skewX: skewX)
            {
                LinearMetrics = true,
                Embolden = (simulations & FontSimulations.Bold) != 0
            };
        }

        public void Dispose()
        {
            if (_ownsTypeface)
            {
                SKTypeface.Dispose();
            }
        }
    }
}
