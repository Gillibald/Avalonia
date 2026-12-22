using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Avalonia.Media.Fonts
{
    /// <summary>
    /// Remembers which face a font provider matched for a character, within a fixed number of entries.
    /// </summary>
    /// <remarks>
    /// The entries are kept in two generations. A full current generation becomes the previous one and
    /// replaces the one before it, and an entry found in the previous generation moves back to the
    /// current one, so characters in use stay while a text with many others passes through.
    /// </remarks>
    internal sealed class CharacterMatchCache
    {
        internal const int DefaultCapacity = 4096;

        private readonly int _generationSize;
        private readonly object _lock = new();
        private volatile Generation _current = new();
        private volatile Generation? _previous;

        public CharacterMatchCache(int capacity = DefaultCapacity)
        {
            _generationSize = Math.Max(1, capacity / 2);
        }

        /// <summary>
        /// Gets the number of entries.
        /// </summary>
        public int Count => _current.Entries.Count + (_previous?.Entries.Count ?? 0);

        public bool TryGet(in Key key, out Match match)
        {
            if (_current.Entries.TryGetValue(key, out match))
            {
                return true;
            }

            if (_previous is { } previous && previous.Entries.TryRemove(key, out match))
            {
                Add(key, match);

                return true;
            }

            return false;
        }

        public void Add(in Key key, Match match)
        {
            var current = _current;

            if (!current.Entries.TryAdd(key, match) || Interlocked.Increment(ref current.Count) < _generationSize)
            {
                return;
            }

            lock (_lock)
            {
                if (ReferenceEquals(_current, current))
                {
                    _previous = current;
                    _current = new Generation();
                }
            }
        }

        /// <summary>
        /// What was asked for.
        /// </summary>
        public readonly record struct Key(int Codepoint, FontCollectionKey Properties, string? FamilyName,
            string CultureName, bool EmojiPresentation = false);

        /// <summary>
        /// The answer: the face and the family it is listed under, or neither if no font has the character.
        /// </summary>
        public readonly record struct Match(FontFamily? FontFamily, GlyphTypeface? GlyphTypeface);

        private sealed class Generation
        {
            // ConcurrentDictionary.Count takes every lock of the dictionary, so additions are counted here.
            public int Count;

            public ConcurrentDictionary<Key, Match> Entries { get; } = new();
        }
    }
}
