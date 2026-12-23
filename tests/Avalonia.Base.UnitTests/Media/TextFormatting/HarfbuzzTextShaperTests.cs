using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Base.UnitTests.Media.Fonts;
using Avalonia.Base.UnitTests.Media.Fonts.Tables;
using Avalonia.Harfbuzz;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Base.UnitTests.Media.TextFormatting;

public class HarfBuzzTextShaperTests
{
    private static readonly string s_InterFontUri =
        "resm:Avalonia.Base.UnitTests.Assets.Inter-Regular.ttf?assembly=Avalonia.Base.UnitTests";

    // Inter subset to "abc" and space, with no tab glyph, and one normal track: 0 FUnits at 12 pt, -200 FUnits at 24 pt.
    private static readonly string s_TrakTestFontUri =
        "resm:Avalonia.Base.UnitTests.Assets.TrakTest.ttf?assembly=Avalonia.Base.UnitTests";

    private readonly HarfBuzzTextShaper _shaper;
    
    private TestServices Services => TestServices.MockThreadingInterface.With(
        textShaperImpl: _shaper);

    public HarfBuzzTextShaperTests()
    {
        _shaper = new HarfBuzzTextShaper();
    }

    [Fact]
    public void ShapeText_WithValidInput_ReturnsShapedBuffer()
    {
        using (UnitTestApplication.Start(Services))
        {
            var text = "Hello World".AsMemory();
            var options = CreateTextShaperOptions();
            
            var result = _shaper.ShapeText(text, options);
            
            Assert.NotNull(result);
            Assert.Equal(text.Length, result.Length);
        }
    }

    [Fact]
    public void ShapeText_WithEmptyString_ReturnsEmptyShapedBuffer()
    {
        using (UnitTestApplication.Start(Services))
        {
            var text = "".AsMemory();
            var options = CreateTextShaperOptions();
            
            var result = _shaper.ShapeText(text, options);
            
            Assert.NotNull(result);
            Assert.Equal(0, result.Length);
        }
    }

    [Fact]
    public void ShapeText_WithTabCharacter_ReplacesWithSpace()
    {
        using (UnitTestApplication.Start(Services))
        {
            var text = "Hello\tWorld".AsMemory();
            var options = CreateTextShaperOptions();
            
            var result = _shaper.ShapeText(text, options);
            
            Assert.NotNull(result);
            Assert.True(result.Length == 11);
        }
    }

    [Fact]
    public void ShapeText_WithTabCharacter_In_Symbol_Font_Uses_Symbol_Space_Glyph()
    {
        using (UnitTestApplication.Start(Services))
        {
            var glyphTypeface = SymbolCmapTests.CreateSymbolTypeface();
            var map = glyphTypeface.CharacterToGlyphMap;

            var result = _shaper.ShapeText("\tA".AsMemory(), new TextShaperOptions(glyphTypeface, 16));

            Assert.Equal(3, result.Length);
            Assert.NotEqual(0, map[0xF020]);
            Assert.Equal(map[0xF020], result[1].GlyphIndex);
        }
    }

    [Fact]
    public void ShapeText_WithCRLF_MergesBreakPair()
    {
        using (UnitTestApplication.Start(Services))
        {
            var text = "Line1\r\nLine2".AsMemory();
            var options = CreateTextShaperOptions();
            
            var result = _shaper.ShapeText(text, options);
            
            Assert.NotNull(result);
            Assert.NotEqual(0.0, result[5].GlyphAdvance);
        }
    }
    
    [Fact]
    public void ShapeText_EndWithCRLF_MergesBreakPair()
    {
        using (UnitTestApplication.Start(Services))
        {
            var text = "Line1\r\n".AsMemory();
            var options = CreateTextShaperOptions();
            
            var result = _shaper.ShapeText(text, options);
            
            Assert.NotNull(result);
            Assert.Equal(0.0, result[5].GlyphAdvance);
        }
    }

