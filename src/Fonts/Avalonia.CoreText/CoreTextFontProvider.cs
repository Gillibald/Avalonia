using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Avalonia.Media.Fonts.Tables.Hvgl;
using Avalonia.Platform;

namespace Avalonia.Media.Fonts
{
    /// <summary>
    /// System font provider over CoreText, for macOS and Mac Catalyst. Fonts are enumerated and
    /// matched through font descriptors and returned as file-backed descriptors; the font system
    /// loads the files through the managed loader and applies its own simulation policy. Faces
    /// inside TrueType collections resolve their index by PostScript name, because CoreText
    /// identifies faces by name and URL only. Faces the font system cannot draw are never
    /// returned.
    /// </summary>
    public sealed unsafe class CoreTextFontProvider : ISystemFontProvider
    {
        private readonly object _lock = new();
        private bool _initialized;
        private bool _supported;
        private bool _disposed;
        private LangCache? _langCache;

        // False after the first call proves the API is older than macOS 10.15, so the missing
        // entry point does not throw on every match.
        private static bool s_hasCreateForStringWithLanguage = true;

        private const string LastResortPostScriptName = "LastResort";

        private static readonly OpenTypeTag[] s_drawableTables =
        {
            new('g', 'l', 'y', 'f'), new('C', 'F', 'F', ' '), new('C', 'F', 'F', '2'), new('s', 'b', 'i', 'x'),
            new('C', 'B', 'D', 'T'),
        };

        // Facts read from font files, kept per file and face for the provider's lifetime: a file
        // replaced while the application runs is read again by the next provider.
        private readonly ConcurrentDictionary<(string Path, int FaceIndex), bool> _drawable = new();

        private readonly ConcurrentDictionary<(string Path, int FaceIndex),
            (FontWeight Weight, FontStyle Style, FontStretch Stretch)?> _staticFaceProperties = new();

        /// <summary>
        /// Initializes CoreText lazily on first use: constructing (and registering) the provider
        /// does no native work, and a missing framework turns every query into a miss instead of
        /// an error.
        /// </summary>
        private bool IsSupported()
        {
            lock (_lock)
            {
                if (!_initialized)
                {
                    _initialized = true;
                    _supported = CTNative.TryInitialize();
                }

                return !_disposed && _supported;
            }
        }

        public bool TryGetDefaultFontFace([NotNullWhen(true)] out SystemFontFace? face)
        {
            face = null;

            if (!IsSupported())
            {
                return false;
            }

            // The system UI font; its family is a hidden, dot-prefixed one (SF), which the system
            // font collection pins from this descriptor so the private name still resolves.
            var font = CTNative.CTFontCreateUIFontForLanguage(CTNative.FontUIFontSystem, 0, IntPtr.Zero);

            if (font == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                var descriptor = CTNative.CTFontCopyFontDescriptor(font);

                if (descriptor == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    face = CreateFontFace(descriptor);

                    return face != null;
                }
                finally
                {
                    CTNative.CFRelease(descriptor);
                }
            }
            finally
            {
                CTNative.CFRelease(font);
            }
        }

        public IReadOnlyList<string> GetFontFamilyNames()
        {
            if (!IsSupported())
            {
                return Array.Empty<string>();
            }

            var array = CTNative.CTFontManagerCopyAvailableFontFamilyNames();

            if (array == IntPtr.Zero)
            {
                return Array.Empty<string>();
            }

            try
            {
                var count = (int)CTNative.CFArrayGetCount(array);
                var names = new List<string>(count);

                for (var i = 0; i < count; i++)
                {
                    var name = CTNative.GetString(CTNative.CFArrayGetValueAtIndex(array, i));

                    // Dot-prefixed families are hidden system fonts.
                    if (!string.IsNullOrEmpty(name) && name[0] != '.')
                    {
                        names.Add(name);
                    }
                }

                return names;
            }
            finally
            {
                CTNative.CFRelease(array);
            }
        }

