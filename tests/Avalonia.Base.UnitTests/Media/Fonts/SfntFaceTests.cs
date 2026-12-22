using Avalonia.Media.Fonts.Rasterization;
using Avalonia.Media.TextFormatting;
using Moq;
using System.Collections.Generic;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Base.UnitTests.Media.Fonts
{
    public class SfntFaceTests
    {
        private const string InterFontUri = "resm:Avalonia.Base.UnitTests.Assets.Inter-Regular.ttf?assembly=Avalonia.Base.UnitTests";

        private static readonly OpenTypeTag s_nameTag = new OpenTypeTag('n', 'a', 'm', 'e');
        private static readonly OpenTypeTag s_cmapTag = new OpenTypeTag('c', 'm', 'a', 'p');

        [Fact]
        public void Should_Load_Single_Face_From_Stream()
        {
            using var stream = OpenInterStream();

            Assert.True(SfntFace.TryLoad(stream, out var face));

            using (face)
            {
                Assert.Equal(0, face.FaceIndex);
                Assert.True(face.TryGetTable(s_nameTag, out var nameTable));
                Assert.True(nameTable.Length > 0);
                Assert.True(face.TryGetTable(s_cmapTag, out _));
                Assert.True(face.TryGetFontFileData(out var data, out var faceIndex));
                Assert.Equal(0, faceIndex);
                Assert.Equal(stream.Length, data.Length);
            }
        }

        [Fact]
        public void Should_Load_Faces_From_TrueType_Collection()
        {
            var font = ReadInterBytes();
            var ttc = BuildTtc(font, faceCount: 2);

            for (var i = 0; i < 2; i++)
            {
                Assert.True(SfntFace.TryLoad(new MemoryStream(ttc), i, out var face));

                using (face)
                {
                    Assert.Equal(i, face.FaceIndex);
                    Assert.True(face.TryGetTable(s_nameTag, out _));
                    Assert.True(face.TryGetFontFileData(out var data, out var faceIndex));
                    Assert.Equal(i, faceIndex);
                    Assert.Equal(ttc.Length, data.Length);

                    Assert.True(face.TryGetTable(s_nameTag, out var names));
                    Assert.NotEqual(0, names.Length);
                }
            }
        }

        [Fact]
        public void Should_Reject_Invalid_Face_Index()
        {
            var font = ReadInterBytes();
            var ttc = BuildTtc(font, faceCount: 2);

            Assert.False(SfntFace.TryLoad(new MemoryStream(ttc), 2, out _));
            Assert.False(SfntFace.TryLoad(new MemoryStream(ttc), -1, out _));

            // Single-face files only have face index zero.
            Assert.False(SfntFace.TryLoad(new MemoryStream(font), 1, out _));
        }

        [Fact]
        public void Should_Reject_Invalid_Font_Data()
        {
            // Too short for a table directory header.
            Assert.False(SfntFace.TryLoad(new MemoryStream(new byte[4]), out _));

            // Directory header claims more table records than the data can hold.
            var truncated = new byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(truncated.AsSpan(0), 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(truncated.AsSpan(4), ushort.MaxValue);

            Assert.False(SfntFace.TryLoad(new MemoryStream(truncated), out _));

            // A directory without any tables.
            var empty = new byte[12];
            BinaryPrimitives.WriteUInt32BigEndian(empty.AsSpan(0), 0x00010000);

            Assert.False(SfntFace.TryLoad(new MemoryStream(empty), out _));
        }

        [Fact]
        public void Should_Reject_Table_With_Out_Of_Bounds_Offset()
        {
            // One table record whose offset and length point far beyond the end of the data.
            var data = new byte[12 + 16];
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0), 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12), s_nameTag);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20), 0xFFFF0000);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(24), 0xFFFF0000);

            Assert.True(SfntFace.TryLoad(new MemoryStream(data), out var face));

            using (face)
            {
                Assert.False(face.TryGetTable(s_nameTag, out _));
            }
        }

        [Fact]
        public void Should_Accept_Otto_Sfnt_Version()
        {
            // Patch the sfnt version tag to 'OTTO'; the table directory itself is format-agnostic.
            var font = ReadInterBytes();
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(0), 0x4F54544F);

            Assert.True(SfntFace.TryLoad(new MemoryStream(font), out var face));

            using (face)
            {
                Assert.True(face.TryGetTable(s_nameTag, out var names));
                Assert.NotEqual(0, names.Length);
            }
        }

        [Fact]
        public void Should_Load_Face_From_File_Path()
        {
            var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".ttf");

            try
            {
                File.WriteAllBytes(path, ReadInterBytes());

                Assert.True(SfntFace.TryLoad(path, 0, out var face));

                using (face)
                {
                    Assert.True(face.TryGetTable(s_nameTag, out var names));
                    Assert.NotEqual(0, names.Length);
                }
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void Should_Not_Load_Missing_File()
        {
            var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".ttf");

            Assert.False(SfntFace.TryLoad(path, 0, out _));
        }

        [Fact]
        public void Clone_Should_Share_Underlying_Data()
        {
            using var stream = OpenInterStream();

            Assert.True(SfntFace.TryLoad(stream, out var face));

            var clone = face.Clone();

            // The original's reference is released; the clone must keep the shared data alive.
            face.Dispose();

            Assert.False(face.TryGetTable(s_nameTag, out _));
            Assert.True(clone.TryGetTable(s_nameTag, out var nameTable));
            Assert.True(nameTable.Length > 0);

            clone.Dispose();

            Assert.False(clone.TryGetTable(s_nameTag, out _));
        }

        [Fact]
        public void LoadFaces_Should_Load_Every_Face_Of_A_Collection()
        {
            var faces = SfntFace.LoadFaces(new MemoryStream(BuildTtc(ReadInterBytes(), faceCount: 3)));

            Assert.Equal(new[] { 0, 1, 2 }, faces.Select(x => x.FaceIndex));

            foreach (var face in faces)
            {
                face.Dispose();
            }
        }

        [Fact]
        public void LoadFaces_Should_Limit_The_Number_Of_Faces()
        {
            var faces = SfntFace.LoadFaces(new MemoryStream(BuildTtc(ReadInterBytes(), faceCount: 10000)));

            Assert.InRange(faces.Count, 1, 4096);

            foreach (var face in faces)
            {
                face.Dispose();
            }
        }

        private static Stream OpenInterStream() => SfntFaceTestHelper.OpenAsset(InterFontUri);

        private static byte[] ReadInterBytes()
        {
            using var stream = OpenInterStream();
            using var ms = new MemoryStream();

            stream.CopyTo(ms);

            return ms.ToArray();
        }

        [Fact]
        public void Should_Write_A_Collection_Face_As_A_Standalone_Font()
        {
            var font = ReadInterBytes();
            var ttc = BuildTtc(font, faceCount: 2);

            Assert.True(SfntFace.TryLoad(new MemoryStream(ttc), 1, out var face));

            using (face)
            {
                Assert.True(face.TryCreateStandaloneFontData(out var standalone));
                Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(font), BinaryPrimitives.ReadUInt32BigEndian(standalone));
                Assert.True(SfntFace.TryLoad(new MemoryStream(standalone), 0, out var single));

                using (single)
                {
                    var numTables = BinaryPrimitives.ReadUInt16BigEndian(standalone.AsSpan(4));
                    var entrySelector = BinaryPrimitives.ReadUInt16BigEndian(standalone.AsSpan(8));

                    Assert.Equal(BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4)), numTables);
                    Assert.Equal(16 << entrySelector, BinaryPrimitives.ReadUInt16BigEndian(standalone.AsSpan(6)));
                    Assert.True(1 << entrySelector <= numTables && 2 << entrySelector > numTables);

                    for (var i = 0; i < numTables; i++)
                    {
                        var record = standalone.AsSpan(12 + i * 16, 16);
                        var tag = (OpenTypeTag)BinaryPrimitives.ReadUInt32BigEndian(record);
                        var checksum = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(4));
                        var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(record.Slice(8));
                        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(record.Slice(12));

                        Assert.Equal(0, offset % 4);
                        Assert.True(face.TryGetTable(tag, out var original));
                        Assert.True(single.TryGetTable(tag, out var copy));
                        Assert.Equal(original.Length, length);

                        // The head table differs only in checkSumAdjustment, which the table's
                        // checksum counts as zero.
                        var expected = original.ToArray();
                        var actual = copy.ToArray();

                        if (tag == s_headTag)
                        {
                            expected.AsSpan(8, 4).Clear();
                            actual.AsSpan(8, 4).Clear();
                        }

                        Assert.Equal(expected, actual);
                        Assert.Equal(Checksum(actual), checksum);
                    }

                    // The whole file sums to the magic number checkSumAdjustment exists for.
                    Assert.Equal(0xB1B0AFBAu, Checksum(standalone));
                }
            }
        }

        [Fact]
        public void Should_Map_A_Collection_Face_As_The_First_Of_Its_File()
        {
            // The second face has a table directory of its own, told apart by the tag of a table.
            var ttc = BuildTtc(ReadInterBytes(), faceCount: 2);
            var directory = (int)BinaryPrimitives.ReadUInt32BigEndian(ttc.AsSpan(12));
            var directorySize = 12 + BinaryPrimitives.ReadUInt16BigEndian(ttc.AsSpan(directory + 4)) * 16;
            var content = new byte[ttc.Length + directorySize];

            ttc.CopyTo(content, 0);
            ttc.AsSpan(directory, directorySize).CopyTo(content.AsSpan(ttc.Length));
            BinaryPrimitives.WriteUInt32BigEndian(content.AsSpan(16), (uint)ttc.Length);
            "TEST"u8.CopyTo(content.AsSpan(ttc.Length + 12));

            var testTag = new OpenTypeTag('T', 'E', 'S', 'T');
            var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".ttc");

            File.WriteAllBytes(path, content);

            try
            {
                Assert.True(SfntFace.TryLoad(path, 0, out var first));
                Assert.True(SfntFace.TryLoad(path, 1, out var second));
                Assert.True(second.TryMapAsFirstFace(out var memory));

                using (first)
                using (memory)
                {
                    // The mapping does not need the face it was made from.
                    second.Dispose();

                    Assert.True(SfntFace.TryLoad(new MemoryStream(memory.Memory.ToArray()), 0, out var mapped));

                    using (mapped)
                    {
                        Assert.True(mapped.TryGetTable(testTag, out _));
                        Assert.False(first.TryGetTable(testTag, out _));
                    }

                    Assert.True(first.TryGetFontFileData(out var data, out _));
                    Assert.True(data.Span.SequenceEqual(content));
                }

                Assert.Equal(content, File.ReadAllBytes(path));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void Should_Not_Map_A_Face_That_Was_Not_Loaded_From_A_File()
        {
            Assert.True(SfntFace.TryLoad(new MemoryStream(BuildTtc(ReadInterBytes(), faceCount: 2)), 1, out var face));

            using (face)
            {
                Assert.False(face.TryMapAsFirstFace(out _));
            }
        }

        private static readonly OpenTypeTag s_headTag = new OpenTypeTag('h', 'e', 'a', 'd');

        /// <summary>The sum of the bytes as big-endian 32-bit words, the last one zero-padded.</summary>
        private static uint Checksum(ReadOnlySpan<byte> data)
        {
            var sum = 0u;

            for (var i = 0; i < data.Length; i += 4)
            {
                var word = 0u;

                for (var k = 0; k < 4; k++)
                {
                    word = (word << 8) | (i + k < data.Length ? data[i + k] : 0u);
                }

                sum += word;
            }

            return sum;
        }

        /// <summary>
        /// Builds a TrueType collection whose face directories all reference one stored copy of
        /// the supplied font.
        /// </summary>
        private static byte[] BuildTtc(byte[] font, int faceCount)
        {
            var header = 12 + 4 * faceCount;
            var result = new byte[header + font.Length];

            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0), 0x74746366); // 'ttcf'
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4), 0x00010000);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8), (uint)faceCount);

            for (var i = 0; i < faceCount; i++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(12 + 4 * i), (uint)header);
            }

            font.CopyTo(result.AsSpan(header));

            // Table record offsets are absolute file offsets - rebase them by the header size.
            var numTables = BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(header + 4));

            for (var i = 0; i < numTables; i++)
            {
                var offsetPosition = header + 12 + i * 16 + 8;
                var offset = BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(offsetPosition));

                BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(offsetPosition), offset + (uint)header);
            }

            return result;
        }
    }

    public class BackendTypefaceFallbackTests
    {
        private const string InterFontUri = "resm:Avalonia.Base.UnitTests.Assets.Inter-Regular.ttf?assembly=Avalonia.Base.UnitTests";

        [Fact]
        public void A_Typeface_The_Backend_Cannot_Load_Gets_A_Managed_Glyph_Run_In_Backend_Mode()
        {
            // A backend that refuses the font data, as Skia on macOS refuses collection faces past
            // the first: the run must still draw, from the managed rasterizer.
            var renderInterface = new Mock<IPlatformRenderInterface>();

            renderInterface.Setup(x => x.CreateTypeface(It.IsAny<GlyphTypeface>()))
                .Throws(new InvalidOperationException("The backend cannot load this face."));
            renderInterface.Setup(x => x.CreateGlyphRun(It.IsAny<GlyphTypeface>(), It.IsAny<double>(),
                    It.IsAny<IReadOnlyList<GlyphInfo>>(), It.IsAny<Point>()))
                .Returns(Mock.Of<IGlyphRunImpl>());

            using (UnitTestApplication.Start(TestServices.MockPlatformRenderInterface.With(
                       renderInterface: renderInterface.Object)))
            {
                AvaloniaLocator.CurrentMutable.Bind<GlyphRasterizationOptions>().ToConstant(
                    new GlyphRasterizationOptions { TextRasterizationMode = TextRasterizationMode.Backend });

                using var stream = SfntFaceTestHelper.OpenAsset(InterFontUri);

                Assert.True(SfntFace.TryLoad(stream, out var face));

                var glyphTypeface = new GlyphTypeface(face);

                using var glyphRun = new GlyphRun(glyphTypeface, 14, "A".AsMemory(),
                    new[] { glyphTypeface.CharacterToGlyphMap['A'] });

                Assert.IsType<ManagedGlyphRunImpl>(glyphRun.PlatformImpl.Item);
                Assert.False(glyphTypeface.TryGetPlatformTypeface(out _));

                // Asking again neither throws nor retries.
                Assert.False(glyphTypeface.TryGetPlatformTypeface(out _));
                renderInterface.Verify(x => x.CreateTypeface(glyphTypeface), Times.Once);

                glyphTypeface.Dispose();
            }
        }
    }

    internal static class SfntFaceTestHelper
    {
        public static Stream OpenAsset(string uri)
        {
            var assetLoader = new StandardAssetLoader();

            return assetLoader.Open(new Uri(uri));
        }
    }
}
