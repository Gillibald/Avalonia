using System;
using System.Buffers.Binary;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Base.UnitTests.Media
{
    /// <summary>
    /// The position of an instance the platform applied inside a typeface it names by its PostScript name.
    /// </summary>
    public class PlatformInstancePositionTests
    {
        private const float NamedOpticalSize = 28;

        [Theory]
        [InlineData("InterVariable-SemiBold", 600)]
        [InlineData("InterVariable-Bold", 700)]
        [InlineData("InterVariable-Regular", 400)]
        public void Position_Should_Be_The_Named_Weight_At_The_Optical_Size_The_Platform_Draws(string name, float weight)
        {
            // The named instances of Apple's system font are at optical size 28, but a typeface matched
            // without a size is drawn at 12 points.
            var drawn = Create().WithVariations(FontVariationSettings.Parse(FormattableString.Invariant($"wght={weight}, opsz=14")));

            Assert.Equal(drawn.VariationPosition, GetPlatformPosition(name, drawn));
        }

        [Fact]
        public void Position_Should_Be_The_Named_Instance_When_The_Platform_Draws_It()
        {
            var drawn = Create().WithVariations(FontVariationSettings.Parse("wght=700, opsz=28"));

            Assert.Equal(drawn.VariationPosition, GetPlatformPosition("InterVariable-Bold", drawn));
        }

        [Fact]
        public void Position_Should_Be_The_Named_Instance_When_The_Font_Cannot_Confirm_It()
        {
            var font = CreateFont().Remove("HVAR").Remove("gvar");
            var typeface = font.CreateGlyphTypeface();
            var bold = typeface.CreateNormalizedPosition(null, typeface.NamedInstances.Single(x => x.Name == "Bold").Index);

            Assert.Equal(bold, GetPlatformPosition("InterVariable-Bold", Create(), font));
        }

        [Fact]
        public void Instances_Without_A_PostScript_Name_Should_Be_Found_By_The_Name_Apple_Composes()
        {
            // The records of these instances end after their coordinates.
            var font = CreateFont();

            font.Replace("fvar", RemovePostScriptNames(font.GetTable("fvar")));

            var typeface = font.CreateGlyphTypeface();

            Assert.All(typeface.NamedInstances, x => Assert.Null(x.PostScriptNameId));

            var bold = typeface.CreateNormalizedPosition(null, typeface.NamedInstances.Single(x => x.Name == "Bold").Index);

            Assert.Equal(bold, GetPlatformPosition("InterVariable_Bold",
                Create().WithVariations(FontVariationSettings.Parse("wght=700, opsz=28")), font));
        }

        private static NormalizedVariationPosition GetPlatformPosition(string postScriptName, GlyphTypeface drawn,
            SyntheticFont? font = null)
        {
            var typeface = new GlyphTypeface(new PlatformFontMemory((font ?? CreateFont()).ToFontMemory(),
                postScriptName, drawn));

            return typeface.GetPlatformInstancePosition();
        }

        private static GlyphTypeface Create() => CreateFont().CreateGlyphTypeface();

        /// <summary>
        /// Inter, whose optical size axis runs from 14 to 32, with its named instances at size 28.
        /// </summary>
        private static SyntheticFont CreateFont()
        {
            return SyntheticFont.FromAsset(SyntheticFont.Assets.InterVariable).Mutate("fvar", table =>
            {
                var (instances, count, size) = ReadInstances(table);

                for (var i = 0; i < count; i++)
                {
                    BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(instances + i * size + 4), (int)(NamedOpticalSize * 65536));
                }
            });
        }

        private static byte[] RemovePostScriptNames(byte[] table)
        {
            var (instances, count, size) = ReadInstances(table);
            var result = table.AsSpan(0, instances + count * (size - 2)).ToArray();

            for (var i = 0; i < count; i++)
            {
                table.AsSpan(instances + i * size, size - 2).CopyTo(result.AsSpan(instances + i * (size - 2)));
            }

            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(14), (ushort)(size - 2));

            return result;
        }

        private static (int Offset, int Count, int Size) ReadInstances(byte[] table)
            => (BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(4)) +
                BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(8)) *
                BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(10)),
                BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(12)),
                BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(14)));

        private sealed class PlatformFontMemory : IFontMemory, IPlatformVariableInstance
        {
            private readonly IFontMemory _tables;
            private readonly GlyphTypeface _drawn;

            public PlatformFontMemory(IFontMemory tables, string postScriptName, GlyphTypeface drawn)
            {
                _tables = tables;
                _drawn = drawn;
                InstancePostScriptName = postScriptName;
            }

            public bool MayBeNamedInstance => true;

            public FontWeight InstanceWeight => _drawn.Weight;

            public FontStretch InstanceStretch => _drawn.Stretch;

            public string? InstancePostScriptName { get; }

            public bool TryGetNamedInstanceIndex(out int instanceIndex)
            {
                instanceIndex = -1;

                return false;
            }

            public bool TryGetGlyphAdvances(ReadOnlySpan<ushort> glyphIndices, Span<float> advances)
            {
                for (var i = 0; i < glyphIndices.Length; i++)
                {
                    Assert.True(_drawn.TryGetHorizontalGlyphAdvance(glyphIndices[i], out var advance));

                    advances[i] = advance;
                }

                return true;
            }

            public bool TryGetTable(OpenTypeTag tag, out ReadOnlyMemory<byte> table) => _tables.TryGetTable(tag, out table);

            public void Dispose() => _tables.Dispose();
        }
    }
}
