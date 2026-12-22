using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using Avalonia.Media.TextFormatting.Unicode;
using Avalonia.Platform;

namespace Avalonia.Media.Fonts
{
    internal class SystemFontCollection : FontCollectionBase
    {
        private readonly IFontManagerImpl _platformImpl;
        private readonly ISystemFontProvider? _provider;

        // The family cache of the base holds the answers to requests. This holds the faces the answers
        // come from, each loaded once.
        private readonly ConcurrentDictionary<FontFaceId, GlyphTypeface> _faces = new();

        private readonly CharacterMatchCache _characterMatches = new();

        // One font family for all character matches of a name.
        private readonly ConcurrentDictionary<string, FontFamily> _matchedFamilies = new();

        // Platforms match characters with fonts they do not list as a family. These are found under the
        // name and properties the match was returned with, if the provider does not know the name.
        private readonly ConcurrentDictionary<(string FamilyName, FontCollectionKey Key), GlyphTypeface> _matchedFaces = new();

        // The properties of the face the provider has for a family request, without simulations. Text in a
        // style its fallback font lacks would otherwise ask again for every character.
        private readonly ConcurrentDictionary<(string FamilyName, FontCollectionKey Key), FontCollectionKey?> _familyFaceKeys = new();

        public SystemFontCollection(IFontManagerImpl platformImpl)
        {
            _platformImpl = platformImpl ?? throw new ArgumentNullException(nameof(platformImpl));
            _provider = platformImpl as ISystemFontProvider;

            var familyNames = (_provider?.GetFontFamilyNames() ?? _platformImpl.GetInstalledFontFamilyNames()).Where(x => !string.IsNullOrEmpty(x));

            foreach (var familyName in familyNames)
            {
                AddFontFamily(familyName);
            }
        }

        public override Uri Key => FontManager.SystemFontsKey;