        public bool TryMatchFamily(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
            [NotNullWhen(true)] out SystemFontFace? match)
        {
            match = null;

            if (string.IsNullOrEmpty(familyName) || !IsSupported())
            {
                return false;
            }

            var descriptor = CreateFamilyDescriptor(familyName, style, weight, stretch);

            if (descriptor == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                // Matching with the family name mandatory returns null for unknown families
                // instead of falling back to an arbitrary font.
                var matched = CreateMatchingDescriptor(descriptor);

                if (matched == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    match = CreateFontFace(matched);
                }
                finally
                {
                    CTNative.CFRelease(matched);
                }

                // A name users can see may match a hidden family that shares it: CoreText answers
                // the Korean name of Apple SD Gothic Neo with the interface family
                // .Apple SD Gothic NeoI. The family the name gives in the family list is wanted.
                if (match is not null && IsHidden(match.FamilyName) && !IsHidden(familyName) &&
                    FindPublicFamily(descriptor) is { } publicFamily &&
                    TryMatchFamily(publicFamily, style, weight, stretch, out var publicMatch))
                {
                    match = publicMatch;
                }

                // CoreText ranks the weight above the slant and answers a heavy italic with an upright
                // face, even if the family has an italic. A designed italic is better than a slanted
                // upright face.
                if (match is not null && style != FontStyle.Normal && match.Style == FontStyle.Normal &&
                    FindItalic(match.FamilyName, weight, stretch) is { } italic)
                {
                    match = italic;
                }

                if (match is not null && !IsDrawable(match))
                {
                    match = null;
                }

                return match != null;
            }
            finally
            {
                CTNative.CFRelease(descriptor);
            }
        }

        /// <summary>
        /// The family's face closest to the request among those designed as italic or oblique. Faces
        /// that only lean slightly by their slant trait are upright designs and do not count: Marker
        /// Felt has one, and it is not the italic of the other weight.
        /// </summary>
        private SystemFontFace? FindItalic(string familyName, FontWeight weight, FontStretch stretch)
        {
            if (!TryGetFamilyFaces(familyName, out var faces))
            {
                return null;
            }

            var italics = new List<SystemFontFace>();
            var properties = new List<(FontWeight, FontStretch)>();

            foreach (var face in faces)
            {
                if (face.Style == FontStyle.Italic || (face.Style == FontStyle.Oblique &&
                    TryGetStaticFaceProperties(face.FilePath!, face.FaceIndex, out var designed) &&
                    designed.Style != FontStyle.Normal))
                {
                    italics.Add(face);
                    properties.Add((face.Weight, face.Stretch));
                }
            }

            var index = CTMapping.FindClosest(properties, weight, stretch);

            return index < 0 ? null : italics[index];
        }

        public bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
            string? familyName, CultureInfo? culture, CharacterPresentation presentation,
            [NotNullWhen(true)] out SystemFontFace? match)
        {
            match = null;

            if (codepoint <= 0 || codepoint > 0x10FFFF || !IsSupported())
            {
                return false;
            }

            var localeName = culture?.Name;

            if (string.IsNullOrEmpty(localeName))
            {
                localeName = CultureInfo.CurrentUICulture.Name;
            }

            IntPtr matchedDescriptor;

            // The language CFString is cached per culture; serializing the native section keeps
            // the cache swap and disposal safe without reference counting gymnastics.
            lock (_lock)
            {
                if (_disposed)
                {
                    return false;
                }

                matchedDescriptor = MatchCharacterCore(codepoint, style, weight, stretch, familyName, localeName,
                    presentation);
            }

            if (matchedDescriptor == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                match = CreateFontFace(matchedDescriptor);
            }
            finally
            {
                CTNative.CFRelease(matchedDescriptor);
            }

            if (match is not null && !IsDrawable(match))
            {
                match = FindDrawableSibling(match, codepoint, style, weight, stretch);
            }

            return match != null;
        }

        /// <summary>
        /// The public family behind a hidden system family whose faces the font system cannot
        /// draw, when one covers <paramref name="codepoint"/>. macOS 26 answers Chinese text with
        /// .PingFang UI faces, whose glyphs exist only in Apple's hvgl table; the PingFang family
        /// of the same script carries CFF outlines.
        /// </summary>
        private SystemFontFace? FindDrawableSibling(SystemFontFace face, int codepoint, FontStyle style,
            FontWeight weight, FontStretch stretch)
        {
            var familyName = face.FamilyName;

            if (familyName.Length < 2 || familyName[0] != '.')
            {
                return null;
            }

            var publicName = familyName.Substring(1).Replace(" UI ", " ");

            if (!TryMatchFamily(publicName, style, weight, stretch, out var sibling) || !Covers(sibling, codepoint))
            {
                return null;
            }

            return sibling;
        }

