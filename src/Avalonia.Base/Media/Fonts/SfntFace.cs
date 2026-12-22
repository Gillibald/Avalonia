using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;

namespace Avalonia.Media.Fonts
{
    /// <summary>
    /// A view over one face of an SFNT font file. Resolves the <c>ttcf</c> header of TrueType
    /// collections and serves table lookups for the selected face; single-face files are face
    /// index zero. Multiple faces (and synthetic clones) share the same underlying file bytes
    /// through a reference-counted <see cref="SharedFontData"/>.
    /// </summary>
    internal sealed class SfntFace : ISharedFontMemory
    {
        private const uint TtcfTag = 0x74746366; // 'ttcf'
        private const uint HeadTag = 0x68656164; // 'head'
        private const int CollectionHeaderSize = 12;
        private const int TableDirectoryHeaderSize = 12;

        /// <summary>
        /// The most faces read from one collection. No real font reaches it; it keeps a damaged header
        /// from creating faces without limit.
        /// </summary>
        internal const int MaxFaceCount = 4096;

        private const int TableRecordSize = 16;

        private readonly SharedFontData _data;
        private readonly int _directoryOffset;
        private readonly ConcurrentDictionary<OpenTypeTag, ReadOnlyMemory<byte>> _tableCache = new();
        private int _disposed;

        private SfntFace(SharedFontData data, int faceIndex, int directoryOffset)
        {
            _data = data;
            FaceIndex = faceIndex;
            _directoryOffset = directoryOffset;
        }

        /// <summary>
        /// Gets the zero-based face index within the font file. Zero for single-face files.
        /// </summary>
        public int FaceIndex { get; }

        /// <summary>
        /// Attempts to load the first face from the specified stream.
        /// </summary>
        /// <param name="stream">A readable stream positioned at the beginning of the font data.</param>
        /// <param name="face">The loaded face, if the operation succeeds.</param>
        /// <returns><see langword="true"/> if the face could be loaded; otherwise, <see langword="false"/>.</returns>
        public static bool TryLoad(Stream stream, [NotNullWhen(true)] out SfntFace? face)
        {
            return TryLoad(stream, 0, out face);
        }

        /// <summary>
        /// Attempts to load the specified face from the specified stream.
        /// </summary>
        /// <param name="stream">A readable stream positioned at the beginning of the font data.</param>
        /// <param name="faceIndex">The zero-based face index; must be zero for single-face files.</param>
        /// <param name="face">The loaded face, if the operation succeeds.</param>
        /// <returns><see langword="true"/> if the face could be loaded; otherwise, <see langword="false"/>.</returns>
        public static bool TryLoad(Stream stream, int faceIndex, [NotNullWhen(true)] out SfntFace? face)
        {
            face = null;

            UnmanagedFontMemory memory;

            try
            {
                memory = UnmanagedFontMemory.LoadFromStream(stream);
            }
            catch (Exception)
            {
                return false;
            }

            return TryCreateOwned(memory, memory.Memory, faceIndex, out face);
        }

        /// <summary>
        /// Attempts to load the specified face from the specified font file, preferring a
        /// memory-mapped view and falling back to reading the file into memory on platforms
        /// without memory-mapped file support. All faces loaded from one file share its data
        /// through <see cref="FontFileCache"/> while any of them lives.
        /// </summary>
        /// <param name="path">The path of the font file.</param>
        /// <param name="faceIndex">The zero-based face index; must be zero for single-face files.</param>
        /// <param name="face">The loaded face, if the operation succeeds.</param>
        /// <returns><see langword="true"/> if the face could be loaded; otherwise, <see langword="false"/>.</returns>
        public static bool TryLoad(string path, int faceIndex, [NotNullWhen(true)] out SfntFace? face)
        {
            face = null;

            if (!FontFileCache.TryOpen(path, out var data))
            {
                return false;
            }

            if (TryCreate(data, faceIndex, out face))
            {
                return true;
            }

            data.Release();

            return false;
        }

