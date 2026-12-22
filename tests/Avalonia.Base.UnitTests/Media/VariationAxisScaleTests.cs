using System;
using System.Buffers.Binary;
using System.Linq;
using Avalonia.Base.UnitTests.Media.Fonts.Tables;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Base.UnitTests.Media
{
    /// <summary>
    /// The weight and width axes of Apple's original variation fonts, such as Skia, are multiples of the
    /// normal design (1 is normal) instead of the OpenType units.
    /// </summary>
    public class VariationAxisScaleTests
    {
        [Theory]
        [InlineData("Light", FontWeight.Light)]
        [InlineData("Bold", FontWeight.Bold)]
        [InlineData("Black", FontWeight.Black)]
        public void Named_Instance_Should_Report_The_Weight_Of_Its_Name(string name, FontWeight expected)
        {
            var typeface = CreateMultipleOfNormalFont();
            var instance = typeface.NamedInstances.First(x => x.Name == name);

            var varied = typeface.WithVariation(typeface.CreateNormalizedPosition(null, instance.Index));

            Assert.NotSame(typeface, varied);
            Assert.Equal(expected, varied.Weight);
            Assert.Equal(FontStretch.Normal, varied.Stretch);
        }

        [Fact]
        public void Default_Position_Should_Report_The_Weight_Of_Its_Name()
        {
            // The OS/2 table of the font Skia declares 5 as its weight.
            var typeface = CreateMultipleOfNormalFont(os2Weight: 5);

            Assert.Equal(FontWeight.Normal, typeface.Weight);
            Assert.Equal(FontWeight.Bold, typeface.WithVariations(FontVariationSettings.Parse("wght=1.75")).Weight);
        }

        [Fact]
        public void Position_Without_A_Named_Instance_Should_Keep_The_Weight_Of_The_Font()
        {
            var typeface = CreateMultipleOfNormalFont();

            Assert.Equal(typeface.Weight, typeface.WithVariations(FontVariationSettings.Parse("wght=1.01")).Weight);
        }

        [Theory]
        [InlineData(FontWeight.Light, "Light")]
        [InlineData(FontWeight.Bold, "Bold")]
        [InlineData(FontWeight.Black, "Black")]
        public void Requested_Weight_Should_Resolve_To_Its_Named_Instance(FontWeight weight, string name)
        {
            using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
            {
                var typeface = CreateMultipleOfNormalFont();
                var collection = new TestFontCollection();

                Assert.True(collection.TryAddGlyphTypeface(typeface));
                Assert.True(collection.TryGetGlyphTypeface(typeface.FamilyName, FontStyle.Normal, weight,
                    FontStretch.Normal, out var match));

                var instance = typeface.NamedInstances.First(x => x.Name == name);

                Assert.Equal(typeface.CreateNormalizedPosition(null, instance.Index), match.VariationPosition);
                Assert.Equal(weight, match.Weight);
                Assert.Equal(FontSimulations.None, match.FontSimulations);
            }
        }

        [Theory]
        [InlineData(0.75, FontStretch.Condensed)]
        [InlineData(1.25, FontStretch.Expanded)]
        public void Width_Should_Be_A_Multiple_Of_The_Normal_Width(double wdth, FontStretch expected)
        {
            var fvar = new BigEndianBuffer();

            fvar.UInt16(1);   // majorVersion
            fvar.UInt16(0);   // minorVersion
            fvar.UInt16(16);  // axesArrayOffset
            fvar.UInt16(2);   // reserved
            fvar.UInt16(1);   // axisCount
            fvar.UInt16(20);  // axisSize
            fvar.UInt16(0);   // instanceCount
            fvar.UInt16(0);   // instanceSize
            fvar.Tag("wdth");
            fvar.Fixed(0.625);
            fvar.Fixed(1);
            fvar.Fixed(1.3);
            fvar.UInt16(0);   // flags
            fvar.UInt16(0);   // axisNameID

            var typeface = SyntheticFont.FromAsset(SyntheticFont.Assets.InterRegular)
                .Replace("fvar", fvar.ToArray()).CreateGlyphTypeface();

            Assert.Equal(expected, typeface.WithVariations(new FontVariationSettings(
                new[] { new FontVariation(OpenTypeTag.Parse("wdth"), wdth) })).Stretch);

            using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface))
            {
                var collection = new TestFontCollection();

                Assert.True(collection.TryAddGlyphTypeface(typeface));
                Assert.True(collection.TryGetGlyphTypeface(typeface.FamilyName, FontStyle.Normal, FontWeight.Normal,
                    expected, out var match));
                Assert.Equal(expected, match.Stretch);
                Assert.True(match.TryGetUserAxisValue(match.VariationPosition, OpenTypeTag.Parse("wdth"), out var width));
                Assert.Equal(wdth, width, 3);
            }
        }

        /// <summary>
        /// Inter with its weight axis and named instances divided by 400.
        /// </summary>
        private static GlyphTypeface CreateMultipleOfNormalFont(ushort os2Weight = 400)
        {
            return SyntheticFont.FromAsset(SyntheticFont.Assets.InterVariable).PatchUInt16("OS/2", 4, os2Weight).Mutate("fvar", table =>
            {
                var axes = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(4));
                var axisCount = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(8));
                var axisSize = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(10));
                var instanceCount = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(12));
                var instanceSize = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(14));

                for (var axis = 0; axis < axisCount; axis++)
                {
                    var record = axes + axis * axisSize;

                    if (BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(record)) != 0x77676874) // wght
                    {
                        continue;
                    }

                    Divide(record + 4);
                    Divide(record + 8);
                    Divide(record + 12);

                    for (var instance = 0; instance < instanceCount; instance++)
                    {
                        Divide(axes + axisCount * axisSize + instance * instanceSize + 4 + axis * 4);
                    }
                }

                void Divide(int offset) => BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(offset),
                    BinaryPrimitives.ReadInt32BigEndian(table.AsSpan(offset)) / 400);
            }).CreateGlyphTypeface();
        }

        private sealed class TestFontCollection : FontCollectionBase
        {
            public override Uri Key { get; } = new Uri("fonts:Test", UriKind.Absolute);
        }
    }
}
