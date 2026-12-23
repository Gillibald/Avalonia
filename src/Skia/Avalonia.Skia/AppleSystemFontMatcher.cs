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
        /// Gets a typeface that has a glyph for a character, in the style of a family.
        /// </summary>
        /// <returns>The typeface, or <c>null</c> when no font has the character.</returns>
        /// <remarks>
        /// CoreText only uses the fallback fonts made for the user interface, such as the bold of PingFang UI,
        /// if the family is an alias. The alias is requested upright, at the normal width and in a weight it
        /// has a face for, so the caller slants or emboldens the match if it still has to.
        /// </remarks>
        public SKTypeface? MatchCharacter(SKFontManager fontManager, string? familyName, SKFontStyle fontStyle,
            string[] languages, int codepoint)
        {
            if (string.IsNullOrEmpty(familyName))
            {
                return fontManager.MatchCharacter(null, fontStyle, languages, codepoint);
            }

            if (!IsAlias(familyName))
            {
                return fontManager.MatchCharacter(familyName, fontStyle, languages, codepoint);
            }

            if (MatchFamily(fontManager, familyName, fontStyle) is { } typeface && typeface.ContainsGlyph(codepoint))
            {
                return typeface;
            }

            using var aliasStyle = new SKFontStyle(GetAliasWeight(familyName, fontStyle.Weight),
                (int)SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);

            return fontManager.MatchCharacter(familyName, aliasStyle, languages, codepoint);
        }

        /// <summary>
        /// Gets the nearest weight an alias has a face for. The faces are at the hundreds, the serif font has
        /// none below 400, and the monospaced font none below 300 or above 800.
        /// </summary>
        private static int GetAliasWeight(string alias, int weight)
        {
            weight = (weight + 50) / 100 * 100;

            if (alias.EndsWith("Serif", StringComparison.OrdinalIgnoreCase))
            {
                return Math.Clamp(weight, 400, 900);
            }

            return alias.EndsWith("Monospaced", StringComparison.OrdinalIgnoreCase) ?
                Math.Clamp(weight, 300, 800) :
                Math.Clamp(weight, 100, 900);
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
