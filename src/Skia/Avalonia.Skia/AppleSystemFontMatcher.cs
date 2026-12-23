#nullable enable

using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Avalonia.Media.Fonts.Tables.Name;
using SkiaSharp;

namespace Avalonia.Skia
{
    /// <summary>
    /// Matches the system fonts of macOS by the family names inside their font files.
    /// </summary>
    /// <remarks>
    /// The names that start with .AppleSystemUIFont are aliases of the system fonts. CoreText finds no
    /// font for a request with such a name that no face fits exactly, such as most italic ones, and
    /// from then on it finds none for any request with that name in the process. The family name
    /// inside the font file, such as .SF NS, gives the nearest face instead. Typefaces matched by an
    /// alias can also have the alias in their PostScript name, which no instance of the font has.
    /// </remarks>
    internal sealed class AppleSystemFontMatcher
    {
        private const string AliasPrefix = ".AppleSystemUIFont";

        private readonly ConcurrentDictionary<string, string> _familyNames = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets the typeface of a family that fits the style best.
        /// </summary>
        /// <returns>The typeface, or <c>null</c> for an unknown family.</returns>
        public SKTypeface? MatchFamily(SKFontManager fontManager, string familyName, SKFontStyle fontStyle)
        {
            if (!IsAlias(familyName))
            {
                return fontManager.MatchFamily(familyName, fontStyle);
            }

            if (TryGetFamilyName(fontManager, familyName, out var designedName) &&
                fontManager.MatchFamily(designedName, fontStyle) is { } typeface)
            {
                return typeface;
            }

            return MatchRegularFace(fontManager, familyName);
        }

        /// <summary>
        /// Gets the family name to pass to a character match.
        /// </summary>
        /// <returns>The name, or <c>null</c> to match the character without a family.</returns>
        public string? GetCharacterMatchFamilyName(SKFontManager fontManager, string? familyName)
        {
            if (string.IsNullOrEmpty(familyName))
            {
                return null;
            }

            if (!IsAlias(familyName))
            {
                return familyName;
            }

            return TryGetFamilyName(fontManager, familyName, out var designedName) ? designedName : null;
        }

        private static bool IsAlias(string familyName)
            => OperatingSystem.IsMacOS() && familyName.StartsWith(AliasPrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Gets the regular face, the only one every alias is known to have.
        /// </summary>
        private static SKTypeface? MatchRegularFace(SKFontManager fontManager, string alias)
            => fontManager.MatchFamily(alias, SKFontStyle.Normal);

        private bool TryGetFamilyName(SKFontManager fontManager, string alias,
            [NotNullWhen(true)] out string? familyName)
        {
            if (_familyNames.TryGetValue(alias, out familyName))
            {
                return true;
            }

            // The typeface is not disposed: SkiaSharp hands out the same wrapper for a native typeface
            // it already wraps, which a platform typeface can still be using.
            var typeface = MatchRegularFace(fontManager, alias);

            if (typeface is null || !typeface.TryGetTableData(NameTable.Tag, out var table) || table is null)
            {
                return false;
            }

            familyName = NameTable.Load(table)?.FontFamilyName((ushort)CultureInfo.InvariantCulture.LCID);

            if (string.IsNullOrEmpty(familyName) || IsAlias(familyName))
            {
                familyName = null;

                return false;
            }

            _familyNames.TryAdd(alias, familyName);

            return true;
        }
    }
}
