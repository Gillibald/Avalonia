using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Media.Fonts.Tables.Variation;
using Avalonia.Platform;
using SkiaSharp;

namespace Avalonia.Skia
{
    /// <summary>
    /// Finds system fonts through Skia's font manager.
    /// </summary>
    internal sealed class SkiaFontProvider : ISystemFontProvider
    {
        [ThreadStatic] private static string[]? t_languageTagBuffer;

        private readonly SKFontManager _fontManager = SKFontManager.Default;
        private readonly AppleSystemFontMatcher _matcher = new();

        public bool TryGetDefaultFontFace([NotNullWhen(true)] out SystemFontFace? face)
            => TryMatchFamily(SKTypeface.Default.FamilyName, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal,
                out face);

        public IReadOnlyList<string> GetFontFamilyNames() => _fontManager.GetFontFamilies();

        public bool TryMatchFamily(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
            [NotNullWhen(true)] out SystemFontFace? match)
        {
            using var fontStyle = CreateFontStyle(style, weight, stretch);

            return TryCreateFace(_matcher.MatchFamily(_fontManager, familyName, fontStyle), familyName, out match);
        }

        public bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
            string? familyName, CultureInfo? culture, CharacterPresentation presentation,
            [NotNullWhen(true)] out SystemFontFace? match)
        {
            t_languageTagBuffer ??= new string[1];
            t_languageTagBuffer[0] = (culture ?? CultureInfo.CurrentUICulture).Name;

            using var fontStyle = CreateFontStyle(style, weight, stretch);

            // Skia only searches the fallback families of Android, which come after the default family
            // there. Without this a Latin letter is matched to a font of another script.
            if (OperatingSystem.IsAndroid() &&
                _fontManager.MatchFamily(SKTypeface.Default.FamilyName, fontStyle) is { } defaultTypeface &&
                defaultTypeface.ContainsGlyph(codepoint))
            {
                return TryCreateFace(defaultTypeface, null, out match);
            }

            var typeface = _matcher.MatchCharacter(_fontManager, familyName, fontStyle, t_languageTagBuffer, codepoint);

            // Skia's font manager for the browser does not match characters. It only has the few fonts
            // that are built into Skia, so all of them can be searched.
            if (typeface is null && OperatingSystem.IsBrowser())
            {
                typeface = FindFamilyWithCharacter(_fontManager, codepoint, fontStyle);
            }

            return TryCreateFace(typeface, null, out match);
        }

        /// <summary>
        /// Finds the first installed family whose best face for the style has a glyph for the codepoint.
        /// </summary>
        internal static SKTypeface? FindFamilyWithCharacter(SKFontManager fontManager, int codepoint,
            SKFontStyle fontStyle)
        {
            foreach (var familyName in fontManager.GetFontFamilies())
            {
                // A typeface without the glyph is not disposed, because Skia hands out the same instance
                // to everyone who matches the family.
                if (fontManager.MatchFamily(familyName, fontStyle) is { } typeface && typeface.ContainsGlyph(codepoint))
                {
                    return typeface;
                }
            }

            return null;
        }

