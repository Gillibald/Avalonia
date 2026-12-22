#nullable enable

using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Base.UnitTests.Media
{
    /// <summary>
    /// The instance a glyph typeface reads for a platform typeface that has a named instance of a
    /// variable font applied, with the traits of Apple's system fonts: weight and width axes in
    /// multiples of the normal design, and instances drawn at another optical size than their own.
    /// </summary>
    public class GlyphTypefacePlatformInstanceTests : ScopedTestBase
    {
        private const string Weight = "wght";
        private const string OpticalSize = "opsz";

        private readonly IDisposable _application;

        public GlyphTypefacePlatformInstanceTests()
        {
            _application = UnitTestApplication.Start(TestServices.MockPlatformRenderInterface);
        }

        public override void Dispose()
        {
            _application.Dispose();
            base.Dispose();
        }

        [Theory]
        [InlineData("Light", FontWeight.Light)]
        [InlineData("Regular", FontWeight.Normal)]
        [InlineData("Bold", FontWeight.Bold)]
        [InlineData("Black", FontWeight.Black)]
        public void Weight_In_Multiples_Of_Normal_Should_Come_From_The_Instance_Name(string name, FontWeight expected)
        {
            var font = CreateMultipleOfNormalFont();
            var index = GetInstanceIndex(font.CreateGlyphTypeface(), name);

            var typeface = CreatePlatformInstance(font, instanceIndex: index);

            Assert.Equal(expected, typeface.Weight);
            Assert.Equal(typeface.CreateNormalizedPosition(null, index), typeface.VariationPosition);
        }

        [Fact]
        public void Weight_In_Multiples_Of_Normal_Should_Be_Normal_When_The_Instance_Name_Has_No_Weight()
        {
            var font = CreateMultipleOfNormalFont();
            var index = GetInstanceIndex(font.CreateGlyphTypeface(), "Bold");

            // The family name, which has no weight in it, becomes the name of every instance.
            font.Mutate("fvar", table =>
            {
                var (instances, count, size) = ReadInstances(table);

                for (var i = 0; i < count; i++)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(instances + i * size), 1);
                }
            });

            Assert.Equal(FontWeight.Normal, CreatePlatformInstance(font, instanceIndex: index).Weight);
        }

        [Fact]
        public void Default_Position_Should_Not_Report_The_Design_Weight_Of_A_Font_In_Multiples_Of_Normal()
        {
            // The OS/2 table of the font Skia declares 5 as its weight.
            var typeface = CreateMultipleOfNormalFont().PatchUInt16("OS/2", 4, 5).CreateGlyphTypeface();

            Assert.True(typeface.VariationPosition.IsDefault);
            Assert.Equal(FontWeight.Normal, typeface.Weight);
        }

        [Fact]
        public void Default_Position_Should_Keep_The_Simulated_Weight_Of_A_Font_In_Multiples_Of_Normal()
        {
            var typeface = CreateMultipleOfNormalFont().CreateGlyphTypeface(FontSimulations.Bold);

            Assert.Equal(FontWeight.Bold, typeface.Weight);
        }

        [Fact]
        public void Instance_In_Multiples_Of_Normal_Should_Be_Found_By_The_Weight_The_Platform_Reports()
        {
            var font = CreateMultipleOfNormalFont();
            var source = font.CreateGlyphTypeface();
            var index = GetInstanceIndex(source, "Bold");
            var drawn = source.WithVariations(null, index);

            var typeface = CreatePlatformInstance(font, drawn: drawn, weight: FontWeight.Bold);

            Assert.Equal(drawn.VariationPosition, typeface.VariationPosition);
            Assert.Equal(FontWeight.Bold, typeface.Weight);
        }

        [Theory]
        [InlineData(0.75, FontStretch.Condensed)]
        [InlineData(1, FontStretch.Normal)]
        [InlineData(1.25, FontStretch.Expanded)]
        public void Width_Should_Be_A_Multiple_Of_The_Normal_Width(double width, FontStretch expected)
        {
            var fvar = new byte[44];

            WriteUInt16(0, 1);    // majorVersion
            WriteUInt16(4, 16);   // axesArrayOffset
            WriteUInt16(6, 2);    // reserved
            WriteUInt16(8, 1);    // axisCount
            WriteUInt16(10, 20);  // axisSize
            WriteUInt16(12, 1);   // instanceCount
            WriteUInt16(14, 8);   // instanceSize
            BinaryPrimitives.WriteUInt32BigEndian(fvar.AsSpan(16), (uint)OpenTypeTag.Parse("wdth"));
            WriteFixed(fvar, 20, 0.625);
            WriteFixed(fvar, 24, 1);
            WriteFixed(fvar, 28, 1.3);
            WriteUInt16(36, 2);   // subfamilyNameID
            WriteFixed(fvar, 40, width);

            var font = SyntheticFont.FromAsset(SyntheticFont.Assets.InterRegular).Replace("fvar", fvar);

            Assert.Equal(expected, CreatePlatformInstance(font, instanceIndex: 0).Stretch);

            void WriteUInt16(int offset, ushort value)
                => BinaryPrimitives.WriteUInt16BigEndian(fvar.AsSpan(offset), value);
        }

        [Theory]
        [InlineData("InterVariable-Regular", 400)]
        [InlineData("InterVariable-SemiBold", 600)]
        [InlineData("InterVariable-Bold", 700)]
        public void Position_Should_Be_The_Named_Weight_At_The_Optical_Size_The_Platform_Draws(string postScriptName,
            int weight)
        {
            // 14 is the lowest optical size of the font, so 12 points are drawn at 14.
            var font = CreateDisplaySizeFont();
            var drawn = font.CreateGlyphTypeface().WithVariations(FontVariationSettings.Parse($"wght={weight}, opsz=14"));

            var typeface = CreatePlatformInstance(font, postScriptName, drawn, weight: (FontWeight)weight);

            Assert.Equal(drawn.VariationPosition, typeface.VariationPosition);
            Assert.Equal((FontWeight)weight, typeface.Weight);
            AssertSameAdvances(drawn, typeface);
        }

        [Fact]
        public void Position_Should_Be_The_Named_Instance_When_The_Platform_Draws_It()
        {
            var font = CreateDisplaySizeFont();
            var source = font.CreateGlyphTypeface();
            var drawn = source.WithVariations(null, GetInstanceIndex(source, "Bold"));

            // The platform reports another weight than the instance has, so only the name finds it.
            var typeface = CreatePlatformInstance(font, "InterVariable-Bold", drawn, weight: FontWeight.Medium);

            Assert.Equal(drawn.VariationPosition, typeface.VariationPosition);
            Assert.Equal(FontWeight.Bold, typeface.Weight);
        }

        [Fact]
        public void Position_Should_Be_The_Named_Instance_When_The_Font_Cannot_Confirm_It()
        {
            var source = CreateDisplaySizeFont().CreateGlyphTypeface();
            var bold = source.WithVariations(null, GetInstanceIndex(source, "Bold"));

            // Without HVAR the font has only the advances of its default instance.
            var typeface = CreatePlatformInstance(CreateDisplaySizeFont().Remove("HVAR"), "InterVariable-Bold", bold,
                weight: FontWeight.Bold);

            Assert.Equal(bold.VariationPosition, typeface.VariationPosition);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Instance_Without_A_PostScript_Name_Should_Be_Found_By_The_Name_Apple_Composes(bool hasNameField)
        {
            var font = CreateDisplaySizeFont();

            var bold = GetInstanceIndex(font.CreateGlyphTypeface(), "Bold");

            // Name 1 has a space in it: Inter Variable.
            font.Mutate("fvar", table =>
            {
                var (instances, _, size) = ReadInstances(table);

                BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(instances + bold * size), 1);
            });

            font.Replace("fvar", RemovePostScriptNames(font.GetTable("fvar"), hasNameField));

            var drawn = font.CreateGlyphTypeface().WithVariations(null, bold);

            var typeface = CreatePlatformInstance(font, "InterVariable_Inter-Variable", drawn, weight: FontWeight.Medium);

            Assert.Equal(drawn.VariationPosition, typeface.VariationPosition);
        }

        [Fact]
        public void Unknown_PostScript_Name_Should_Fall_Back_To_The_Drawn_Advances()
        {
            var font = CreateDisplaySizeFont();
            var source = font.CreateGlyphTypeface();
            var drawn = source.WithVariations(null, GetInstanceIndex(source, "Bold"));

            var typeface = CreatePlatformInstance(font, "Unknown-Bold", drawn, weight: FontWeight.Bold);

            Assert.Equal(drawn.VariationPosition, typeface.VariationPosition);
        }

        private static GlyphTypeface CreatePlatformInstance(SyntheticFont font, string? postScriptName = null,
            GlyphTypeface? drawn = null, FontWeight weight = FontWeight.Normal, int? instanceIndex = null)
            => new(new PlatformInstance(font.ToPlatformTypeface(), postScriptName, drawn, weight, instanceIndex));

        private static int GetInstanceIndex(GlyphTypeface typeface, string name)
            => typeface.NamedInstances.Single(x => x.Name == name).Index;

        private static void AssertSameAdvances(GlyphTypeface expected, GlyphTypeface actual)
        {
            foreach (var character in "Hamburg")
            {
                var glyph = expected.CharacterToGlyphMap[character];

                Assert.True(expected.TryGetHorizontalGlyphAdvance(glyph, out var expectedAdvance));
                Assert.True(actual.TryGetHorizontalGlyphAdvance(glyph, out var actualAdvance));
                Assert.Equal(expectedAdvance, actualAdvance);
            }
        }

        /// <summary>
        /// Inter with its weight axis and the weights of its named instances divided by 400.
        /// </summary>
        private static SyntheticFont CreateMultipleOfNormalFont()
        {
            return SyntheticFont.FromAsset(SyntheticFont.Assets.InterVariable).Mutate("fvar", table =>
            {
                var axis = FindAxis(table, Weight, out var record);

                Divide(record + 4);
                Divide(record + 8);
                Divide(record + 12);

                var (instances, count, size) = ReadInstances(table);

                for (var i = 0; i < count; i++)
                {
                    Divide(instances + i * size + 4 + axis * 4);
                }

                void Divide(int offset) => BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(offset),
                    BinaryPrimitives.ReadInt32BigEndian(table.AsSpan(offset)) / 400);
            });
        }

        /// <summary>
        /// Inter, whose optical size axis runs from 14 to 32, with its named instances at size 28.
        /// </summary>
        private static SyntheticFont CreateDisplaySizeFont()
        {
            return SyntheticFont.FromAsset(SyntheticFont.Assets.InterVariable).Mutate("fvar", table =>
            {
                var axis = FindAxis(table, OpticalSize, out _);
                var (instances, count, size) = ReadInstances(table);

                for (var i = 0; i < count; i++)
                {
                    WriteFixed(table, instances + i * size + 4 + axis * 4, 28);
                }
            });
        }

        /// <summary>
        /// Drops the PostScript name IDs of the instances, or sets them to 0xFFFF, which states that
        /// there is no name.
        /// </summary>
        private static byte[] RemovePostScriptNames(byte[] table, bool keepField)
        {
            var (instances, count, size) = ReadInstances(table);

            if (keepField)
            {
                for (var i = 0; i < count; i++)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(instances + (i + 1) * size - 2), 0xFFFF);
                }

                return table;
            }

            var result = table.AsSpan(0, instances + count * (size - 2)).ToArray();

            for (var i = 0; i < count; i++)
            {
                table.AsSpan(instances + i * size, size - 2).CopyTo(result.AsSpan(instances + i * (size - 2)));
            }

            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(14), (ushort)(size - 2));

            return result;
        }

        private static int FindAxis(byte[] table, string tag, out int record)
        {
            var count = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(8));

            for (var i = 0; i < count; i++)
            {
                record = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(4)) +
                         i * BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(10));

                if (BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(record)) == (uint)OpenTypeTag.Parse(tag))
                {
                    return i;
                }
            }

            throw new InvalidOperationException($"The font has no {tag} axis.");
        }

        private static (int Offset, int Count, int Size) ReadInstances(byte[] table)
            => (BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(4)) +
                BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(8)) *
                BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(10)),
                BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(12)),
                BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(14)));

        private static void WriteFixed(byte[] table, int offset, double value)
            => BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(offset), (int)Math.Round(value * 65536));

        /// <summary>
        /// A platform typeface that draws the advances of another glyph typeface and names the
        /// instance by its PostScript name, its index or neither.
        /// </summary>
        private sealed class PlatformInstance : IPlatformTypeface, IPlatformVariableInstance
        {
            private readonly IPlatformTypeface _tables;
            private readonly GlyphTypeface? _drawn;
            private readonly int? _instanceIndex;

            public PlatformInstance(IPlatformTypeface tables, string? postScriptName, GlyphTypeface? drawn,
                FontWeight weight, int? instanceIndex)
            {
                _tables = tables;
                _drawn = drawn;
                _instanceIndex = instanceIndex;
                InstancePostScriptName = postScriptName;
                Weight = weight;
            }

            public string FamilyName => _tables.FamilyName;

            public FontWeight Weight { get; }

            public FontStyle Style => FontStyle.Normal;

            public FontStretch Stretch => FontStretch.Normal;

            public FontSimulations FontSimulations => FontSimulations.None;

            public bool MayBeNamedInstance => true;

            public FontWeight InstanceWeight => Weight;

            public FontStretch InstanceStretch => Stretch;

            public string? InstancePostScriptName { get; }

            public bool TryGetNamedInstanceIndex(out int instanceIndex)
            {
                instanceIndex = _instanceIndex ?? -1;

                return _instanceIndex is not null;
            }

            public bool TryGetGlyphAdvances(ReadOnlySpan<ushort> glyphIndices, Span<float> advances)
            {
                if (_drawn is null)
                {
                    return false;
                }

                for (var i = 0; i < glyphIndices.Length; i++)
                {
                    Assert.True(_drawn.TryGetHorizontalGlyphAdvance(glyphIndices[i], out var advance));

                    advances[i] = advance;
                }

                return true;
            }

            public bool TryGetTable(OpenTypeTag tag, out ReadOnlyMemory<byte> table)
                => _tables.TryGetTable(tag, out table);

            public bool TryGetStream([NotNullWhen(true)] out Stream? stream) => _tables.TryGetStream(out stream);

            public void Dispose() => _tables.Dispose();
        }
    }
}
