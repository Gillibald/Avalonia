using System;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Media.Fonts.Tables;
using Avalonia.Media.Fonts.Tables.Variation;
using SkiaSharp;

namespace Avalonia.Skia
{
    /// <summary>
    /// Finds the simulations a platform applied inside a typeface it matched.
    /// </summary>
    internal static class SkiaPlatformSimulations
    {
        /// <inheritdoc cref="GetPlatformSimulations(SKTypeface, bool)"/>
        internal static FontSimulations GetPlatformSimulations(SKTypeface skTypeface)
        {
            return GetPlatformSimulations(skTypeface, skTypeface.GetTableSize(FvarTable.Tag) > 0);
        }

        /// <summary>
        /// Gets the simulations a platform applied inside a typeface it matched, such as a DirectWrite
        /// or fontconfig face that reports Bold or an oblique slant for a font file designed regular
        /// and upright.
        /// </summary>
        /// <remarks>
        /// The CoreText font manager answers with a face as designed and never simulates inside a
        /// typeface. It takes the slant from the face's traits, which can disagree with the OS/2
        /// table, such as Apple Chancery, designed italic without the italic bit, so the comparison
        /// would report a simulation that is not there.
        /// </remarks>
        private static FontSimulations GetPlatformSimulations(SKTypeface skTypeface, bool hasFvar)
        {
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst() ||
                OperatingSystem.IsTvOS())
            {
                return FontSimulations.None;
            }

            var slant = skTypeface.FontStyle.Slant;
            var hasSlantAxis = false;

            if (hasFvar)
            {
                // A variable face is never reported as emboldened, so only a slant needs the tables.
                if (slant == SKFontStyleSlant.Upright)
                {
                    return FontSimulations.None;
                }

                hasSlantAxis = skTypeface.TryGetTableData(FvarTable.Tag, out var fvar) && fvar is not null &&
                               FvarTable.TryLoadAxisTags(fvar, out var axisTags) &&
                               (axisTags.Contains(s_slantAxisTag) || axisTags.Contains(s_italicAxisTag));

                if (hasSlantAxis)
                {
                    return FontSimulations.None;
                }
            }

            if (!skTypeface.TryGetTableData(OS2Table.Tag, out var os2) || os2 is null ||
                !OS2Table.TryLoad(os2, out var table))
            {
                return FontSimulations.None;
            }

            return GetPlatformSimulations(skTypeface.FontWeight, slant, table.WeightClass, table.Selection,
                hasFvar, hasSlantAxis);
        }

        private static readonly OpenTypeTag s_slantAxisTag = OpenTypeTag.Parse("slnt");
        private static readonly OpenTypeTag s_italicAxisTag = OpenTypeTag.Parse("ital");

        /// <summary>
        /// Gets the simulations a platform applied inside a typeface from what the typeface reports
        /// and what its font file declares.
        /// </summary>
        /// <param name="reportedWeight">The weight the typeface reports.</param>
        /// <param name="reportedSlant">The slant the typeface reports.</param>
        /// <param name="weightClass">The usWeightClass of the OS/2 table.</param>
        /// <param name="fsSelection">The fsSelection flags of the OS/2 table.</param>
        /// <param name="isVariable">Whether the font has an fvar table.</param>
        /// <param name="hasSlantAxis">Whether the fvar table declares a slnt or ital axis.</param>
        internal static FontSimulations GetPlatformSimulations(int reportedWeight, SKFontStyleSlant reportedSlant,
            int weightClass, OS2Table.FontSelectionFlags fsSelection, bool isVariable, bool hasSlantAxis)
        {
            // Some fonts store the weight class on the legacy 1-9 scale.
            if (weightClass is > 0 and < 10)
            {
                weightClass *= 100;
            }

            var platformSimulations = FontSimulations.None;

            // The OS/2 table of a variable font describes its default instance only, while the
            // platform reports the weight of the instance it applied, so that weight is real.
            if (!isVariable && reportedWeight >= (int)FontWeight.SemiBold &&
                weightClass < (int)FontWeight.SemiBold && (fsSelection & OS2Table.FontSelectionFlags.BOLD) == 0)
            {
                platformSimulations |= FontSimulations.Bold;
            }

            // A slant or italic axis makes the reported slant an instance too. Without one the
            // platform slants the face itself, as DirectWrite does for the oblique faces it lists.
            if (reportedSlant != SKFontStyleSlant.Upright && !(isVariable && hasSlantAxis) &&
                (fsSelection & (OS2Table.FontSelectionFlags.ITALIC | OS2Table.FontSelectionFlags.OBLIQUE)) == 0)
            {
                platformSimulations |= FontSimulations.Oblique;
            }

            return platformSimulations;
        }

        /// <summary>
        /// Gets the style of the face as designed that a typeface the platform simulated stands for: the
        /// regular weight in place of a simulated bold and upright in place of a simulated slant, with
        /// the weight, slant and width the platform did not simulate kept as the typeface reports them.
        /// </summary>
        /// <param name="skTypeface">The typeface the platform matched.</param>
        /// <param name="platformSimulations">The simulations the platform applied inside <paramref name="skTypeface"/>.</param>
        /// <param name="designedStyle">The style to request the face as designed with.</param>
        /// <returns><c>false</c> when the platform simulated nothing, so the typeface is the face as designed.</returns>
        internal static bool TryGetDesignedFaceStyle(SKTypeface skTypeface, FontSimulations platformSimulations,
            out SKFontStyle designedStyle)
        {
            if (platformSimulations == FontSimulations.None)
            {
                designedStyle = SKFontStyle.Normal;

                return false;
            }

            var weight = (platformSimulations & FontSimulations.Bold) != 0 ?
                SKFontStyleWeight.Normal :
                (SKFontStyleWeight)skTypeface.FontWeight;
            var slant = (platformSimulations & FontSimulations.Oblique) != 0 ?
                SKFontStyleSlant.Upright :
                skTypeface.FontStyle.Slant;

            designedStyle = new SKFontStyle(weight, (SKFontStyleWidth)skTypeface.FontWidth, slant);

            return true;
        }
    }
}
