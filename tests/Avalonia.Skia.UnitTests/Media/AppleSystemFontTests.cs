#nullable enable

using System.Globalization;
using Avalonia.Media;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    public class AppleSystemFontTests
    {
        private const string SystemFamily = ".AppleSystemUIFont";

        [MacOSFact("macOS specific font")]
        public void Italic_Request_Should_Not_Break_Later_Requests_For_The_System_Font()
        {
            var fontManager = new FontManagerImpl();

            Assert.StartsWith(".SFNS", GetPostScriptName(fontManager, FontStyle.Italic, FontWeight.Normal));
            Assert.StartsWith(".SFNS", GetPostScriptName(fontManager, FontStyle.Italic, FontWeight.Bold));
            Assert.StartsWith(".SFNS", GetPostScriptName(fontManager, FontStyle.Normal, FontWeight.Bold));
            Assert.StartsWith(".SFNS", GetPostScriptName(fontManager, FontStyle.Normal, FontWeight.Light));
        }

        [MacOSFact("macOS specific font")]
        public void Italic_Request_Should_Get_The_Designed_Italic_Of_The_System_Font()
        {
            var fontManager = new FontManagerImpl();

            foreach (var weight in new[] { FontWeight.Normal, FontWeight.Bold })
            {
                Assert.True(fontManager.TryCreateGlyphTypeface(SystemFamily, FontStyle.Italic, weight,
                    FontStretch.Normal, out var platformTypeface));

                Assert.Equal(FontStyle.Italic, platformTypeface.Style);
                Assert.Equal(weight, platformTypeface.Weight);
                Assert.Equal(FontSimulations.None, platformTypeface.FontSimulations);
            }
        }

        [MacOSFact("macOS specific font")]
        public void Italic_Character_Match_Should_Not_Break_Later_Requests_For_The_System_Font()
        {
            var fontManager = new FontManagerImpl();

            // U+4E2D is not in the system font.
            Assert.True(fontManager.TryMatchCharacter(0x4E2D, FontStyle.Italic, FontWeight.Bold, FontStretch.Normal,
                SystemFamily, CultureInfo.InvariantCulture, out _));

            Assert.StartsWith(".SFNS", GetPostScriptName(fontManager, FontStyle.Normal, FontWeight.Black));
        }

        [MacOSTheory("macOS specific font")]
        [InlineData(".AppleSystemUIFont", FontWeight.Normal, FontStretch.Expanded, ".SFNS-")]
        [InlineData(".AppleSystemUIFontSerif", FontWeight.Light, FontStretch.Normal, ".NewYork-")]
        [InlineData(".AppleSystemUIFontMonospaced", FontWeight.Black, FontStretch.Normal, ".SFNSMono-")]
        [InlineData(".AppleSystemUIFontRounded", FontWeight.Normal, FontStretch.Condensed, ".SFNSRounded-")]
        [InlineData(".AppleSystemUIFontCompact", FontWeight.Normal, FontStretch.Condensed, ".SFCompact-")]
        public void Request_Without_An_Exact_Face_Should_Not_Break_Later_Requests(string familyName, FontWeight weight,
            FontStretch stretch, string expected)
        {
            var fontManager = new FontManagerImpl();

            Assert.StartsWith(expected, GetPostScriptName(fontManager, FontStyle.Normal, weight, familyName, stretch));
            Assert.StartsWith(expected, GetPostScriptName(fontManager, FontStyle.Normal, FontWeight.Bold, familyName));
            Assert.StartsWith(expected, GetPostScriptName(fontManager, FontStyle.Normal, FontWeight.Normal, familyName));
        }

        [MacOSTheory("macOS specific font")]
        [InlineData(0x4E2D, FontStyle.Normal, FontSimulations.None)]
        [InlineData(0x3042, FontStyle.Normal, FontSimulations.None)]
        [InlineData(0x4E2D, FontStyle.Italic, FontSimulations.Oblique)]
        [InlineData('A', FontStyle.Italic, FontSimulations.None)]
        public void Bold_Character_Match_Should_Find_A_Bold_Face(int codepoint, FontStyle style,
            FontSimulations expected)
        {
            Assert.True(new FontManagerImpl().TryMatchCharacter(codepoint, style, FontWeight.Bold, FontStretch.Normal,
                SystemFamily, CultureInfo.InvariantCulture, out var match));
            Assert.Equal(expected, match.FontSimulations);
        }

        private static string GetPostScriptName(FontManagerImpl fontManager, FontStyle style, FontWeight weight,
            string familyName = SystemFamily, FontStretch stretch = FontStretch.Normal)
        {
            Assert.True(fontManager.TryCreateGlyphTypeface(familyName, style, weight, stretch,
                out var platformTypeface));

            // SkiaSharp hands out one wrapper per native typeface, so it is not disposed here.
            return ((SkiaTypeface)platformTypeface).SKTypeface.PostScriptName;
        }
    }
}