        public override bool TryGetGlyphTypeface(string familyName, FontStyle style, FontWeight weight,
            FontStretch stretch, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
            => TryMatchFamily(familyName, style, weight, stretch, out glyphTypeface) ||
               _matchedFaces.TryGetValue((familyName, new FontCollectionKey(style, weight, stretch)), out glyphTypeface);

        /// <summary>
        /// Gets the glyph typeface of the family with the given name, which can end in style words.
        /// </summary>
        private bool TryMatchFamily(string familyName, FontStyle style, FontWeight weight,
            FontStretch stretch, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            var typeface = new Typeface(familyName, style, weight, stretch).Normalize(out var normalizedFamilyName);

            // Style words can be part of a family's own name: DIN Condensed is not a condensed face of a
            // family DIN. The platform knows its families, so they only select a face when it has no
            // family of the full name.
            if (normalizedFamilyName.Length != familyName.TrimEnd().Length &&
                TryGetFamilyGlyphTypeface(familyName, style, weight, stretch, out glyphTypeface))
            {
                return true;
            }

            return TryGetFamilyGlyphTypeface(normalizedFamilyName, typeface.Style, typeface.Weight, typeface.Stretch,
                out glyphTypeface);
        }

        /// <summary>
        /// Gets the glyph typeface of the family with exactly the given name that matches the request.
        /// </summary>
        private bool TryGetFamilyGlyphTypeface(string familyName, FontStyle style, FontWeight weight,
            FontStretch stretch, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            var key = new FontCollectionKey(style, weight, stretch);

            glyphTypeface = null;

            // Find an exact match first. A provider knows every family, while this also accepts a family
            // whose name only starts with the requested one, if a face of it happens to be loaded.
            if (_provider is null && TryGetGlyphTypeface(familyName, key, allowNearestMatch: false, out glyphTypeface))
            {
                return true;
            }

            //Check cache first to avoid unnecessary calls to the font manager
            if (_glyphTypefaceCache.TryGetValue(familyName, out var glyphTypefaces) && glyphTypefaces.TryGetValue(key, out glyphTypeface))
            {
                return glyphTypeface != null;
            }

            if (_provider is not null)
            {
                if (!_provider.TryMatchFamily(familyName, style, weight, stretch, out var face))
                {
                    TryAddGlyphTypeface(familyName, key, null);

                    return false;
                }

                if (!TryGetOrAddFace(face, key, out glyphTypeface))
                {
                    return false;
                }

                // Only the requested name and properties get the answer. The names inside the font file
                // and the platform's own name for the family are requests the provider can answer with
                // another face.
                AddAnswer(familyName, key, ref glyphTypeface);

                return true;
            }

            if (!_platformImpl.TryCreateGlyphTypeface(familyName, style, weight, stretch, out var platformTypeface))
            {
                TryAddGlyphTypeface(familyName, key, null);

                return false;
            }

            var platformKey = platformTypeface.ToFontCollectionKey();
            var platformFamilyName = platformTypeface.FamilyName;

            if (!TryGetOrAddPlatformGlyphTypeface(platformTypeface, platformFamilyName, platformKey,
                    out var platformGlyphTypeface))
            {
                return false;
            }

            // The platform matched the request against every installed face of the family, while the
            // cache only holds earlier requests, so its answer is the match even when it is not the
            // requested key. A cached nearest match could only pick a face the platform judged worse,
            // such as an upright Medium for a SemiBold Italic request when the family has a Bold.
            glyphTypeface = platformGlyphTypeface;

            if (platformKey != key &&
                TryCreateSyntheticGlyphTypeface(platformGlyphTypeface, style, weight, stretch, out var synthetic))
            {
                glyphTypeface = synthetic;
            }

            AddAnswer(familyName, key, ref glyphTypeface);

            if (!string.Equals(familyName, platformFamilyName, StringComparison.OrdinalIgnoreCase))
            {
                TryAddGlyphTypeface(platformFamilyName, key, glyphTypeface);
            }

            return true;
        }

        /// <summary>
        /// Caches the face that answers a request, or takes the one another thread cached for it first.
        /// </summary>
        private void AddAnswer(string familyName, FontCollectionKey key, ref GlyphTypeface glyphTypeface)
        {
            if (!TryAddGlyphTypeface(familyName, key, glyphTypeface) &&
                TryGetCached(familyName, key, out var existing))
            {
                glyphTypeface = existing;
            }
        }

        /// <summary>
        /// Gets the glyph typeface cached for a platform typeface under the key it reports, or creates
        /// and caches one.
        /// </summary>
        /// <remarks>
        /// The collection owns the platform typeface the font manager returned, so one it does not keep
        /// is disposed, unless it is the very instance the cached glyph typeface holds.
        /// </remarks>
        private bool TryGetOrAddPlatformGlyphTypeface(IPlatformTypeface platformTypeface, string platformFamilyName,
            FontCollectionKey platformKey,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            if (TryGetCached(platformFamilyName, platformKey, out glyphTypeface))
            {
                if (!ReferenceEquals(platformTypeface, glyphTypeface.PlatformTypeface))
                {
                    platformTypeface.Dispose();
                }

                return true;
            }

            glyphTypeface = GlyphTypeface.TryCreate(platformTypeface, platformTypeface.FontSimulations);

            if (glyphTypeface is null)
            {
                return false;
            }

            if (!TryAddGlyphTypeface(platformFamilyName, platformKey, glyphTypeface) &&
                TryGetCached(platformFamilyName, platformKey, out var existing))
            {
                // Another thread cached a face under this key first. The glyph typeface created here
                // owns the platform typeface, so disposing it releases both.
                glyphTypeface.Dispose();

                glyphTypeface = existing;

                return true;
            }

            // The face's own family names, under which a synthetic variant of it is looked up.
            TryAddGlyphTypeface(glyphTypeface, platformKey);

            return true;
        }

        /// <summary>
        /// Gets the glyph typeface of a face a provider matched for the requested key, simulated where the
        /// face lacks a requested style.
        /// </summary>
        private bool TryGetOrAddFace(SystemFontFace face, FontCollectionKey requestedKey,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            if (!TryGetOrAddFace(face, out glyphTypeface))
            {
                return false;
            }

            if (new FontCollectionKey(face.Style, face.Weight, face.Stretch) != requestedKey &&
                TryCreateSyntheticGlyphTypeface(glyphTypeface, requestedKey.Style, requestedKey.Weight,
                    requestedKey.Stretch, out var synthetic))
            {
                glyphTypeface = synthetic;
            }

            return true;
        }

        /// <summary>
        /// Gets the glyph typeface loaded for a face a provider described, or loads it.
        /// </summary>
        private bool TryGetOrAddFace(SystemFontFace face, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            var id = face.Id;

            if (_faces.TryGetValue(id, out glyphTypeface))
            {
                return true;
            }

            if (!face.TryOpenFontMemory(out var fontMemory))
            {
                return false;
            }

            var created = GlyphTypeface.TryCreate(fontMemory, FontSimulations.None, face.FamilyName, face.Style,
                face.Weight, face.VariationSettings, face.Stretch);

            if (created is null)
            {
                return false;
            }

            glyphTypeface = _faces.GetOrAdd(id, created);

            if (!ReferenceEquals(glyphTypeface, created))
            {
                // Another thread loaded the face first.
                created.Dispose();
            }

            return true;
        }

        private protected override void DisposeFaces()
        {
            foreach (var glyphTypeface in _faces.Values)
            {
                glyphTypeface.Dispose();
            }
        }

        private bool TryGetCached(string familyName, FontCollectionKey key,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            glyphTypeface = null;

            return _glyphTypefaceCache.TryGetValue(familyName, out var glyphTypefaces) &&
                   glyphTypefaces.TryGetValue(key, out glyphTypeface) && glyphTypeface is not null;
        }

        public override bool TryGetFamilyTypefaces(string familyName, [NotNullWhen(true)] out IReadOnlyList<Typeface>? familyTypefaces)
        {
            if (_provider is null)
            {
                return _platformImpl.TryGetFamilyTypefaces(familyName, out familyTypefaces);
            }

            familyTypefaces = null;

            if (!_provider.TryGetFamilyFaces(familyName, out var faces))
            {
                return false;
            }

            familyTypefaces = faces.Select(x => new Typeface(familyName, x.Style, x.Weight, x.Stretch)).ToArray();

            return true;
        }

        public override bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch, string? familyName,
           CultureInfo? culture, out Typeface match)
            => TryMatchCharacter(codepoint, style, weight, stretch, familyName, culture, Script.Unknown, out match, out _);

