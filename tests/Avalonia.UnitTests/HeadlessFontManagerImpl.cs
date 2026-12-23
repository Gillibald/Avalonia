using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;

namespace Avalonia.UnitTests
{
    /// <summary>
    /// System font provider over this assembly's embedded fonts (Noto Mono, Noto Sans,
    /// Twitter Color Emoji, ...), with a configurable default family.
    /// </summary>
    public class HeadlessFontManagerImpl : ISystemFontProvider
    {
        private const string FontAssetsUri = "resm:Avalonia.UnitTests.Assets?assembly=Avalonia.UnitTests";

        private readonly string _defaultFamilyName;
        private StaticFontProvider? _inner;

        public HeadlessFontManagerImpl(string defaultFamilyName = "Noto Mono")
        {
            _defaultFamilyName = defaultFamilyName;
        }

        public bool TryGetDefaultFontFace([NotNullWhen(true)] out SystemFontFace? face)
            => GetInner().TryGetDefaultFontFace(out face);

        public IReadOnlyList<string> GetFontFamilyNames() => GetInner().GetFontFamilyNames();

        public bool TryMatchFamily(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
            [NotNullWhen(true)] out SystemFontFace? match)
            => GetInner().TryMatchFamily(familyName, style, weight, stretch, out match);

        public bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
            string? familyName, CultureInfo? culture, CharacterPresentation presentation,
            [NotNullWhen(true)] out SystemFontFace? match)
            => GetInner().TryMatchCharacter(codepoint, style, weight, stretch, familyName, culture, presentation, out match);

        public bool TryGetFamilyFaces(string familyName, [NotNullWhen(true)] out IReadOnlyList<SystemFontFace>? faces)
            => GetInner().TryGetFamilyFaces(familyName, out faces);

        public void Dispose() => _inner?.Dispose();

        private StaticFontProvider GetInner()
        {
            return _inner ??= new StaticFontProvider(new Uri(FontAssetsUri))
            {
                DefaultFamilyName = _defaultFamilyName,
            };
        }
    }
}
