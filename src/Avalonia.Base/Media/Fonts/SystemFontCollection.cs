using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading;
using Avalonia.Media.Fonts.Tables.Variation;
using Avalonia.Media.TextFormatting.Unicode;
using Avalonia.Platform;

namespace Avalonia.Media.Fonts
{
    /// <summary>
    /// System font collection over an <see cref="ISystemFontProvider"/>. The provider enumerates and
    /// matches system fonts as <see cref="SystemFontFace"/> descriptors; the collection loads the
    /// faces, simulates the styles they lack and caches the answers. Families are enumerated on the
    /// first query, so registering the collection does no native work.
    /// </summary>
    /// <remarks>
    /// An answer depends on the request alone, never on the faces earlier requests loaded. Every face
    /// of a font file is parsed once: a named instance is a variation of that root typeface, and a
    /// simulated face is a variant of the face it simulates.
    /// </remarks>
    internal class SystemFontCollection : FontCollectionBase
    {
        private readonly Uri _key;
        private readonly ISystemFontProvider _provider;
        private readonly object _familiesLock = new();
        private volatile bool _familiesInitialized;
        private volatile bool _defaultResolved;
        private FontFamily? _defaultFontFamily;
        private SystemFontFace? _defaultFace;

        // The family cache of the base holds the answers to requests. These hold the faces the answers
        // come from. Lazy loads each file face once, also when several threads ask for it first.
        private readonly ConcurrentDictionary<(object Source, int FaceIndex), Lazy<GlyphTypeface?>> _roots = new();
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

        public SystemFontCollection(Uri key, ISystemFontProvider provider)
        {
            _key = key ?? throw new ArgumentNullException(nameof(key));
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        }

        public override Uri Key => _key;

        // The provider lists the families of a font's instances itself. Deriving them from loaded faces
        // would make a family appear once an unrelated request loads its font.
        internal override bool RegistersInstanceFamilies => false;

        private protected override void EnsureFamilies()
        {
            if (_familiesInitialized)
            {
                return;
            }

            lock (_familiesLock)
            {
                if (_familiesInitialized)
                {
                    return;
                }

                foreach (var familyName in _provider.GetFontFamilyNames())
                {
                    if (!string.IsNullOrEmpty(familyName))
                    {
                        AddFontFamily(familyName);
                    }
                }

                _familiesInitialized = true;
            }
        }

        public override bool TryGetDefaultFontFamily([NotNullWhen(true)] out FontFamily? fontFamily)
        {
            if (!_defaultResolved)
            {
                lock (_familiesLock)
                {
                    if (!_defaultResolved)
                    {
                        if (_provider.TryGetDefaultFontFace(out var face))
                        {
                            _defaultFace = face;
                            _defaultFontFamily = new FontFamily(face.FamilyName);
                        }

                        _defaultResolved = true;
                    }
                }
            }

            fontFamily = _defaultFontFamily;

            return fontFamily is not null;
        }

        public override bool TryGetGlyphTypeface(string familyName, FontStyle style, FontWeight weight,
            FontStretch stretch, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            EnsureFamilies();

            if (TryMatchFamily(familyName, style, weight, stretch, out glyphTypeface))
            {
                return true;
            }

            var key = new FontCollectionKey(style, weight, stretch);

            if (_matchedFaces.TryGetValue((familyName, key), out glyphTypeface))
            {
                return true;
            }

            // The platform can name its default font with a private name it does not match families by.
            if (TryGetDefaultFace(familyName, out var defaultFace) &&
                TryGetOrAddFace(defaultFace, key, out glyphTypeface))
            {
                _matchedFaces.TryAdd((familyName, key), glyphTypeface);

                return true;
            }

            return false;
        }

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
                TryGetFamilyGlyphTypeface(familyName, new FontCollectionKey(style, weight, stretch), out glyphTypeface))
            {
                return true;
            }