        internal override bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
            string? familyName, CultureInfo? culture, Script shapingScript, out Typeface match,
            out GlyphTypeface? glyphTypeface)
        {
            if (_provider is null)
            {
                // Delegate to the base algorithm. The platform call is exposed through
                // TryMatchCharacterFromPlatform and invoked at most once per (script-bucket, culture)
                // pair by the base implementation, after every cached candidate has been considered.
                return base.TryMatchCharacter(codepoint, style, weight, stretch, familyName, culture, shapingScript,
                    out match, out glyphTypeface);
            }

            if (familyName == FontFamily.DefaultFontFamilyName)
            {
                familyName = null;
            }

            // Providers use the current culture when there is none.
            var key = new CharacterMatchCache.Key(codepoint, new FontCollectionKey(style, weight, stretch), familyName,
                (culture ?? CultureInfo.CurrentUICulture).Name);

            if (!_characterMatches.TryGet(key, out var characterMatch))
            {
                characterMatch = MatchCharacter(_provider, key, culture);
                _characterMatches.Add(key, characterMatch);
            }

            glyphTypeface = characterMatch.GlyphTypeface;

            if (glyphTypeface is null || !glyphTypeface.CanShapeScript(shapingScript))
            {
                match = default;
                glyphTypeface = null;

                return false;
            }

            match = new Typeface(characterMatch.FontFamily!, style, weight, stretch);

            return true;
        }