        private static bool Covers(SystemFontFace face, int codepoint)
        {
            if (!face.TryOpenFontMemory(out var fontMemory))
            {
                return false;
            }

            var glyphTypeface = new GlyphTypeface(fontMemory);

            try
            {
                return glyphTypeface.CharacterToGlyphMap[codepoint] != 0;
            }
            finally
            {
                glyphTypeface.Dispose();
            }
        }

        /// <summary>
        /// Whether the font system can draw the face: it carries TrueType, CFF or CFF2 outlines,
        /// sbix or CBDT bitmaps, or hvgl outlines where the system has the renderer for them.
        /// Answers are kept per file and face for the provider's lifetime.
        /// </summary>
        internal bool IsDrawable(SystemFontFace face)
        {
            var key = (face.FilePath ?? string.Empty, face.FaceIndex);

            if (_drawable.TryGetValue(key, out var drawable))
            {
                return drawable;
            }

            drawable = false;

            if (face.TryOpenFontMemory(out var fontMemory))
            {
                using (fontMemory)
                {
                    foreach (var tag in s_drawableTables)
                    {
                        if (fontMemory.TryGetTable(tag, out _))
                        {
                            drawable = true;
                            break;
                        }
                    }

                    drawable |= HvglTable.IsSupported && fontMemory.TryGetTable(HvglTable.Tag, out _);
                }
            }

            return _drawable.GetOrAdd(key, drawable);
        }

        public bool TryGetFamilyFaces(string familyName, [NotNullWhen(true)] out IReadOnlyList<SystemFontFace>? faces)
        {
            faces = null;

            if (string.IsNullOrEmpty(familyName) || !IsSupported())
            {
                return false;
            }

            var attributes = CTNative.CFDictionaryCreateMutable(IntPtr.Zero, 1,
                CTNative.TypeDictionaryKeyCallBacks, CTNative.TypeDictionaryValueCallBacks);
            var cfFamilyName = CTNative.CreateString(familyName);

            CTNative.CFDictionarySetValue(attributes, CTNative.FontFamilyNameAttribute, cfFamilyName);

            var descriptor = CTNative.CTFontDescriptorCreateWithAttributes(attributes);

            CTNative.CFRelease(cfFamilyName);
            CTNative.CFRelease(attributes);

            if (descriptor == IntPtr.Zero)
            {
                return false;
            }

            IntPtr array;

            try
            {
                var mandatory = CreateFamilyMandatorySet();

                array = CTNative.CTFontDescriptorCreateMatchingFontDescriptors(descriptor, mandatory);

                CTNative.CFRelease(mandatory);
            }
            finally
            {
                CTNative.CFRelease(descriptor);
            }

            if (array == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                var count = (int)CTNative.CFArrayGetCount(array);
                List<SystemFontFace>? result = null;

                for (var i = 0; i < count; i++)
                {
                    if (CreateFontFace(CTNative.CFArrayGetValueAtIndex(array, i)) is { } face && IsDrawable(face))
                    {
                        (result ??= new List<SystemFontFace>(count)).Add(face);
                    }
                }

                if (result is null)
                {
                    return false;
                }

                // A visible name that also matches a hidden family lists the visible family's faces.
                if (!IsHidden(familyName) && result.Exists(face => !IsHidden(face.FamilyName)))
                {
                    result.RemoveAll(face => IsHidden(face.FamilyName));
                }

                faces = result;

                return true;
            }
            finally
            {
                CTNative.CFRelease(array);
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;

                if (_langCache is { } cache)
                {
                    _langCache = null;

                    CTNative.CFRelease(cache.Language);
                }
            }
        }

