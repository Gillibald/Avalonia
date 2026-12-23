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
    /// Matches families for the font managers without the slanted requests macOS cannot answer.
    /// </summary>
    /// <remarks>
    /// The names that start with .AppleSystemUIFont are aliases of the system fonts. CoreText finds no
    /// font for a slanted request with such a name, and from then on it finds none for any request with
    /// that name in the process. The family name inside the font file, such as .SF NS, does not have
    /// this problem and also leads to the italic faces.
    /// </remarks>
    internal sealed class AppleSystemFontMatcher
    {
        private const string AliasPrefix = ".AppleSystemUIFont";

        private readonly ConcurrentDictionary<string, string> _familyNames = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets the typeface of a family that fits the style best.
        /// </summary>
        /// <returns>The typeface, upright if the system font has no slanted one, or <c>null</c> for an unknown family.</returns>
        public SKTypeface? MatchFamily(SKFontManager fontManager, string familyName, SKFontStyle fontStyle)
        {
            if (!IsSlantedAliasRequest(familyName, fontStyle))
            {
                return fontManager.MatchFamily(familyName, fontStyle);
            }

            if (TryGetFamilyName(fontManager, familyName, out var designedName) &&
                fontManager.MatchFamily(designedName, fontStyle) is { } typeface)
            {
                return typeface;
            }

            using var upright = new SKFontStyle(fontStyle.Weight, fontStyle.Width, SKFontStyleSlant.Upright);

            return fontManager.MatchFamily(familyName, upright);
        }

        /// <summary>
        /// Gets the family name to pass to a character match with the style.
        /// </summary>
        /// <returns>The name, or <c>null</c> to match the character without a family.</returns>
        public string? GetCharacterMatchFamilyName(SKFontManager fontManager, string? familyName, SKFontStyle fontStyle)
        {
            if (string.IsNullOrEmpty(familyName))
            {
                return null;
            }

            if (!IsSlantedAliasRequest(familyName, fontStyle))
            {
                return familyName;
            }

            return TryGetFamilyName(fontManager, familyName, out var designedName) ? designedName : null;
        }

        private static bool IsSlantedAliasRequest(string familyName, SKFontStyle fontStyle)
            => OperatingSystem.IsMacOS() && fontStyle.Slant != SKFontStyleSlant.Upright && IsAlias(familyName);

        private static bool IsAlias(string familyName)
            => familyName.StartsWith(AliasPrefix, StringComparison.OrdinalIgnoreCase);

        private bool TryGetFamilyName(SKFontManager fontManager, string alias,
            [NotNullWhen(true)] out string? familyName)
        {
            if (_familyNames.TryGetValue(alias, out familyName))
            {
                return true;
            }

            // The typeface is not disposed: SkiaSharp hands out the same wrapper for a native typeface
            // it already wraps, which a platform typeface can still be using.
            var typeface = fontManager.MatchFamily(alias, SKFontStyle.Normal);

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
