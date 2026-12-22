using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;

namespace Avalonia.Media.Fonts
{
    /// <summary>
    /// The registry of one application's font file data, owned by its <see cref="FontManager"/>:
    /// one <see cref="SharedFontData"/> per font file while any face over it lives, so all faces
    /// of a collection file, repeated loads of one face, and several collections over the same
    /// files share one mapping (or one copy).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The cache holds no reference of its own. An entry leaves the cache when the last face over
    /// it releases its reference, which disposes the data; a later request maps or reads the file
    /// again. Native font data is therefore bounded by the distinct files in use, without
    /// eviction policy.
    /// </para>
    /// <para>
    /// The static members serve the current application's cache. Without a font manager, as in
    /// tools that load a font file on their own, every load maps or reads its file privately.
    /// </para>
    /// </remarks>
    internal sealed class FontFileCache
    {
        // Lets a font load while another program has it open for writing.
        internal const FileShare FileShareMode = FileShare.ReadWrite | FileShare.Delete;

        private const int MaxLinkCount = 40;

        // Case-sensitive volumes and directories exist on every platform, so paths that differ in case
        // may name different fonts. If they name the same one, it is only loaded twice.
        private readonly ConcurrentDictionary<string, SharedFontData> _pathEntries = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<FontContentKey, SharedFontData> _contentEntries = new();

        private static FontFileCache? Current => AvaloniaLocator.Current.GetService<FontManager>()?.FileCache;

        /// <summary>
        /// Opens the data of the font file at the specified path, memory-mapped where the platform
        /// supports it and read into native memory otherwise.
        /// </summary>
        /// <param name="path">The path of the font file.</param>
        /// <param name="data">The shared file data, if the operation succeeds. The caller owns one
        /// reference and releases it through <see cref="SharedFontData.Release"/>.</param>
        /// <returns><see langword="true"/> if the file could be opened; otherwise, <see langword="false"/>.</returns>
        public static bool TryOpen(string path, [NotNullWhen(true)] out SharedFontData? data)
        {
            if (string.IsNullOrEmpty(path))
            {
                data = null;

                return false;
            }

            return Current is { } cache
                ? TryGetOrCreate(cache._pathEntries, GetCanonicalPath(path), static path => OpenFile(path), out data)
                : TryCreatePrivate(OpenFile(path), out data);
        }

        /// <summary>
        /// Gets the data of the font file with the specified content, creating it through the
        /// factory when no live data has the key.
        /// </summary>
        /// <param name="key">The identity of the font file.</param>
        /// <param name="factory">Creates the owner and memory of the file's bytes, or returns
        /// <see langword="null"/> if they cannot be produced. It runs only on a miss, and more than
        /// once only when concurrent requests for the same file race.</param>
        /// <param name="data">The shared file data, if the operation succeeds. The caller owns one
        /// reference and releases it through <see cref="SharedFontData.Release"/>.</param>
        /// <returns><see langword="true"/> if live data was found or created; otherwise, <see langword="false"/>.</returns>
        public static bool TryGetOrCreate(in FontContentKey key,
            Func<(IDisposable Owner, ReadOnlyMemory<byte> Memory)?> factory,
            [NotNullWhen(true)] out SharedFontData? data)
        {
            return Current is { } cache
                ? TryGetOrCreate(cache._contentEntries, key, _ => factory(), out data)
                : TryCreatePrivate(factory(), out data);
        }

        private static bool TryCreatePrivate((IDisposable Owner, ReadOnlyMemory<byte> Memory)? created,
            [NotNullWhen(true)] out SharedFontData? data)
        {
            data = created is { } value ? new SharedFontData(value.Owner, value.Memory) : null;

            return data is not null;
        }

        /// <summary>
        /// Gets the live entries of the current application: the key (canonical path or
        /// <see cref="FontContentKey"/>), the owner type and the data length.
        /// </summary>
        internal static IReadOnlyList<FontFileCacheEntry> GetSnapshot()
        {
            var entries = new List<FontFileCacheEntry>();

            if (Current is not { } cache)
            {
                return entries;
            }

            foreach (var entry in cache._pathEntries)
            {
                entries.Add(new FontFileCacheEntry(entry.Key, entry.Value.Owner.GetType(), entry.Value.Memory.Length));
            }

            foreach (var entry in cache._contentEntries)
            {
                entries.Add(new FontFileCacheEntry(entry.Key, entry.Value.Owner.GetType(), entry.Value.Memory.Length));
            }

            return entries;
        }