            return TryGetFamilyGlyphTypeface(normalizedFamilyName,
                new FontCollectionKey(typeface.Style, typeface.Weight, typeface.Stretch), out glyphTypeface);
        }

        /// <summary>
        /// Gets the glyph typeface of the family with exactly the given name that matches the request.
        /// </summary>
        private bool TryGetFamilyGlyphTypeface(string familyName, FontCollectionKey key,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            if (_glyphTypefaceCache.TryGetValue(familyName, out var glyphTypefaces) &&
                glyphTypefaces.TryGetValue(key, out glyphTypeface))
            {
                return glyphTypeface != null;
            }

            if (!_provider.TryMatchFamily(familyName, key.Style, key.Weight, key.Stretch, out var face))
            {
                TryAddGlyphTypeface(familyName, key, null);

                glyphTypeface = null;

                return false;
            }

            if (!TryGetOrAddFace(face, key, out glyphTypeface))
            {
                return false;
            }

            // Only the requested name and properties get the answer. The names inside the font file and
            // the platform's own name for the family are requests the provider can answer with another
            // face.
            return AddAnswer(familyName, key, ref glyphTypeface);
        }

        /// <summary>
        /// Caches the face that answers a request, or takes the one another thread cached for it first.
        /// </summary>
        private bool AddAnswer(string familyName, FontCollectionKey key, ref GlyphTypeface glyphTypeface)
        {
            if (!TryAddGlyphTypeface(familyName, key, glyphTypeface) &&
                _glyphTypefaceCache.TryGetValue(familyName, out var glyphTypefaces) &&
                glyphTypefaces.TryGetValue(key, out var existing) && existing is not null)
            {
                glyphTypeface = existing;
            }

            return true;
        }

        private bool TryGetDefaultFace(string familyName, [NotNullWhen(true)] out SystemFontFace? face)
        {
            face = TryGetDefaultFontFamily(out _) ? _defaultFace : null;

            return face is not null && string.Equals(face.FamilyName, familyName, StringComparison.OrdinalIgnoreCase);
        }

        public override bool TryGetFamilyTypefaces(string familyName, [NotNullWhen(true)] out IReadOnlyList<Typeface>? familyTypefaces)
        {
            familyTypefaces = null;

            if (!_provider.TryGetFamilyFaces(familyName, out var faces))
            {
                return false;
            }

            var fontFamily = new FontFamily(Key + "#" + familyName);
            var typefaces = new Typeface[faces.Count];

            for (var i = 0; i < faces.Count; i++)
            {
                typefaces[i] = new Typeface(fontFamily, faces[i].Style, faces[i].Weight, faces[i].Stretch);
            }

            familyTypefaces = typefaces;

            return true;
        }

        internal override bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
            string? familyName, CultureInfo? culture, Script shapingScript, bool emojiPresentation,
            out Typeface match, out GlyphTypeface? glyphTypeface)
        {
            if (familyName == FontFamily.DefaultFontFamilyName)
            {
                familyName = null;
            }

            // Providers use the current culture when there is none.
            var key = new CharacterMatchCache.Key(codepoint, new FontCollectionKey(style, weight, stretch), familyName,
                (culture ?? CultureInfo.CurrentUICulture).Name, emojiPresentation);

            if (!_characterMatches.TryGet(key, out var characterMatch))
            {
                characterMatch = MatchCharacter(key, culture);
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
        private CharacterMatchCache.Match MatchCharacter(in CharacterMatchCache.Key key, CultureInfo? culture)
        {
            if (!string.IsNullOrEmpty(key.FamilyName) &&
                TryMatchFamily(key.FamilyName, key.Properties.Style, key.Properties.Weight, key.Properties.Stretch,
                    out var glyphTypeface) &&
                glyphTypeface.CharacterToGlyphMap.ContainsGlyph(key.Codepoint, allowSymbolAlias: true))
            {
                return new CharacterMatchCache.Match(GetMatchedFamily(key.FamilyName), glyphTypeface);
            }

            // A platform matches a character in its default presentation, so a text-default character asked
            // for as emoji (U+2600 with U+FE0F) would get a text face. The emoji font is found through a
            // character that defaults to emoji.
            if (key.EmojiPresentation && !new Codepoint((uint)key.Codepoint).HasEmojiPresentation &&
                TryMatchProviderCharacter(FontFallbackScriptHints.EmojiProbeCodepoint, key, culture, out var emojiMatch))
            {
                return emojiMatch;
            }

            return TryMatchProviderCharacter(key.Codepoint, key, culture, out var match) ? match : default;
        }

        /// <summary>
        /// The presentation to ask the provider for. Text is only asked for where an emoji font could answer.
        /// </summary>
        private static CharacterPresentation GetPresentation(in CharacterMatchCache.Key key)
        {
            if (key.EmojiPresentation)
            {
                return CharacterPresentation.Emoji;
            }

            var codepoint = new Codepoint((uint)key.Codepoint);

            return codepoint.HasEmojiPresentation ||
                   codepoint.GraphemeBreakClass == GraphemeBreakClass.ExtendedPictographic ?
                CharacterPresentation.Text :
                CharacterPresentation.Default;
        }

        /// <summary>
        /// Gets the face the provider picks for <paramref name="codepoint"/>, if it also has the character
        /// of the request.
        /// </summary>
        private bool TryMatchProviderCharacter(int codepoint, in CharacterMatchCache.Key key, CultureInfo? culture,
            out CharacterMatchCache.Match match)
        {
            match = default;

            var properties = key.Properties;

            if (!_provider.TryMatchCharacter(codepoint, properties.Style, properties.Weight, properties.Stretch,
                    key.FamilyName, culture, GetPresentation(key), out var face))
            {
                return false;
            }

            // Platforms look for the character first and can return the regular face of a family that has
            // a bold one. A family can also have a bold face without the character, so it is checked.
            // A symbol font the text did not ask for must not answer for a letter.
            if (HasCloserFamilyFace(face, properties) &&
                TryGetFamilyGlyphTypeface(face.FamilyName, properties, out var glyphTypeface) &&
                glyphTypeface.CharacterToGlyphMap.ContainsGlyph(key.Codepoint, allowSymbolAlias: false))
            {
                match = new CharacterMatchCache.Match(GetMatchedFamily(face.FamilyName), glyphTypeface);

                return true;
            }

            if (!TryGetOrAddFace(face, properties, out glyphTypeface) ||
                !glyphTypeface.CharacterToGlyphMap.ContainsGlyph(key.Codepoint, allowSymbolAlias: false))
            {
                return false;
            }

            var familyName = string.IsNullOrEmpty(face.FamilyName) ? glyphTypeface.FamilyName : face.FamilyName;

            _matchedFaces.TryAdd((familyName, properties), glyphTypeface);

            match = new CharacterMatchCache.Match(GetMatchedFamily(familyName), glyphTypeface);

            return true;
        }

        /// <summary>
        /// Gets whether the family of a face matched for a character has a face closer to the request.
        /// </summary>
        /// <remarks>
        /// A family request can find another design, such as the display size of PingFang UI instead of its
        /// text size, so a face that is no closer does not replace the matched one.
        /// </remarks>
        private bool HasCloserFamilyFace(SystemFontFace face, FontCollectionKey requestedKey)
        {
            var faceKey = new FontCollectionKey(face.Style, face.Weight, face.Stretch);

            if (faceKey == requestedKey || string.IsNullOrEmpty(face.FamilyName))
            {
                return false;
            }

            var request = (face.FamilyName, requestedKey);

            if (!_familyFaceKeys.TryGetValue(request, out var familyKey))
            {
                familyKey = _provider.TryMatchFamily(face.FamilyName, requestedKey.Style, requestedKey.Weight,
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

        private static FontCollectionKey GetKey(SystemFontFace face) => new(face.Style, face.Weight, face.Stretch);

        /// <summary>
        /// Gets the glyph typeface of a face the provider matched for the requested key. A variable face
        /// moves along its axes towards the key, and a style the face still lacks is simulated.
        /// </summary>
        private bool TryGetOrAddFace(SystemFontFace face, FontCollectionKey requestedKey,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            if (!TryGetOrAddFace(face, out glyphTypeface))
            {
                return false;
            }

            var faceKey = GetKey(face);

            if (faceKey == requestedKey)
            {
                return true;
            }

            // The axes only say where the requested weight lies if they agree with the provider about the
            // weight of the matched face: Apple's Skia font has a wght axis from 0.48 to 3.2.
            if (glyphTypeface.VariationAxes.Count > 0 && glyphTypeface.ToFontCollectionKey().StyleEquals(faceKey))
            {
                // A family can be condensed by design, such as sans-serif-condensed on Android, which is an
                // instance of Roboto. A request without a stretch must not widen it.
                glyphTypeface = ResolveFromFace(glyphTypeface, requestedKey.Stretch == FontStretch.Normal ?
                    requestedKey with { Stretch = faceKey.Stretch } :
                    requestedKey);
            }
            else if (glyphTypeface.VariationAxes.Count > 0)
            {
                // CoreText reports the weight 400 for the bold italic instance of the system font, so an
                // instance that is heavier by its axis value must not be emboldened.
                var weight = glyphTypeface.Weight > faceKey.Weight ? glyphTypeface.Weight : faceKey.Weight;

                glyphTypeface = glyphTypeface.WithSimulations(GetFontSimulations(requestedKey.Style,
                    requestedKey.Weight, faceKey.Style, weight));
            }
            else if (TryCreateSyntheticGlyphTypeface(glyphTypeface, requestedKey.Style, requestedKey.Weight,
                         requestedKey.Stretch, out var synthetic))
            {
                glyphTypeface = synthetic;
            }

            return true;
        }

        /// <remarks>
        /// The variant is cached on its source face, so nothing is added to the family cache, where it
        /// would answer requests for the names inside the font file.
        /// </remarks>
        public override bool TryCreateSyntheticGlyphTypeface(GlyphTypeface glyphTypeface, FontStyle style,
            FontWeight weight, FontStretch stretch, [NotNullWhen(true)] out GlyphTypeface? syntheticGlyphTypeface)
        {
            var fontSimulations = GetFontSimulations(style, weight, glyphTypeface.Style, glyphTypeface.Weight);

            if (fontSimulations == FontSimulations.None)
            {
                syntheticGlyphTypeface = null;

                return false;
            }

            syntheticGlyphTypeface = glyphTypeface.WithSimulations(fontSimulations |
                GetRetainedSimulations(glyphTypeface, style, weight));

            return true;
        }

        /// <summary>
        /// Gets the glyph typeface of a face the provider described, at the instance it described.
        /// </summary>
        private bool TryGetOrAddFace(SystemFontFace face, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            var id = face.Id;

            if (_faces.TryGetValue(id, out glyphTypeface))
            {
                return true;
            }

            var root = _roots.GetOrAdd((id.Source, id.FaceIndex),
                static (_, f) => new Lazy<GlyphTypeface?>(() => LoadRoot(f), LazyThreadSafetyMode.ExecutionAndPublication),
                face).Value;

            if (root is null)
            {
                return false;
            }

            glyphTypeface = _faces.GetOrAdd(id, face.VariationSettings is { } settings
                ? root.WithVariations(settings)
                : root.WithVariation(root.GetPlatformInstancePosition()));

            return true;
        }

        private static GlyphTypeface? LoadRoot(SystemFontFace face)
        {
            if (!face.TryOpenFontMemory(out var fontMemory))
            {
                return null;
            }

            var glyphTypeface = GlyphTypeface.TryCreate(fontMemory, face.Style, face.Weight);

            if (glyphTypeface is null)
            {
                fontMemory.Dispose();
            }

            return glyphTypeface;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);

            // Roots own the variations and simulated variants handed out from them.
            foreach (var root in _roots.Values)
            {
                if (root.IsValueCreated)
                {
                    root.Value?.Dispose();
                }
            }

            _provider.Dispose();
        }
    }
}
