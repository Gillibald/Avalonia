using System;
using System.Buffers.Binary;
using Avalonia.Media.Fonts;
using Xunit;

namespace Avalonia.Base.UnitTests.Media.Fonts
{
    public class FontContentKeyTests
    {
        private const uint HeadTag = 0x68656164;
        private const uint NameTag = 0x6E616D65;
        private const uint GlyfTag = 0x676C7966;

        [Fact]
        public void Equal_Files_Should_Have_Equal_Keys()
        {
            var first = CreateKey(BuildFont(checksum: 1));
            var second = CreateKey(BuildFont(checksum: 1));

            Assert.Equal(first, second);
            Assert.Equal(first.GetHashCode(), second.GetHashCode());
        }

        [Fact]
        public void Tables_Without_A_Checksum_Should_Be_Compared_Completely()
        {
            var font = BuildFont(checksum: 0);
            var other = BuildFont(checksum: 0);

            other[font.Length - 1234] ^= 1;

            Assert.NotEqual(CreateKey(font), CreateKey(other));
        }

        [Fact]
        public void Tables_With_A_Stale_Checksum_Should_Be_Told_Apart_By_Their_Content()
        {
            var font = BuildFont(checksum: 1);
            var other = BuildFont(checksum: 1);

            other.AsSpan(other.Length - 5000).Fill(1);

            Assert.NotEqual(CreateKey(font), CreateKey(other));
        }

        [Fact]
        public void Repeated_Table_Records_Should_Be_Read_Once()
        {
            const int recordCount = 1000;
            const int length = 1 << 20;

            var font = new byte[length];

            BinaryPrimitives.WriteUInt32BigEndian(font, 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4), recordCount);

            for (var i = 0; i < recordCount; i++)
            {
                WriteRecord(font, i, NameTag, 0, 0, length);
            }

            Assert.InRange(CountBytesRead(font, out var created), 0, 4 * length);
            Assert.True(created);
        }

        [Fact]
        public void Overlapping_Tables_Should_Not_Be_Read_Without_Limit()
        {
            const int recordCount = 1000;
            const int length = 1 << 20;

            var font = new byte[length];

            BinaryPrimitives.WriteUInt32BigEndian(font, 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4), recordCount);

            for (var i = 0; i < recordCount; i++)
            {
                WriteRecord(font, i, NameTag, 0, (uint)i, (uint)(length - i));
            }

            Assert.InRange(CountBytesRead(font, out var created), 0, 64 * length);
            Assert.False(created);
        }

        [Fact]
        public void Overlapping_Table_Directories_Should_Be_Rejected()
        {
            const int faceCount = 100;

            // Every directory reads as 65535 records.
            var font = new byte[2 << 20];

            font.AsSpan(12 + 4 * faceCount).Fill(0xFF);

            BinaryPrimitives.WriteUInt32BigEndian(font, 0x74746366);
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(8), faceCount);

            for (var i = 0; i < faceCount; i++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(12 + 4 * i), (uint)(12 + 4 * faceCount + 4 * i));
            }

            Assert.InRange(CountBytesRead(font, out var created), 0, font.Length);
            Assert.False(created);
        }

        private static FontContentKey CreateKey(byte[] font)
        {
            Assert.True(FontContentKey.TryCreate(font, out var key));

            return key;
        }

        private static long CountBytesRead(byte[] font, out bool created)
        {
            var count = 0L;

            created = FontContentKey.TryCreate(font.Length, (offset, destination) =>
            {
                count += destination.Length;

                return font.AsSpan((int)offset, destination.Length).TryCopyTo(destination);
            }, out _);

            return count;
        }

        /// <summary>
        /// Builds a font file with the tables head and name, and a glyf table at the end.
        /// </summary>
        private static byte[] BuildFont(uint checksum)
        {
            var font = new byte[12 + 3 * 16 + 100 + 10000];

            BinaryPrimitives.WriteUInt32BigEndian(font, 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4), 3);

            WriteRecord(font, 0, GlyfTag, checksum, 160, 10000);
            WriteRecord(font, 1, HeadTag, checksum, 60, 50);
            WriteRecord(font, 2, NameTag, checksum, 110, 50);

            return font;
        }

        private static void WriteRecord(byte[] font, int index, uint tag, uint checksum, uint offset, uint length)
        {
            var record = font.AsSpan(12 + 16 * index);

            BinaryPrimitives.WriteUInt32BigEndian(record, tag);
            BinaryPrimitives.WriteUInt32BigEndian(record.Slice(4), checksum);
            BinaryPrimitives.WriteUInt32BigEndian(record.Slice(8), offset);
            BinaryPrimitives.WriteUInt32BigEndian(record.Slice(12), length);
        }
    }
}