    [Fact]
    public void ShapeText_WithSlicedMemory_ClusterValuesAreSliceRelative()
    {
        using (UnitTestApplication.Start(Services))
        {
            var fullString = new string('A', 1000) + "Hello" + new string('B', 1000);
            var sliced = fullString.AsMemory().Slice(1000, 5);

            var options = CreateTextShaperOptions();

            var result = _shaper.ShapeText(sliced, options);

            Assert.NotNull(result);
            Assert.Equal(5, result.Length);

            for (var i = 0; i < result.Length; i++)
            {
                Assert.True(result[i].GlyphCluster >= 0 && result[i].GlyphCluster < 5,
                    $"Glyph cluster at index {i} was {result[i].GlyphCluster}, expected a value in [0, 5).");
            }
        }
    }

    [Theory]
    [InlineData(12, 0)]
    [InlineData(18, -100)]
    [InlineData(24, -200)]
    public void ShapeText_AppliesTrackingForFontRenderingEmSize(double fontSize, double expectedTracking)
    {
        using (UnitTestApplication.Start(Services))
        {
            var typeface = LoadTypeface(s_TrakTestFontUri);

            var result = _shaper.ShapeText("a".AsMemory(), new TextShaperOptions(typeface, fontSize));

            var glyph = typeface.CharacterToGlyphMap['a'];
            Assert.True(typeface.TryGetHorizontalGlyphAdvance(glyph, out var designAdvance));

            var expectedAdvance = (designAdvance + expectedTracking) * fontSize / typeface.Metrics.DesignEmHeight;

            Assert.Equal(expectedAdvance, result[0].GlyphAdvance, 6);
        }
    }

    [Theory]
    [InlineData(9)]
    [InlineData(24)]
    public void ShapeText_TrakWithoutStat_AppliesNoTracking(double fontSize)
    {
        using (UnitTestApplication.Start(Services))
        {
            using var stream = new StandardAssetLoader().Open(new Uri(s_TrakTestFontUri));
            using var copy = new System.IO.MemoryStream();
            stream.CopyTo(copy);

            var data = copy.ToArray();
            var statRecord = data.AsSpan().IndexOf("STAT"u8);
            Assert.InRange(statRecord, 12, 300);

            // An unknown tag that keeps the table directory sorted.
            "STAX"u8.CopyTo(data.AsSpan(statRecord));

            var typeface = new GlyphTypeface(UnmanagedFontMemory.LoadFromStream(new System.IO.MemoryStream(data)));

            var result = _shaper.ShapeText("a".AsMemory(), new TextShaperOptions(typeface, fontSize));

            Assert.True(typeface.TryGetHorizontalGlyphAdvance(typeface.CharacterToGlyphMap['a'], out var designAdvance));
            Assert.Equal(designAdvance * fontSize / typeface.Metrics.DesignEmHeight, result[0].GlyphAdvance, 6);
        }
    }

    [Fact]
    public void ShapeText_AlternatingSizes_KeepsTrackingPerSize()
    {
        using (UnitTestApplication.Start(Services))
        {
            var typeface = LoadTypeface(s_TrakTestFontUri);

            var at12 = _shaper.ShapeText("a".AsMemory(), new TextShaperOptions(typeface, 12))[0].GlyphAdvance;
            var at24 = _shaper.ShapeText("a".AsMemory(), new TextShaperOptions(typeface, 24))[0].GlyphAdvance;
            var at12Again = _shaper.ShapeText("a".AsMemory(), new TextShaperOptions(typeface, 12))[0].GlyphAdvance;

            Assert.Equal(at12, at12Again);
            Assert.True(at24 < 2 * at12);
        }
    }