        /// <summary>
        /// Loads every face of the font data in the specified stream; a single-face file yields
        /// one face. The faces share one copy of the data.
        /// </summary>
        /// <param name="stream">A readable stream positioned at the beginning of the font data.</param>
        /// <returns>The loaded faces; empty if the data is not a loadable font.</returns>
        public static IReadOnlyList<SfntFace> LoadFaces(Stream stream)
        {
            UnmanagedFontMemory memory;

            try
            {
                memory = UnmanagedFontMemory.LoadFromStream(stream);
            }
            catch (Exception)
            {
                return Array.Empty<SfntFace>();
            }

            return LoadFaces(new SharedFontData(memory, memory.Memory));
        }

        /// <summary>
        /// Loads every face of the specified font file; a single-face file yields one face. The
        /// faces share the file's data through <see cref="FontFileCache"/>.
        /// </summary>
        /// <param name="path">The path of the font file.</param>
        /// <returns>The loaded faces; empty if the file is not a loadable font.</returns>
        public static IReadOnlyList<SfntFace> LoadFaces(string path)
        {
            return FontFileCache.TryOpen(path, out var data) ? LoadFaces(data) : Array.Empty<SfntFace>();
        }

        private static IReadOnlyList<SfntFace> LoadFaces(SharedFontData data)
        {
            var faces = new List<SfntFace>();

            try
            {
                var span = data.Memory.Span;
                // A damaged header cannot claim more faces than it has room for offsets.
                var faceCount = span.Length >= 12 && BinaryPrimitives.ReadUInt32BigEndian(span) == TtcfTag
                    ? Math.Min(BinaryPrimitives.ReadUInt32BigEndian(span.Slice(8, 4)),
                        Math.Min((uint)(span.Length - 12) / 4, MaxFaceCount))
                    : 1;

                for (var i = 0; i < faceCount; i++)
                {
                    // Each face holds its own reference; the caller's is released below.
                    data.AddRef();

                    if (TryCreate(data, i, out var face))
                    {
                        faces.Add(face);
                    }
                    else
                    {
                        data.Release();
                    }
                }
            }
            finally
            {
                data.Release();
            }

            return faces;
        }

        private static bool TryCreateOwned(IDisposable owner, ReadOnlyMemory<byte> memory, int faceIndex,
            [NotNullWhen(true)] out SfntFace? face)
        {
            var data = new SharedFontData(owner, memory);

            if (TryCreate(data, faceIndex, out face))
            {
                return true;
            }

            data.Release();

            return false;
        }

        /// <summary>
        /// Attempts to create a face view over already loaded font data, resolving the
        /// <c>ttcf</c> header when present and validating that the face's table directory
        /// lies within the file.
        /// </summary>
        /// <param name="data">The shared font file data; the face takes over the caller's reference on success.</param>
        /// <param name="faceIndex">The zero-based face index; must be zero for single-face files.</param>
        /// <param name="face">The created face, if the operation succeeds.</param>
        /// <returns><see langword="true"/> if the face could be created; otherwise, <see langword="false"/>.</returns>
        internal static bool TryCreate(SharedFontData data, int faceIndex, [NotNullWhen(true)] out SfntFace? face)
        {
            face = null;

            var span = data.Memory.Span;

            if (faceIndex < 0 || span.Length < TableDirectoryHeaderSize)
            {
                return false;
            }

            int directoryOffset;

            if (BinaryPrimitives.ReadUInt32BigEndian(span) == TtcfTag)
            {
                // ttcf header: tag (4), version (4), numFonts (4), tableDirectoryOffsets (4 each).
                if (span.Length < 12 + 4)
                {
                    return false;
                }

                var faceCount = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(8, 4));

                if ((uint)faceIndex >= faceCount)
                {
                    return false;
                }

                var offsetPosition = 12L + 4L * faceIndex;

                if (offsetPosition + 4 > span.Length)
                {
                    return false;
                }

                var offset = BinaryPrimitives.ReadUInt32BigEndian(span.Slice((int)offsetPosition, 4));

                if (offset > span.Length - TableDirectoryHeaderSize)
                {
                    return false;
                }

                directoryOffset = (int)offset;
            }
            else
            {
                if (faceIndex != 0)
                {
                    return false;
                }

                directoryOffset = 0;
            }

            // Table directory: sfntVersion (4), numTables (2), searchRange/entrySelector/rangeShift (6).
            var numTables = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(directoryOffset + 4, 2));