        /// <summary>
        /// Finds the face for a character: that of the requested family if it has the character, otherwise
        /// the one the provider picks. Loaded faces are not searched, because the result would depend on
        /// what was used before.
        /// </summary>
        private CharacterMatchCache.Match MatchCharacter(ISystemFontProvider provider, in CharacterMatchCache.Key key,
            CultureInfo? culture)
        {
            var (style, weight, stretch) = key.Properties;

            if (!string.IsNullOrEmpty(key.FamilyName) &&
                TryMatchFamily(key.FamilyName, style, weight, stretch, out var glyphTypeface) &&
                glyphTypeface.CharacterToGlyphMap.ContainsGlyph(key.Codepoint, allowSymbolAlias: true))
            {
                return new CharacterMatchCache.Match(GetMatchedFamily(key.FamilyName), glyphTypeface);
            }

            if (!provider.TryMatchCharacter(key.Codepoint, style, weight, stretch, key.FamilyName, culture,
                    CharacterPresentation.Default, out var face))
            {
                return default;
            }

            // Platforms look for the character first and can return the regular face of a family that has
            // a bold one. A family can also have a bold face without the character, so it is checked.
            // A symbol font the text did not ask for must not answer for a letter.
            if (HasCloserFamilyFace(provider, face, key.Properties) &&
                TryGetFamilyGlyphTypeface(face.FamilyName, style, weight, stretch, out glyphTypeface) &&
                glyphTypeface.CharacterToGlyphMap.ContainsGlyph(key.Codepoint, allowSymbolAlias: false))
            {
                return new CharacterMatchCache.Match(GetMatchedFamily(face.FamilyName), glyphTypeface);
            }

            if (!TryGetOrAddFace(face, key.Properties, out glyphTypeface) ||
                !glyphTypeface.CharacterToGlyphMap.ContainsGlyph(key.Codepoint, allowSymbolAlias: false))
            {
                return default;
            }

            var familyName = string.IsNullOrEmpty(face.FamilyName) ? glyphTypeface.FamilyName : face.FamilyName;

            _matchedFaces.TryAdd((familyName, key.Properties), glyphTypeface);

            return new CharacterMatchCache.Match(GetMatchedFamily(familyName), glyphTypeface);
        }

        /// <summary>
        /// Gets whether the family of a face matched for a character has a face closer to the request.
        /// </summary>
        /// <remarks>
        /// A family request can find another design, such as the display size of PingFang UI instead of its
        /// text size, so a face that is no closer does not replace the matched one.
        /// </remarks>
        private bool HasCloserFamilyFace(ISystemFontProvider provider, SystemFontFace face, FontCollectionKey requestedKey)
        {
            var faceKey = new FontCollectionKey(face.Style, face.Weight, face.Stretch);

            if (faceKey == requestedKey || string.IsNullOrEmpty(face.FamilyName))
            {
                return false;
            }

            var request = (face.FamilyName, requestedKey);

            if (!_familyFaceKeys.TryGetValue(request, out var familyKey))
            {
                familyKey = provider.TryMatchFamily(face.FamilyName, requestedKey.Style, requestedKey.Weight,
                    requestedKey.Stretch, out var familyFace) ?
                    new FontCollectionKey(familyFace.Style, familyFace.Weight, familyFace.Stretch) :
                    null;

                _familyFaceKeys.TryAdd(request, familyKey);
            }

            return familyKey is { } closest &&
                   KeyDistance(closest, requestedKey) < KeyDistance(faceKey, requestedKey);
        }

        private FontFamily GetMatchedFamily(string familyName)
        {
            if (_matchedFamilies.TryGetValue(familyName, out var fontFamily))
            {
                return fontFamily;
            }

            return _matchedFamilies.GetOrAdd(familyName, new FontFamily(null, Key.AbsoluteUri + "#" + familyName));
        }

        protected override bool TryMatchCharacterFromPlatform(
            int codepoint,
            FontCollectionKey key,
            string? familyName,
            CultureInfo? culture,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            glyphTypeface = null;

            if (!_platformImpl.TryMatchCharacter(codepoint, key.Style, key.Weight, key.Stretch, familyName, culture, out var platformTypeface))
            {
                return false;
            }

            var platformKey = new FontCollectionKey(platformTypeface.Style, platformTypeface.Weight, platformTypeface.Stretch);

            // Registered under the platform's key, so future lookups can short-circuit through
            // TryMatchCharacter's Tier C without re-invoking the platform.
            return TryGetOrAddPlatformGlyphTypeface(platformTypeface, platformTypeface.FamilyName, platformKey,
                out glyphTypeface);
        }
    }
}