        public bool TryGetFamilyFaces(string familyName, [NotNullWhen(true)] out IReadOnlyList<SystemFontFace>? faces)
        {
            faces = null;

            using var styleSet = _fontManager.GetFontStyles(familyName);

            var result = new List<SystemFontFace>(styleSet.Count);

            for (var i = 0; i < styleSet.Count; i++)
            {
                if (TryCreateFace(styleSet.CreateTypeface(i), familyName, out var face) && !IsListed(face))
                {
                    result.Add(face);
                }
            }

            faces = result;

            return result.Count > 0;

            // A simulated variant the platform lists resolves to the face it was made from, which is listed
            // once. Other faces can share all properties, such as Avenir Book and Avenir Roman.
            bool IsListed(SystemFontFace face)
            {
                foreach (var other in result)
                {
                    if (other.Style == face.Style && other.Weight == face.Weight && other.Stretch == face.Stretch &&
                        SkiaSystemFontFace.IsSameFace((SKTypeface)other.Source, (SKTypeface)face.Source))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        public void Dispose()
        {
            // SKFontManager.Default is shared by the process.
        }

        /// <summary>
        /// Gets the family name of a typeface, or an empty name if the family has none.
        /// </summary>
        /// <remarks>
        /// Skia numbers the fallback families of Android, which have no name, as in "1d##fallback". Such a
        /// name cannot be part of a font family URI, so the name in the font file has to be used instead.
        /// </remarks>
        internal static string GetReportedFamilyName(string familyName)
            => familyName.EndsWith("##fallback", StringComparison.Ordinal) ? string.Empty : familyName;

        private static SKFontStyle CreateFontStyle(FontStyle style, FontWeight weight, FontStretch stretch)
            => new((SKFontStyleWeight)weight, (SKFontStyleWidth)stretch, style.ToSkia());

        private bool TryCreateFace(SKTypeface? typeface, string? familyName, [NotNullWhen(true)] out SystemFontFace? face)
        {
            face = null;

            if (typeface is null)
            {
                return false;
            }

            try
            {
                face = CreateFace(typeface, familyName);

                return true;
            }
            catch (Exception ex)
            {
                // The platform matches against every installed font file, which the application does not
                // control, so a file that fails to read is skipped instead of failing the text layout.
                Logger.TryGet(LogEventLevel.Error, LogArea.Fonts)?.Log(this,
                    "Could not describe a face of the font family {FamilyName}: {Exception}", typeface.FamilyName, ex);

                return false;
            }
        }

        /// <summary>
        /// Describes a matched typeface without the simulations the platform applied inside it.
        /// </summary>
        /// <remarks>
        /// The font tables only suggest a simulation: Cooper Black and Lucida Calligraphy are designed
        /// bold and slanted without declaring it. The platform simulated only when it also has the
        /// same face of the same file without the simulation, and that typeface is used instead. A
        /// typeface it has no such counterpart for is described as the platform reports it.
        /// </remarks>
        private SkiaSystemFontFace CreateFace(SKTypeface typeface, string? familyName)
        {
            var simulations = FontManagerImpl.GetPlatformSimulations(typeface);

            if (FontManagerImpl.TryGetDesignedFaceStyle(typeface, simulations, out var designedStyle))
            {
                using (designedStyle)
                {
                    // The optical sizes of a font are families of their own whose typefaces can report
                    // a shared family name, so the requested name comes first.
                    if (TryGetDesignedTypeface(typeface, familyName, designedStyle, out var designed) ||
                        TryGetDesignedTypeface(typeface, typeface.FamilyName, designedStyle, out designed))
                    {
                        typeface = designed;
                    }
                }
            }

            return new SkiaSystemFontFace(typeface);
        }

        private bool TryGetDesignedTypeface(SKTypeface typeface, string? familyName, SKFontStyle designedStyle,
            [NotNullWhen(true)] out SKTypeface? designed)
        {
            designed = string.IsNullOrEmpty(familyName) ? null : _fontManager.MatchFamily(familyName, designedStyle);

            return designed is not null &&
                   FontManagerImpl.GetPlatformSimulations(designed) == FontSimulations.None &&
                   SkiaSystemFontFace.IsSameFace(designed, typeface);
        }

        private sealed class SkiaSystemFontFace : SystemFontFace
        {
            private readonly SKTypeface _typeface;

            public SkiaSystemFontFace(SKTypeface typeface)
                : base(GetReportedFamilyName(typeface.FamilyName), typeface.FontStyle.Slant.ToAvalonia(), (FontWeight)typeface.FontWeight,
                    (FontStretch)typeface.FontWidth)
            {
                _typeface = typeface;
            }

            /// <remarks>
            /// The font file does not identify the face: Skia does not say on every platform which
            /// instance of a variable font it matched, and a typeface can have a simulation of the
            /// platform inside. Skia hands out the same typeface for the same match while one is in use.
            /// </remarks>
            internal override object Source => _typeface;

            internal override bool TryOpenFontMemoryCore([NotNullWhen(true)] out IFontMemory? fontMemory)
            {
                TryOpenFile(out var face);

                fontMemory = new SkiaFontMemory(face, _typeface);

                return true;
            }

            private bool TryOpenFile([NotNullWhen(true)] out SfntFace? face)
            {
                face = null;

                // Skia's CoreText port has no font file to open. It builds one on the heap for every
                // typeface, which costs far more than the tables that are read from the typeface.
                if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst() ||
                    OperatingSystem.IsTvOS())
                {
                    return false;
                }

                var stream = _typeface.OpenStream(out var index);

                try
                {
                    if (stream is null || stream.Length <= 0 || !TryCreateContentKey(stream, out var key))
                    {
                        return false;
                    }

                    // The factory takes over the stream; only losing a race for the same file runs it
                    // again.
                    var pending = stream;

                    var found = FontFileCache.TryGetOrCreate(key,
                        () => CreateFontData(Interlocked.Exchange(ref pending, null) ?? _typeface.OpenStream()),
                        out var data);

                    stream = pending;

                    if (!found)
                    {
                        return false;
                    }

                    if (!SfntFace.TryCreate(data!, GetFaceIndex(index), out face))
                    {
                        data!.Release();

                        return false;
                    }

                    return true;
                }
                finally
                {
                    stream?.Dispose();
                }
            }

            /// <summary>
            /// Gets whether two typefaces are the same face of the same file, at the same instance for
            /// a variable font.
            /// </summary>
            public static bool IsSameFace(SKTypeface first, SKTypeface second)
            {
                if (!TryGetFileFace(first, out var firstFile) || !TryGetFileFace(second, out var secondFile) ||
                    !firstFile.Equals(secondFile))
                {
                    return false;
                }

                return first.GetTableSize(FvarTable.Tag) <= 0 || HaveSameAdvances(first, second);
            }

            private static bool HaveSameAdvances(SKTypeface first, SKTypeface second)
            {
                Span<ushort> glyphs = stackalloc ushort[Math.Clamp(first.GlyphCount - 1, 0, 64)];

                for (var i = 0; i < glyphs.Length; i++)
                {
                    glyphs[i] = (ushort)(i + 1);
                }

                using var firstFont = CreateFont(first);
                using var secondFont = CreateFont(second);

                return firstFont.GetGlyphWidths(glyphs).AsSpan().SequenceEqual(secondFont.GetGlyphWidths(glyphs));

                static SKFont CreateFont(SKTypeface typeface) => new(typeface, typeface.UnitsPerEm)
                {
                    LinearMetrics = true, Subpixel = true, Hinting = SKFontHinting.None
                };
            }

            private static bool TryGetFileFace(SKTypeface typeface, out (FontContentKey, int) fileFace)
            {
                using var stream = typeface.OpenStream(out var index);

                if (stream is null || stream.Length <= 0 || !TryCreateContentKey(stream, out var key))
                {
                    fileFace = default;

                    return false;
                }

                fileFace = (key, GetFaceIndex(index));

                return true;
            }

            // FreeType carries a named instance in the high 16 bits of the index.
            private static int GetFaceIndex(int index) => index & 0xFFFF;

            private static unsafe bool TryCreateContentKey(SKStreamAsset stream, out FontContentKey key)
            {
                var memoryBase = stream.GetMemoryBase();

                if (memoryBase != IntPtr.Zero)
                {
                    return FontContentKey.TryCreate(new ReadOnlySpan<byte>((void*)memoryBase, stream.Length), out key);
                }

                return FontContentKey.TryCreate(stream.Length, (offset, destination) =>
                {
                    if (offset > int.MaxValue || !stream.Seek((int)offset))
                    {
                        return false;
                    }

                    fixed (byte* buffer = destination)
                    {
                        return stream.Read((IntPtr)buffer, destination.Length) == destination.Length;
                    }
                }, out key);
            }

            private static (IDisposable Owner, ReadOnlyMemory<byte> Memory)? CreateFontData(SKStreamAsset? stream)
            {
                if (stream is null)
                {
                    return null;
                }

                if (SkiaStreamMemory.TryCreate(stream, out var streamMemory))
                {
                    return (streamMemory!, streamMemory!.Memory);
                }

                using (stream)
                {
                    if (!stream.Rewind())
                    {
                        return null;
                    }

                    var copy = UnmanagedFontMemory.TryCreate(stream.Length,
                        (buffer, length) => stream.Read(buffer, length) == length);

                    return copy is null ? null : (copy, copy.Memory);
                }
            }
        }
    }
}