            if (numTables == 0)
            {
                return false;
            }

            if (directoryOffset + TableDirectoryHeaderSize + numTables * (long)TableRecordSize > span.Length)
            {
                return false;
            }

            face = new SfntFace(data, faceIndex, directoryOffset);

            return true;
        }

        public bool TryGetTable(OpenTypeTag tag, out ReadOnlyMemory<byte> table)
        {
            table = default;

            if (tag == OpenTypeTag.None || Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (_tableCache.TryGetValue(tag, out table))
            {
                return true;
            }

            // Another thread can dispose the last face over the data during the lookup.
            if (!_data.TryAddRef())
            {
                return false;
            }

            try
            {
                return TryFindTable(tag, out table);
            }
            finally
            {
                _data.Release();
            }
        }

        private bool TryFindTable(OpenTypeTag tag, out ReadOnlyMemory<byte> table)
        {
            table = default;

            var memory = _data.Memory;
            var span = memory.Span;
            var numTables = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(_directoryOffset + 4, 2));
            var recordsStart = _directoryOffset + TableDirectoryHeaderSize;

            for (var i = 0; i < numTables; i++)
            {
                var record = span.Slice(recordsStart + i * TableRecordSize, TableRecordSize);
                var entryTag = (OpenTypeTag)BinaryPrimitives.ReadUInt32BigEndian(record.Slice(0, 4));

                if (entryTag != tag)
                {
                    continue;
                }

                // Table offsets are absolute file offsets, in collections as well.
                var offset = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(8, 4));
                var length = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(12, 4));

                if ((ulong)offset + length > (ulong)span.Length)
                {
                    return false;
                }

                table = memory.Slice((int)offset, (int)length);

                _tableCache.TryAdd(tag, table);

                return true;
            }

            return false;
        }

        /// <summary>
        /// Attempts to retrieve the bytes of the whole font file together with this view's face
        /// index, allowing a consumer to materialize a native typeface without a stream copy.
        /// </summary>
        /// <param name="data">The font file bytes, if the operation succeeds.</param>
        /// <param name="faceIndex">The zero-based face index of this view within the file.</param>
        /// <returns><see langword="true"/> if the data could be retrieved; otherwise, <see langword="false"/>.</returns>
        public bool TryGetFontFileData(out ReadOnlyMemory<byte> data, out int faceIndex)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                data = default;
                faceIndex = 0;

                return false;
            }

            data = _data.Memory;
            faceIndex = FaceIndex;

            return true;
        }

        /// <summary>
        /// Maps the font file of this face once more, with this face as the first of its collection, for
        /// consumers that load only the first face. Only the changed page takes memory of its own, and
        /// neither the file nor other views of it change.
        /// </summary>
        /// <param name="memory">The mapped font file, owned by the caller, if the operation succeeds.</param>
        /// <returns><see langword="true"/> if the file could be mapped; <see langword="false"/> if the face
        /// was not loaded from a mapped file or the platform cannot map it this way.</returns>
        internal bool TryMapAsFirstFace([NotNullWhen(true)] out FontFileMemory? memory)
        {
            memory = null;

            // Another thread can dispose the last face over the data while it is mapped.
            if (Volatile.Read(ref _disposed) != 0 || !_data.TryAddRef())
            {
                return false;
            }

            try
            {
                if (_data.Owner is not FontFileMemory file ||
                    BinaryPrimitives.ReadUInt32BigEndian(_data.Memory.Span) != TtcfTag ||
                    !file.TryMapPrivate(out memory))
                {
                    return false;
                }

                // The header of a collection lists the offsets of its faces' table directories.
                BinaryPrimitives.WriteUInt32BigEndian(memory.GetSpan().Slice(CollectionHeaderSize), (uint)_directoryOffset);

                return true;
            }
            finally
            {
                _data.Release();
            }
        }

        /// <summary>
        /// Writes this face as a standalone font file: its own table directory followed by its
        /// tables, for consumers that load only the first face of a collection.
        /// </summary>
        /// <param name="data">The font file bytes, if the operation succeeds.</param>
        /// <returns><see langword="true"/> if the face could be written; otherwise, <see langword="false"/>.</returns>
        internal bool TryCreateStandaloneFontData([NotNullWhen(true)] out byte[]? data)
        {
            data = null;

            // Another thread can dispose the last face over the data while it is copied.
            if (Volatile.Read(ref _disposed) != 0 || !_data.TryAddRef())
            {
                return false;
            }

            try
            {
                return TryWriteStandaloneFontData(out data);
            }
            finally
            {
                _data.Release();
            }
        }

        private bool TryWriteStandaloneFontData([NotNullWhen(true)] out byte[]? data)
        {
            data = null;

            var span = _data.Memory.Span;
            var numTables = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(_directoryOffset + 4, 2));
            var recordsStart = _directoryOffset + TableDirectoryHeaderSize;
            var directorySize = TableDirectoryHeaderSize + numTables * TableRecordSize;
            var size = (long)directorySize;

            for (var i = 0; i < numTables; i++)
            {
                var record = span.Slice(recordsStart + i * TableRecordSize, TableRecordSize);
                var offset = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(8, 4));
                var length = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(12, 4));

                if ((ulong)offset + length > (ulong)span.Length)
                {
                    return false;
                }

                size += (length + 3) & ~3L;
            }

            if (size > int.MaxValue)
            {
                return false;
            }

            var result = new byte[size];

            // The directory header: the face's sfnt version and the binary search fields for its
            // table count.
            var entrySelector = 0;

            while (2 << entrySelector <= numTables)
            {
                entrySelector++;
            }

            var searchRange = (1 << entrySelector) * TableRecordSize;

            BinaryPrimitives.WriteUInt32BigEndian(result,
                BinaryPrimitives.ReadUInt32BigEndian(span.Slice(_directoryOffset, 4)));
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4), numTables);
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(6), (ushort)searchRange);
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(8), (ushort)entrySelector);
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(10), (ushort)(numTables * TableRecordSize - searchRange));

            // The tables in directory order, each at a four-byte boundary and zero-padded, with
            // its checksum; the head table's counts its checkSumAdjustment as zero.
            var position = directorySize;
            var headPosition = -1;

            for (var i = 0; i < numTables; i++)
            {
                var record = span.Slice(recordsStart + i * TableRecordSize, TableRecordSize);
                var tag = BinaryPrimitives.ReadUInt32BigEndian(record.Slice(0, 4));
                var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(record.Slice(8, 4));
                var length = (int)BinaryPrimitives.ReadUInt32BigEndian(record.Slice(12, 4));
                var table = result.AsSpan(position, length);

                span.Slice(offset, length).CopyTo(table);

                if (tag == HeadTag && length >= 12)
                {
                    table.Slice(8, 4).Clear();
                    headPosition = position;
                }

                var target = result.AsSpan(TableDirectoryHeaderSize + i * TableRecordSize, TableRecordSize);

                BinaryPrimitives.WriteUInt32BigEndian(target, tag);
                BinaryPrimitives.WriteUInt32BigEndian(target.Slice(4), Checksum(result.AsSpan(position, (length + 3) & ~3)));
                BinaryPrimitives.WriteUInt32BigEndian(target.Slice(8), (uint)position);
                BinaryPrimitives.WriteUInt32BigEndian(target.Slice(12), (uint)length);

                position += (length + 3) & ~3;
            }

            // checkSumAdjustment makes the whole file sum to 0xB1B0AFBA.
            if (headPosition >= 0)
            {
                BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(headPosition + 8), 0xB1B0AFBA - Checksum(result));
            }

            data = result;

            return true;
        }

        /// <summary>The sum of four-byte aligned data as big-endian 32-bit words.</summary>
        private static uint Checksum(ReadOnlySpan<byte> data)
        {
            var sum = 0u;

            for (var i = 0; i + 4 <= data.Length; i += 4)
            {
                sum += BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4));
            }

            return sum;
        }

        IFontMemory ISharedFontMemory.Share() => Clone();

        /// <summary>
        /// Creates another view of the same face sharing the same underlying file bytes. Used to
        /// give a synthetic glyph typeface its own font memory without copying or re-resolving
        /// the face.
        /// </summary>
        public SfntFace Clone()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(SfntFace));
            }

            _data.AddRef();

            return new SfntFace(_data, FaceIndex, _directoryOffset);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _data.Release();
            }
        }
    }
}