        /// <summary>
        /// Matches the codepoint through the system cascade and returns the matched font's
        /// descriptor, or zero when nothing real covers it. Runs under the provider lock.
        /// </summary>
        private IntPtr MatchCharacterCore(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
            string? familyName, string localeName, CharacterPresentation presentation)
        {
            var baseFont = CreateBaseFont(familyName, style, weight, stretch);

            if (baseFont == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            try
            {
                // The codepoint's UTF-16 form, at most one surrogate pair, and the variation selector.
                var characters = stackalloc char[3];
                nint length;

                if (codepoint <= char.MaxValue)
                {
                    characters[0] = (char)codepoint;
                    length = 1;
                }
                else
                {
                    var value = codepoint - 0x10000;
                    characters[0] = (char)(0xD800 + (value >> 10));
                    characters[1] = (char)(0xDC00 + (value & 0x3FF));
                    length = 2;
                }

                var font = CreateFontForCharacter(baseFont, characters, length, length, localeName);

                // The selector changes the answer for some characters without another form too: with
                // Helvetica as the base font, a digit followed by U+FE0E gets Lucida Grande. It is only
                // added when the font picked without it has the wrong kind of glyphs.
                if (presentation != CharacterPresentation.Default &&
                    (font == IntPtr.Zero || HasColorGlyphs(font) != (presentation == CharacterPresentation.Emoji)))
                {
                    characters[length] = presentation == CharacterPresentation.Emoji ? '\uFE0F' : '\uFE0E';

                    var preferred = CreateFontForCharacter(baseFont, characters, length, length + 1, localeName);

                    // A character without the requested form keeps the first answer.
                    if (font == IntPtr.Zero || (preferred != IntPtr.Zero &&
                        HasColorGlyphs(preferred) == (presentation == CharacterPresentation.Emoji)))
                    {
                        (font, preferred) = (preferred, font);
                    }

                    if (preferred != IntPtr.Zero)
                    {
                        CTNative.CFRelease(preferred);
                    }
                }

                if (font == IntPtr.Zero)
                {
                    return IntPtr.Zero;
                }

                try
                {
                    return CTNative.CTFontCopyFontDescriptor(font);
                }
                finally
                {
                    CTNative.CFRelease(font);
                }
            }
            finally
            {
                CTNative.CFRelease(baseFont);
            }
        }

        private static bool HasColorGlyphs(IntPtr font)
            => (CTNative.CTFontGetSymbolicTraits(font) & CTNative.TraitColorGlyphs) != 0;

        /// <summary>
        /// Creates the font the system cascade picks for the text, or zero when it does not have the
        /// character in the first <paramref name="length"/> code units.
        /// </summary>
        private IntPtr CreateFontForCharacter(IntPtr baseFont, char* characters, nint length, nint textLength,
            string localeName)
        {
            var cfText = CTNative.CFStringCreateWithCharacters(IntPtr.Zero, characters, textLength);

            if (cfText == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            try
            {
                var font = CreateFontForString(baseFont, cfText, textLength, localeName);

                if (font == IntPtr.Zero)
                {
                    return IntPtr.Zero;
                }

                // CTFontCreateForString answers with the base font when nothing covers the
                // codepoint, or with the system's last-resort font, which maps every
                // codepoint to a placeholder glyph naming its block; only a font with real
                // coverage counts as a match.
                var glyphs = stackalloc ushort[2];

                if (!CTNative.CTFontGetGlyphsForCharacters(font, characters, glyphs, length) ||
                    glyphs[0] == 0 || IsLastResort(font))
                {
                    CTNative.CFRelease(font);

                    return IntPtr.Zero;
                }

                return font;
            }
            finally
            {
                CTNative.CFRelease(cfText);
            }
        }

        private static bool IsLastResort(IntPtr font)
        {
            var cfName = CTNative.CTFontCopyPostScriptName(font);

            if (cfName == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return string.Equals(CTNative.GetString(cfName), LastResortPostScriptName, StringComparison.Ordinal);
            }
            finally
            {
                CTNative.CFRelease(cfName);
            }
        }

        private IntPtr CreateFontForString(IntPtr baseFont, IntPtr cfText, nint length, string localeName)
        {
            var range = new CTNative.CFRange(0, length);

            if (s_hasCreateForStringWithLanguage)
            {
                try
                {
                    return CTNative.CTFontCreateForStringWithLanguage(baseFont, cfText, range, GetLanguage(localeName));
                }
                catch (EntryPointNotFoundException)
                {
                    s_hasCreateForStringWithLanguage = false;
                }
            }

            return CTNative.CTFontCreateForString(baseFont, cfText, range);
        }

        /// <summary>
        /// The cascade's starting font: the requested family when it resolves, the system UI font
        /// otherwise.
        /// </summary>
        private IntPtr CreateBaseFont(string? familyName, FontStyle style, FontWeight weight, FontStretch stretch)
        {
            if (!string.IsNullOrEmpty(familyName))
            {
                var descriptor = CreateFamilyDescriptor(familyName!, style, weight, stretch);

                if (descriptor != IntPtr.Zero)
                {
                    try
                    {
                        var matched = CreateMatchingDescriptor(descriptor);

                        if (matched != IntPtr.Zero)
                        {
                            try
                            {
                                var font = CTNative.CTFontCreateWithFontDescriptor(matched, 0, IntPtr.Zero);

                                if (font != IntPtr.Zero)
                                {
                                    return font;
                                }
                            }
                            finally
                            {
                                CTNative.CFRelease(matched);
                            }
                        }
                    }
                    finally
                    {
                        CTNative.CFRelease(descriptor);
                    }
                }
            }

            return CTNative.CTFontCreateUIFontForLanguage(CTNative.FontUIFontSystem, 0, IntPtr.Zero);
        }

        /// <summary>
        /// A descriptor over the family name plus the requested traits.
        /// </summary>
        private static IntPtr CreateFamilyDescriptor(string familyName, FontStyle style, FontWeight weight, FontStretch stretch)
        {
            var attributes = CTNative.CFDictionaryCreateMutable(IntPtr.Zero, 2,
                CTNative.TypeDictionaryKeyCallBacks, CTNative.TypeDictionaryValueCallBacks);

            if (attributes == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var cfFamilyName = CTNative.CreateString(familyName);

            CTNative.CFDictionarySetValue(attributes, CTNative.FontFamilyNameAttribute, cfFamilyName);

            var traits = CTNative.CFDictionaryCreateMutable(IntPtr.Zero, 3,
                CTNative.TypeDictionaryKeyCallBacks, CTNative.TypeDictionaryValueCallBacks);

            var cfWeight = CTNative.CreateNumber(CTMapping.WeightFromOpenType((int)weight));
            var cfWidth = CTNative.CreateNumber(CTMapping.WidthFromFontStretch(stretch));
            var cfSymbolic = CTNative.CreateNumber(style != FontStyle.Normal ? CTNative.TraitItalic : 0);

            CTNative.CFDictionarySetValue(traits, CTNative.FontWeightTrait, cfWeight);
            CTNative.CFDictionarySetValue(traits, CTNative.FontWidthTrait, cfWidth);
            CTNative.CFDictionarySetValue(traits, CTNative.FontSymbolicTrait, cfSymbolic);
            CTNative.CFDictionarySetValue(attributes, CTNative.FontTraitsAttribute, traits);

            var descriptor = CTNative.CTFontDescriptorCreateWithAttributes(attributes);

            CTNative.CFRelease(cfWeight);
            CTNative.CFRelease(cfWidth);
            CTNative.CFRelease(cfSymbolic);
            CTNative.CFRelease(traits);
            CTNative.CFRelease(cfFamilyName);
            CTNative.CFRelease(attributes);

            return descriptor;
        }

        private static bool IsHidden(string familyName) => familyName.Length > 0 && familyName[0] == '.';

        /// <summary>
        /// The first family not hidden among every face <paramref name="descriptor"/>'s family name
        /// matches, or <see langword="null"/> when it matches hidden families only.
        /// </summary>
        private static string? FindPublicFamily(IntPtr descriptor)
        {
            var mandatory = CreateFamilyMandatorySet();
            var array = CTNative.CTFontDescriptorCreateMatchingFontDescriptors(descriptor, mandatory);

            CTNative.CFRelease(mandatory);

            if (array == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var count = (int)CTNative.CFArrayGetCount(array);

                for (var i = 0; i < count; i++)
                {
                    var cfFamilyName = CTNative.CTFontDescriptorCopyAttribute(CTNative.CFArrayGetValueAtIndex(array, i),
                        CTNative.FontFamilyNameAttribute);

                    if (cfFamilyName == IntPtr.Zero)
                    {
                        continue;
                    }

                    var name = CTNative.GetString(cfFamilyName);

                    CTNative.CFRelease(cfFamilyName);

                    if (!string.IsNullOrEmpty(name) && !IsHidden(name))
                    {
                        return name;
                    }
                }

                return null;
            }
            finally
            {
                CTNative.CFRelease(array);
            }
        }

        private static IntPtr CreateMatchingDescriptor(IntPtr descriptor)
        {
            var mandatory = CreateFamilyMandatorySet();

            try
            {
                return CTNative.CTFontDescriptorCreateMatchingFontDescriptor(descriptor, mandatory);
            }
            finally
            {
                CTNative.CFRelease(mandatory);
            }
        }

        private static IntPtr CreateFamilyMandatorySet()
        {
            var value = (void*)CTNative.FontFamilyNameAttribute;

            return CTNative.CFSetCreate(IntPtr.Zero, &value, 1, CTNative.TypeSetCallBacks);
        }

        /// <summary>
        /// Returns the cached CFString for a locale name, replacing the cache when the culture
        /// changes. Runs under the provider lock.
        /// </summary>
        private IntPtr GetLanguage(string localeName)
        {
            var cache = _langCache;

            if (cache is null || !string.Equals(cache.Name, localeName, StringComparison.Ordinal))
            {
                if (cache is not null)
                {
                    CTNative.CFRelease(cache.Language);
                }

                _langCache = cache = new LangCache(localeName, CTNative.CreateString(localeName));
            }

            return cache.Language;
        }

        /// <summary>
        /// Builds a descriptor from a matched font descriptor: designed properties from the traits
        /// dictionary, the file path from the URL attribute, and for TrueType collections the face
        /// index resolved by PostScript name through the managed loader.
        /// </summary>
        private SystemFontFace? CreateFontFace(IntPtr descriptor)
        {
            if (descriptor == IntPtr.Zero)
            {
                return null;
            }

            var filePath = GetFilePath(descriptor);

            if (!string.IsNullOrEmpty(filePath))
            {
                return CreateFontFace(descriptor, filePath!);
            }

            // The descriptors of the system UI font name no file. The one of a font created from them does.
            var font = CTNative.CTFontCreateWithFontDescriptor(descriptor, 0, IntPtr.Zero);

            if (font == IntPtr.Zero)
            {
                return null;
            }

            var resolved = CTNative.CTFontCopyFontDescriptor(font);

            CTNative.CFRelease(font);

            if (resolved == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                filePath = GetFilePath(resolved);

                return string.IsNullOrEmpty(filePath) ? null : CreateFontFace(resolved, filePath!);
            }
            finally
            {
                CTNative.CFRelease(resolved);
            }
        }

        private static string? GetFilePath(IntPtr descriptor)
        {
            var cfUrl = CTNative.CTFontDescriptorCopyAttribute(descriptor, CTNative.FontURLAttribute);

            if (cfUrl == IntPtr.Zero)
            {
                return null;
            }

            string? filePath = null;
            var buffer = stackalloc byte[1024];

            if (CTNative.CFURLGetFileSystemRepresentation(cfUrl, true, buffer, 1024))
            {
                var length = 0;

                while (length < 1024 && buffer[length] != 0)
                {
                    length++;
                }

                filePath = System.Text.Encoding.UTF8.GetString(buffer, length);
            }

            CTNative.CFRelease(cfUrl);

            return filePath;
        }

        private SystemFontFace? CreateFontFace(IntPtr descriptor, string filePath)
        {
            string? familyName = null;
            string? postScriptName = null;
            var weight = FontWeight.Normal;
            var stretch = FontStretch.Normal;
            var style = FontStyle.Normal;

            var cfFamilyName = CTNative.CTFontDescriptorCopyAttribute(descriptor, CTNative.FontFamilyNameAttribute);

            if (cfFamilyName != IntPtr.Zero)
            {
                familyName = CTNative.GetString(cfFamilyName);

                CTNative.CFRelease(cfFamilyName);
            }

            var cfPostScriptName = CTNative.CTFontDescriptorCopyAttribute(descriptor, CTNative.FontNameAttribute);

            if (cfPostScriptName != IntPtr.Zero)
            {
                postScriptName = CTNative.GetString(cfPostScriptName);

                CTNative.CFRelease(cfPostScriptName);
            }

            if (string.IsNullOrEmpty(familyName))
            {
                return null;
            }

            var cfTraits = CTNative.CTFontDescriptorCopyAttribute(descriptor, CTNative.FontTraitsAttribute);

            if (cfTraits != IntPtr.Zero)
            {
                weight = (FontWeight)CTMapping.WeightToOpenType(
                    CTNative.GetNumber(cfTraits, CTNative.FontWeightTrait, 0.0));
                stretch = CTMapping.WidthToFontStretch(
                    CTNative.GetNumber(cfTraits, CTNative.FontWidthTrait, 0.0));

                style = CTMapping.ToFontStyle(
                    (CTNative.GetNumber(cfTraits, CTNative.FontSymbolicTrait, 0) & CTNative.TraitItalic) != 0,
                    CTNative.GetNumber(cfTraits, CTNative.FontSlantTrait, 0.0));

                CTNative.CFRelease(cfTraits);
            }

            var faceIndex = 0;

            if (postScriptName != null && IsFontCollection(filePath))
            {
                // Unresolvable names fall back to face zero rather than failing the descriptor.
                SfntNameReader.TryResolveFaceIndex(filePath, postScriptName, out faceIndex);
            }

            // The weight is always CoreText's. Both faces of Bangla MN declare 400 in their files, so by
            // the file's weight the font system could not tell them apart and would embolden the bold
            // one. The width and the kind of slant come from the file of a static face, unless only
            // CoreText knows the face is slanted.
            if (TryGetStaticFaceProperties(filePath, faceIndex, out var designed))
            {
                stretch = designed.Stretch;

                if (designed.Style != FontStyle.Normal)
                {
                    style = designed.Style;
                }
            }

            var axisValues = GetAxisValues(descriptor);

            return new SystemFontFace(familyName!, style, weight, stretch, filePath, faceIndex, postScriptName,
                axisValues is null ? null :
                    new FontVariationSettings(System.Linq.Enumerable.Select(axisValues, x => new FontVariation(x.Key, x.Value))));
        }

        /// <summary>
        /// The weight, style and stretch the font system reads from a static face's file, as its
        /// glyph typeface reports them. Kept per file and face for the provider's lifetime;
        /// <see langword="false"/> for faces of variable fonts and unreadable files.
        /// </summary>
        internal bool TryGetStaticFaceProperties(string filePath, int faceIndex,
            out (FontWeight Weight, FontStyle Style, FontStretch Stretch) properties)
        {
            var key = (filePath, faceIndex);

            if (!_staticFaceProperties.TryGetValue(key, out var cached))
            {
                cached = null;

                if (SfntFace.TryLoad(filePath, faceIndex, out var face))
                {
                    var glyphTypeface = new GlyphTypeface(face);

                    if (glyphTypeface.VariationAxes.Count == 0)
                    {
                        cached = (glyphTypeface.Weight, glyphTypeface.Style, glyphTypeface.Stretch);
                    }

                    glyphTypeface.Dispose();
                }

                cached = _staticFaceProperties.GetOrAdd(key, cached);
            }

            properties = cached.GetValueOrDefault();

            return cached.HasValue;
        }

        /// <summary>
        /// Reads the position of the named instance a descriptor describes from its variation
        /// attribute; <see langword="null"/> for a face that is not an instance of a variable
        /// font, or when CoreText lacks the attribute.
        /// </summary>
        private static IReadOnlyDictionary<OpenTypeTag, float>? GetAxisValues(IntPtr descriptor)
        {
            if (CTNative.FontVariationAttribute == IntPtr.Zero)
            {
                return null;
            }

            var variation = CTNative.CTFontDescriptorCopyAttribute(descriptor, CTNative.FontVariationAttribute);

            if (variation == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var count = (int)CTNative.CFDictionaryGetCount(variation);

                if (count <= 0)
                {
                    return null;
                }

                const int stackLimit = 16;

                Span<IntPtr> keys = count <= stackLimit ? stackalloc IntPtr[count] : new IntPtr[count];
                Span<IntPtr> values = count <= stackLimit ? stackalloc IntPtr[count] : new IntPtr[count];
                var entries = new (int Axis, double Value)[count];
                var entryCount = 0;

                fixed (IntPtr* keysPtr = keys)
                fixed (IntPtr* valuesPtr = values)
                {
                    CTNative.CFDictionaryGetKeysAndValues(variation, keysPtr, valuesPtr);
                }

                for (var i = 0; i < count; i++)
                {
                    if (CTNative.TryGetNumber(keys[i], out int axis) && CTNative.TryGetNumber(values[i], out double value))
                    {
                        entries[entryCount++] = (axis, value);
                    }
                }

                return CTMapping.ToAxisValues(entries.AsSpan(0, entryCount));
            }
            finally
            {
                CTNative.CFRelease(variation);
            }
        }

        private static bool IsFontCollection(string filePath)
        {
            return filePath.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase) ||
                   filePath.EndsWith(".otc", StringComparison.OrdinalIgnoreCase);
        }

        private sealed class LangCache
        {
            public LangCache(string name, IntPtr language)
            {
                Name = name;
                Language = language;
            }

            public string Name { get; }

            public IntPtr Language { get; }
        }
    }
}