        private static bool TryGetOrCreate<TKey>(ConcurrentDictionary<TKey, SharedFontData> entries, TKey key,
            Func<TKey, (IDisposable Owner, ReadOnlyMemory<byte> Memory)?> factory,
            [NotNullWhen(true)] out SharedFontData? data) where TKey : notnull
        {
            while (true)
            {
                if (entries.TryGetValue(key, out var existing))
                {
                    if (existing.TryAddRef())
                    {
                        data = existing;

                        return true;
                    }

                    // The last reference is gone and the entry is on its way out: replace it.
                    if (!TryCreate(entries, key, factory, out var replacement))
                    {
                        data = null;

                        return false;
                    }

                    if (entries.TryUpdate(key, replacement, existing))
                    {
                        data = replacement;

                        return true;
                    }

                    replacement.Release();

                    continue;
                }

                if (!TryCreate(entries, key, factory, out var created))
                {
                    data = null;

                    return false;
                }

                if (entries.TryAdd(key, created))
                {
                    data = created;

                    return true;
                }

                // Another thread published the file first; use its data.
                created.Release();
            }
        }

        private static bool TryCreate<TKey>(ConcurrentDictionary<TKey, SharedFontData> entries, TKey key,
            Func<TKey, (IDisposable Owner, ReadOnlyMemory<byte> Memory)?> factory,
            [NotNullWhen(true)] out SharedFontData? data) where TKey : notnull
        {
            if (factory(key) is not { } created)
            {
                data = null;

                return false;
            }

            // Removal matches the value as well as the key, so a dying entry never removes the
            // live data that replaced it.
            data = new SharedFontData(created.Owner, created.Memory,
                released => entries.TryRemove(new KeyValuePair<TKey, SharedFontData>(key, released)));

            return true;
        }

        private static (IDisposable Owner, ReadOnlyMemory<byte> Memory)? OpenFile(string path)
        {
            if (FontFileMemory.TryOpen(path, out var mapped))
            {
                return (mapped!, mapped!.Memory);
            }

            // No memory-mapped files on this platform (browser): read the file once instead.
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShareMode);

                var memory = UnmanagedFontMemory.LoadFromStream(stream);

                return (memory, memory.Memory);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Resolves the links in every part of the path, so a file reached through a linked directory
        /// has one key (Linux distributions link fontconfig's directories into package locations).
        /// Links can change at any time, so the result is not kept.
        /// </summary>
        private static string GetCanonicalPath(string path)
        {
            try
            {
                path = Path.GetFullPath(path);

                var position = Path.GetPathRoot(path)!.Length;
                var linkCount = 0;

                while (position < path.Length)
                {
                    var end = path.IndexOf(Path.DirectorySeparatorChar, position);

                    if (end < 0)
                    {
                        end = path.Length;
                    }

                    if (GetLinkTarget(path.Substring(0, end), end < path.Length) is not { } target)
                    {
                        position = end + 1;

                        continue;
                    }

                    if (++linkCount > MaxLinkCount)
                    {
                        break;
                    }

                    // The target can lie under further links.
                    path = Path.GetFullPath(target + path.Substring(end));
                    position = Path.GetPathRoot(path)!.Length;
                }
            }
            catch (Exception)
            {
                // The path still names the file; opening it decides whether it can be used.
            }

            return path;
        }

        private static string? GetLinkTarget(string path, bool isDirectory)
        {
            try
            {
                var target = isDirectory
                    ? Directory.ResolveLinkTarget(path, returnFinalTarget: false)
                    : File.ResolveLinkTarget(path, returnFinalTarget: false);

                return target?.FullName;
            }
            catch (Exception)
            {
                // Attributes can be unreadable for a file that itself can be read.
                return null;
            }
        }
    }

    /// <summary>
    /// One live <see cref="FontFileCache"/> entry.
    /// </summary>
    internal readonly record struct FontFileCacheEntry(object Key, Type OwnerType, int Length);
}