    [Fact]
    public void ShapeText_ManyDistinctSizes_AppliesTrackingForEachSize()
    {
        using (UnitTestApplication.Start(Services))
        {
            var typeface = LoadTypeface(s_TrakTestFontUri);

            var glyph = typeface.CharacterToGlyphMap['a'];
            Assert.True(typeface.TryGetHorizontalGlyphAdvance(glyph, out var designAdvance));

            for (var fontSize = 12.0; fontSize <= 24.0; fontSize += 0.25)
            {
                var result = _shaper.ShapeText("a".AsMemory(), new TextShaperOptions(typeface, fontSize));

                var tracking = -200 * (fontSize - 12) / 12;
                var unitScale = fontSize / typeface.Metrics.DesignEmHeight;
                var expectedAdvance = (designAdvance + tracking) * unitScale;

                // HarfBuzz rounds the interpolated tracking to whole font units.
                var tolerance = 0.5 * unitScale + 1e-9;

                Assert.InRange(result[0].GlyphAdvance, expectedAdvance - tolerance, expectedAdvance + tolerance);
            }
        }
    }

    [Fact]
    public void ShapeText_ConcurrentSizesOnSharedTypeface_KeepsTrackingPerSize()
    {
        using (UnitTestApplication.Start(Services))
        {
            var typeface = LoadTypeface(s_TrakTestFontUri);

            var expectedAt12 = _shaper.ShapeText("a".AsMemory(), new TextShaperOptions(typeface, 12))[0].GlyphAdvance;
            var expectedAt24 = _shaper.ShapeText("a".AsMemory(), new TextShaperOptions(typeface, 24))[0].GlyphAdvance;

            using var start = new Barrier(2);

            double ShapeRepeatedly(double fontSize, double expected)
            {
                start.SignalAndWait();

                for (var i = 0; i < 2000; i++)
                {
                    var advance = _shaper.ShapeText("a".AsMemory(), new TextShaperOptions(typeface, fontSize))[0].GlyphAdvance;

                    if (advance != expected)
                    {
                        return advance;
                    }
                }

                return expected;
            }

            var at12 = Task.Run(() => ShapeRepeatedly(12, expectedAt12));
            var at24 = Task.Run(() => ShapeRepeatedly(24, expectedAt24));

            Assert.Equal(expectedAt12, at12.GetAwaiter().GetResult());
            Assert.Equal(expectedAt24, at24.GetAwaiter().GetResult());
        }
    }

    [Theory]
    [InlineData(12, 0)]
    [InlineData(24, 0)]
    [InlineData(24, 2)]
    public void ShapeText_TabWithoutIncrementalTabWidth_MatchesFourShapedSpaces(double fontSize, double letterSpacing)
    {
        using (UnitTestApplication.Start(Services))
        {
            var typeface = LoadTypeface(s_TrakTestFontUri);
            var options = new TextShaperOptions(typeface, fontSize, letterSpacing: letterSpacing);

            var spaces = _shaper.ShapeText("    ".AsMemory(), options);
            var tab = _shaper.ShapeText("\t".AsMemory(), options);

            var spacesWidth = 0.0;

            for (var i = 0; i < spaces.Length; i++)
            {
                spacesWidth += spaces[i].GlyphAdvance;
            }

            Assert.Equal(spacesWidth, tab[0].GlyphAdvance, 6);
        }
    }

    private static GlyphTypeface LoadTypeface(string uri)
    {
        var assetLoader = new StandardAssetLoader();

        using var stream = assetLoader.Open(new Uri(uri));

        return new GlyphTypeface(UnmanagedFontMemory.LoadFromStream(stream));
    }

    private TextShaperOptions CreateTextShaperOptions(
        sbyte bidiLevel = 0,
        double letterSpacing = 0,
        double fontSize = 16)
    {
        var assetLoader = new StandardAssetLoader();

        using var stream = assetLoader.Open(new Uri(s_InterFontUri));

        var typeface = new GlyphTypeface(UnmanagedFontMemory.LoadFromStream(stream));

        return new TextShaperOptions(
            typeface,
            fontSize,
            bidiLevel,
            letterSpacing: letterSpacing);
    }
}
