using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia.Media.Fonts.Tables;
using Avalonia.Media.Fonts.Tables.Variation;
using Avalonia.Media.TextFormatting.Unicode;
using Avalonia.Platform;

namespace Avalonia.Media.Fonts
{
    public abstract class FontCollectionBase : IFontCollection
    {
        private static readonly FontCollectionKey s_regularKey =
            new(FontStyle.Normal, FontWeight.Normal, FontStretch.Normal);

        private static readonly Comparer<FontFamily> FontFamilyNameComparer =
            Comparer<FontFamily>.Create((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        // Make this internal for testing purposes
        internal readonly ConcurrentDictionary<string, ConcurrentDictionary<FontCollectionKey, GlyphTypeface?>> _glyphTypefaceCache =
            new(StringComparer.OrdinalIgnoreCase);

        // Cache of resolved script/culture fallback family names. A non-null value is the preferred
        // fallback family for that script bucket: a Tier B hint that is still re-checked for coverage
        // per codepoint, and which does NOT by itself suppress a platform call. A null value is a
        // *negative* entry that prevents repeated platform-fallback calls for the same script bucket.
        private readonly ConcurrentDictionary<ScriptFallbackKey, string?> _scriptFallbackCache = new();

        // Families recorded for an emoji bucket. Emoji fonts and text symbol fonts map many of the
        // same codepoints, so coverage cannot tell which presentation a loaded face draws; a family
        // chosen for emoji answers emoji from the cache sweep and never text.
        private readonly ConcurrentDictionary<string, byte> _emojiFamilies = new(StringComparer.OrdinalIgnoreCase);

        private readonly object _fontFamiliesLock = new();
        private volatile FontFamily[] _fontFamilies = Array.Empty<FontFamily>();

        // Font matching data of each variable face, built on the first request the face's
        // registered keys cannot answer.
        private readonly ConditionalWeakTable<GlyphTypeface, VariableFace> _variableFaces = new();

        // Instance families of registered variable faces, keyed by the family name the font's
        // STAT table composes (e.g. "Inter Variable Display"). Their faces are created on
        // the first lookup of the family.
        private readonly ConcurrentDictionary<string, InstanceFamily> _instanceFamilies =
            new(StringComparer.OrdinalIgnoreCase);

        // Emoji and text presentation are separate buckets: U+1F600 and U+2605 are both Script.Common,
        // and a face recorded for one must not be replayed for the other.
        private readonly record struct ScriptFallbackKey(Script Script, bool EmojiPresentation, string? CultureName);

        public abstract Uri Key { get; }

        public int Count
        {
            get
            {
                EnsureFamilies();

                return _fontFamilies.Length;
            }
        }

        public FontFamily this[int index]
        {
            get
            {
                EnsureFamilies();

                return _fontFamilies[index];
            }
        }

        /// <summary>
        /// Hook for collections that enumerate their families lazily (system font collections
        /// defer platform enumeration until the first query). Called before any read of the
        /// family set. The default implementation does nothing.
        /// </summary>
        private protected virtual void EnsureFamilies()
        {
        }

        /// <summary>
        /// Tries to get the collection's default font family. The base implementation has no
        /// default; system font collections answer the platform's UI font and embedded
        /// collections their first family.
        /// </summary>
        /// <param name="fontFamily">The default font family, if the collection has one.</param>
        /// <returns><see langword="true"/> if the collection has a default font family; otherwise, <see langword="false"/>.</returns>
        public virtual bool TryGetDefaultFontFamily([NotNullWhen(true)] out FontFamily? fontFamily)
        {
            fontFamily = null;

            return false;
        }

        /// <summary>
        /// Computes the algorithmic style simulations needed to satisfy a request from a face
        /// with the specified designed properties: bold when a weight of at least 600 is requested
        /// from a lighter face, oblique when a non-normal style is requested from an upright face.
        /// Any slanted face, italic or oblique, satisfies a slanted request, and slanting it again
        /// would draw it at twice the angle.
        /// One policy for all platform bindings; providers return designed properties only.
        /// </summary>
        private protected static FontSimulations GetFontSimulations(FontStyle requestedStyle, FontWeight requestedWeight,
            FontStyle style, FontWeight weight)
        {
            var fontSimulations = FontSimulations.None;

            if ((int)requestedWeight >= 600 && weight < requestedWeight)
            {
                fontSimulations |= FontSimulations.Bold;
            }

            if (requestedStyle != FontStyle.Normal && style == FontStyle.Normal)
            {
                fontSimulations |= FontSimulations.Oblique;
            }

            return fontSimulations;
        }

        /// <summary>
        /// Gets the simulations of a face a request still needs: a Bold Italic made from a simulated Bold
        /// stays bold, while an upright Black made from a simulated Bold Italic drops the slant.
        /// </summary>
        private protected static FontSimulations GetRetainedSimulations(GlyphTypeface glyphTypeface,
            FontStyle requestedStyle, FontWeight requestedWeight)
        {
            var requested = FontSimulations.None;

            if (requestedWeight >= FontWeight.SemiBold)
            {
                requested |= FontSimulations.Bold;
            }

            if (requestedStyle != FontStyle.Normal)
            {
                requested |= FontSimulations.Oblique;
            }

            return requested & glyphTypeface.FontSimulations;
        }

        public virtual bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
            string? familyName, CultureInfo? culture, out Typeface match)
            => TryMatchCharacter(codepoint, style, weight, stretch, familyName, culture, Script.Unknown, out match);

        /// <summary>
        /// Character-to-typeface match with an optional shaping-capability constraint. When
        /// <paramref name="shapingScript"/> is a complex script, only candidates that can shape it
        /// (<see cref="GlyphTypeface.CanShapeScript"/>) are considered; <see cref="Script.Unknown"/>
        /// imposes no constraint and is identical to the public overload.
        /// </summary>
        internal bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
            string? familyName, CultureInfo? culture, Script shapingScript, out Typeface match)
            => TryMatchCharacter(codepoint, style, weight, stretch, familyName, culture, shapingScript,
                FontFallbackScriptHints.HasEmojiPresentation(new Codepoint((uint)codepoint)), out match);

        /// <summary>
        /// Character-to-typeface match for a codepoint requested in emoji or text presentation, as
        /// <see cref="FontFallbackScriptHints.HasEmojiPresentation(ReadOnlySpan{char})"/> decides it
        /// for the codepoint's grapheme cluster. The other overloads use the codepoint's default.
        /// </summary>
        internal bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
            string? familyName, CultureInfo? culture, Script shapingScript, bool emojiPresentation, out Typeface match)
            => TryMatchCharacter(codepoint, style, weight, stretch, familyName, culture, shapingScript,
                emojiPresentation, out match, out _);

        /// <summary>
        /// Character-to-typeface match that also returns the matched face where the collection knows it.
        /// A lookup of <paramref name="match"/> can find another face of the family, one that does not
        /// have the character.
        /// </summary>
        internal virtual bool TryMatchCharacter(int codepoint, FontStyle style, FontWeight weight, FontStretch stretch,
            string? familyName, CultureInfo? culture, Script shapingScript, bool emojiPresentation,
            out Typeface match, out GlyphTypeface? glyphTypeface)
        {
            EnsureFamilies();

            match = default;
            glyphTypeface = null;

            var key = new FontCollectionKey { Style = style, Weight = weight, Stretch = stretch };
            var cp = new Codepoint((uint)codepoint);
            var script = cp.Script;
            var refinedScript = FontFallbackScriptHints.RefineWithCulture(cp, culture);
            var scriptKey = new ScriptFallbackKey(
                FontFallbackScriptHints.GetBucketScript(cp, emojiPresentation, culture), emojiPresentation,
                culture?.Name);

            // --- Tier A: requested family, coverage-checked, culture-compatible ---
            if (familyName != null &&
                _glyphTypefaceCache.TryGetValue(familyName, out var requestedFamily) &&
                TryGetCoveringMatchForFamily(familyName, requestedFamily, key, codepoint, culture, shapingScript, allowSymbolAlias: true, out var requestedGlyphTypeface) &&
                IsCultureCompatible(requestedGlyphTypeface, culture, script))
            {
                match = BuildTypefaceWithSynthesis(requestedGlyphTypeface, familyName, key);
                return true;
            }

            // --- Tier B: cached script/culture resolution ---
            if (FontFallbackScriptHints.IsLocaleSensitive(refinedScript) || culture != null)
            {
                if (_scriptFallbackCache.TryGetValue(scriptKey, out var cachedFamily) &&
                    cachedFamily != null &&
                    !string.Equals(cachedFamily, familyName, StringComparison.OrdinalIgnoreCase) &&
                    _glyphTypefaceCache.TryGetValue(cachedFamily, out var cachedTypefaces) &&
                    TryGetCoveringMatchForFamily(cachedFamily, cachedTypefaces, key, codepoint, culture, shapingScript, allowSymbolAlias: false, out var cachedGlyphTypeface))
                {
                    match = BuildTypefaceWithSynthesis(cachedGlyphTypeface, cachedFamily, key);
                    return true;
                }
            }

            // --- Tier C: deterministic cache sweep (non last-resort), culture-scored ---
            // Only faces for the requested writing system answer here: a loaded face that merely maps
            // the codepoint (a Korean face for Japanese Han) waits until the platform, which places
            // text by language, had its turn. Han in a culture that names no writing system never
            // answers here, so whichever CJK face happens to be loaded does not decide it; the
            // platform's choice is recorded for the bucket and Tier B replays it. Emoji fonts and text
            // symbol fonts map many of the same codepoints, so emoji are answered here only by a family
            // chosen for an emoji bucket, and text never by one.
            if (TryMatchInCache(cp, key, familyName, culture, script, refinedScript, shapingScript, emojiPresentation,
                    isLastResort: false, writingSystemOnly: true, out var bestGt, out var bestFamilyName))
            {
                // The sweep returns the nearest cached key for the winning family. A codepoint the
                // bucket family can't cover (e.g. the Simplified-only 华 when the bucket is a JP font)
                // lands here, so the platform's match for the requested key is needed here too:
                // otherwise a Bold face cached for an earlier run is rendered for a Normal request.
                if (_glyphTypefaceCache.TryGetValue(bestFamilyName, out var bestFamily))
                {
                    bestGt = PreferPlatformMatch(bestGt, bestFamilyName, bestFamily, key, codepoint, culture,
                        shapingScript, allowSymbolAlias: false);
                }

                if (FontFallbackScriptHints.IsLocaleSensitive(refinedScript) || culture != null)
                {
                    RecordBucketFamily(scriptKey, bestFamilyName);
                }

                match = BuildTypefaceWithSynthesis(bestGt, bestFamilyName, key);
                return true;
            }

            // --- Tier D: platform fallback ---
            // Only a *negative* cache entry (the platform had no font for this script bucket)
            // suppresses a retry. A *positive* entry must not: it records a preferred family for the
            // bucket, but that family may not cover THIS codepoint - e.g. 中 (U+4E2D) resolves to a CJK
            // font that lacks the Simplified-only 华 (U+534E) - and the platform resolves per codepoint,
            // so it may still place a codepoint the bucket's font cannot. Reaching Tier D already means
            // no cached family covered this codepoint.
            // Skipped for shaping-constrained queries: the platform match is not capability-checked,
            // and the caller's unconstrained pass already covers the platform path (so the negative
            // cache stays consistent with unconstrained lookups).
            if (shapingScript == Script.Unknown)
            {
                var hasCacheEntry = _scriptFallbackCache.TryGetValue(scriptKey, out var cachedFamily);
                var platformAlreadyAttempted = hasCacheEntry && cachedFamily is null;

                // The platform answers a single codepoint in its default presentation, so a text-default
                // codepoint asked for as emoji (U+2600 with U+FE0F) would get a text face. Its emoji font
                // is found through a codepoint that defaults to emoji instead; it becomes the bucket's
                // family, and answers this request when it maps the codepoint.
                if (!hasCacheEntry && emojiPresentation && !cp.HasEmojiPresentation &&
                    TryMatchCharacterFromPlatform(FontFallbackScriptHints.EmojiProbeCodepoint, key, familyName,
                        culture, out var emojiGt))
                {
                    RecordBucketFamily(scriptKey, emojiGt.FamilyName);
                    hasCacheEntry = true;

                    if (emojiGt.CharacterToGlyphMap.ContainsGlyph(codepoint, allowSymbolAlias: false))
                    {
                        match = BuildTypefaceWithSynthesis(emojiGt, null, key);
                        return true;
                    }
                }
                // A symbol font the text did not ask for is no match, but says nothing about the rest of the
                // bucket either, so it must not leave a negative entry behind.
                var rejectedSymbolFont = false;

                if (!platformAlreadyAttempted &&
                    TryMatchCharacterFromPlatform(codepoint, key, familyName, culture, out var platformGt) &&
                    !(rejectedSymbolFont = platformGt.CharacterToGlyphMap.IsSymbolAlias(codepoint) &&
                        (familyName == null || !IsOfFamily(platformGt, familyName))))
                {
                    // Keep any existing positive hint (TryAdd won't overwrite); registering the match
                    // lets later lookups for this codepoint be served by Tier C without the platform.
                    RecordBucketFamily(scriptKey, platformGt.FamilyName);

                    // A face of the requested family is also its answer for the requested key, where
                    // Tier A looks for it, so a later request does not ask the platform again.
                    if (familyName != null && IsOfFamily(platformGt, familyName))
                    {
                        TryAddGlyphTypeface(familyName, key, platformGt);
                    }

                    match = BuildTypefaceWithSynthesis(platformGt, null, key);
                    return true;
                }

                // Record a negative only when nothing was cached for the bucket yet, so a positive hint
                // for one codepoint isn't downgraded to a negative by another the platform can't place.
                if (!hasCacheEntry && !rejectedSymbolFont)
                {
                    _scriptFallbackCache.TryAdd(scriptKey, null);
                }
            }

            // --- Coverage sweep: a loaded face for another writing system still beats no glyph ---
            // Not recorded as the bucket's family, so a later request asks the platform again.
            if (TryMatchInCache(cp, key, familyName, culture, script, refinedScript, shapingScript, emojiPresentation,
                    isLastResort: false, writingSystemOnly: false, out var coveringGt, out var coveringFamilyName))
            {
                if (_glyphTypefaceCache.TryGetValue(coveringFamilyName, out var coveringFamily))
                {
                    coveringGt = PreferPlatformMatch(coveringGt, coveringFamilyName, coveringFamily, key, codepoint,
                        culture, shapingScript, allowSymbolAlias: false);
                }

                match = BuildTypefaceWithSynthesis(coveringGt, coveringFamilyName, key);
                return true;
            }

            // --- Tier E: last-resort cache sweep ---
            if (TryMatchInCache(cp, key, familyName, culture, script, refinedScript, shapingScript, emojiPresentation,
                    isLastResort: true, writingSystemOnly: false, out var lrGt, out var lrFamilyName))
            {
                match = BuildTypefaceWithSynthesis(lrGt, lrFamilyName, key);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Records <paramref name="familyName"/> as the bucket's family unless the bucket already has
        /// an entry, and marks it as an emoji family when the bucket is one.
        /// </summary>
        private void RecordBucketFamily(ScriptFallbackKey scriptKey, string familyName)
        {
            if (_scriptFallbackCache.TryAdd(scriptKey, familyName) && scriptKey.EmojiPresentation)
            {
                _emojiFamilies.TryAdd(familyName, 0);
            }
        }

        private bool TryMatchInCache(
            Codepoint codepoint,
            FontCollectionKey key,
            string? skipFamilyName,
            CultureInfo? culture,
            Script script,
            Script refinedScript,
            Script shapingScript,
            bool emojiPresentation,
            bool isLastResort,
            bool writingSystemOnly,
            [NotNullWhen(true)] out GlyphTypeface? bestGlyphTypeface,
            [NotNullWhen(true)] out string? bestFamilyName)
        {
            bestGlyphTypeface = null;
            bestFamilyName = null;

            // Iterate the sorted family snapshot for deterministic order.
            var snapshot = _fontFamilies;
            var bestScore = int.MinValue;

            for (var i = 0; i < snapshot.Length; i++)
            {
                var familyName = snapshot[i].Name;

                if (skipFamilyName != null && string.Equals(familyName, skipFamilyName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!_glyphTypefaceCache.TryGetValue(familyName, out var glyphTypefaces))
                {
                    continue;
                }

                if (!TryGetCoveringMatch(glyphTypefaces, key, (int)codepoint.Value, isLastResort, shapingScript,
                        allowSymbolAlias: false, out var candidate))
                {
                    continue;
                }

                if (writingSystemOnly &&
                    (emojiPresentation != _emojiFamilies.ContainsKey(familyName) ||
                     !emojiPresentation &&
                     FontFallbackScriptHints.MatchWritingSystem(candidate, codepoint, culture) is
                         WritingSystemMatch.Mismatch or WritingSystemMatch.Unspecified))
                {
                    continue;
                }

                var score = ScoreCandidate(candidate, key, culture, script, refinedScript);

                if (score > bestScore)
                {
                    bestScore = score;
                    bestGlyphTypeface = candidate;
                    bestFamilyName = familyName;
                }
            }

            return bestGlyphTypeface != null;
        }

        private static int ScoreCandidate(
            GlyphTypeface candidate,
            FontCollectionKey requestedKey,
            CultureInfo? culture,
            Script script,
            Script refinedScript)
        {
            var score = 0;

            // Exact culture match in the font's name table.
            if (culture != null && candidate.FamilyNames.ContainsKey(culture))
            {
                score += 8;
            }
            else if (culture != null)
            {
                var parent = culture.Parent;

                if (parent != null && parent != CultureInfo.InvariantCulture && candidate.FamilyNames.ContainsKey(parent))
                {
                    score += 4;
                }
            }

            // Self-declared culture coverage via OS/2 codepage bits or meta dlng/slng.
            if (culture != null && FontFallbackScriptHints.IsFontCompatibleWithCulture(candidate, culture))
            {
                score += 4;
            }

            // Font's primary script aligns with the requested script — ask the font directly.
            if (FontFallbackScriptHints.IsLocaleSensitive(refinedScript))
            {
                if (candidate.SupportsScript(refinedScript))
                {
                    score += 2;
                }
                else if (refinedScript != script && candidate.SupportsScript(script))
                {
                    score += 1;
                }
            }

            if (candidate.ToFontCollectionKey().StyleEquals(requestedKey))
            {
                score += 1;
            }

            return score;
        }

        private static bool IsCultureCompatible(GlyphTypeface candidate, CultureInfo? culture, Script script)
        {
            // If no culture or codepoint is locale-insensitive, the candidate is fine.
            if (culture == null || !FontFallbackScriptHints.IsLocaleSensitive(script))
            {
                return true;
            }

            // Positive signal from the font's own self-declaration (OS/2 codepage bits or meta dlng/slng).
            // When the font declares coverage we accept it as compatible regardless of localized names.
            if (FontFallbackScriptHints.IsFontCompatibleWithCulture(candidate, culture))
            {
                return true;
            }

            // If the font has no localized family names at all, treat as compatible (no negative signal).
            if (candidate.FamilyNames.Count == 0)
            {
                return true;
            }

            if (candidate.FamilyNames.ContainsKey(culture))
            {
                return true;
            }

            var parent = culture.Parent;

            if (parent != null && parent != CultureInfo.InvariantCulture && candidate.FamilyNames.ContainsKey(parent))
            {
                return true;
            }

            // The font advertises localized names but not for this culture — reject so Tier C can score.
            return false;
        }

        /// <summary>
        /// Builds the fallback typeface for a face that maps the codepoint. When the face does not
        /// match <paramref name="requestedKey"/>, the key is resolved from that face the way a
        /// family lookup resolves it (named instance, axis value, nearest position, simulation) and
        /// the result is cached under the requested key, which the returned typeface resolves
        /// through. Varied clones and simulated faces share the face's character map, so the result
        /// still maps the codepoint. <paramref name="matchedFamilyName"/> is the family the face was
        /// found in, or <see langword="null"/> when it came from the platform.
        /// </summary>
        private Typeface BuildTypefaceWithSynthesis(GlyphTypeface glyphTypeface, string? matchedFamilyName,
            FontCollectionKey requestedKey)
        {
            // The face of an instance family is named by the root family, which resolves the
            // requested key at the root's own optical size and custom axis values. Staying in the
            // instance family keeps the typeface resolving to the position it was matched at.
            var familyName = matchedFamilyName is not null && _instanceFamilies.ContainsKey(matchedFamilyName) ?
                matchedFamilyName :
                glyphTypeface.FamilyName;

            // An entry already cached under the requested key is what the returned typeface
            // resolves to, so resolving again would only repeat the work.
            if (!glyphTypeface.ToFontCollectionKey().StyleEquals(requestedKey) &&
                !(_glyphTypefaceCache.TryGetValue(familyName, out var glyphTypefaces) &&
                  glyphTypefaces.TryGetValue(requestedKey, out var cached) && cached is not null))
            {
                TryAddGlyphTypeface(familyName, requestedKey, ResolveFromFace(glyphTypeface, requestedKey));
            }

            return new Typeface(
                new FontFamily(null, Key.AbsoluteUri + "#" + familyName),
                requestedKey.Style,
                requestedKey.Weight,
                requestedKey.Stretch);
        }

        /// <summary>
        /// Resolves <paramref name="key"/> from <paramref name="glyphTypeface"/> alone: a named
        /// instance or axis position of a variable face first, then the nearest of those
        /// positions, then a simulation of the nearest face. Returns <paramref name="glyphTypeface"/>
        /// when nothing gets closer.
        /// </summary>
        private protected GlyphTypeface ResolveFromFace(GlyphTypeface glyphTypeface, FontCollectionKey key)
        {
            // A one-face family: the face is registered under its style alone, the way a request
            // is keyed.
            var faces = new Dictionary<FontCollectionKey, GlyphTypeface?>
            {
                [glyphTypeface.ToFontCollectionKey() with { Variation = default }] = glyphTypeface
            };

            if (!TryGetMatch(faces, key, allowNearestMatch: true, out var nearest, out var matchKind))
            {
                return glyphTypeface;
            }

            if (matchKind == MatchKind.VariedFace)
            {
                return nearest;
            }

            if (!nearest.ToFontCollectionKey().StyleEquals(key) &&
                TryCreateSyntheticGlyphTypeface(nearest, key.Style, key.Weight, key.Stretch, out var synthetic))
            {
                return synthetic;
            }

            return nearest;
        }

        /// <summary>
        /// Hook for platform-backed collections (e.g. <see cref="SystemFontCollection"/>) to consult
        /// the underlying font manager for a fallback typeface. Invoked at most once per
        /// (script-bucket, culture) pair from <see cref="FontCollectionBase.TryMatchCharacter(int, FontStyle, FontWeight, FontStretch, string?, CultureInfo?, out Typeface)"/>.
        /// </summary>
        protected virtual bool TryMatchCharacterFromPlatform(
            int codepoint,
            FontCollectionKey key,
            string? familyName,
            CultureInfo? culture,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            glyphTypeface = null;
            return false;
        }

        /// <summary>
        /// Resolves a covering face for a single family at the requested key. Takes the cheap cached
        /// covering match first (an exact-key hit needs nothing more) and only asks the platform when
        /// that match differs in any axis, so a Bold (or Italic, or Condensed) face cached for one run
        /// is not reused for a differently-keyed request of the same family.
        /// </summary>
        private bool TryGetCoveringMatchForFamily(
            string familyName,
            ConcurrentDictionary<FontCollectionKey, GlyphTypeface?> glyphTypefaces,
            FontCollectionKey key,
            int codepoint,
            CultureInfo? culture,
            Script shapingScript,
            bool allowSymbolAlias,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            if (!TryGetCoveringMatch(glyphTypefaces, key, codepoint, isLastResort: false, shapingScript, allowSymbolAlias, out glyphTypeface))
            {
                return false;
            }

            glyphTypeface = PreferPlatformMatch(glyphTypeface, familyName, glyphTypefaces, key, codepoint, culture,
                shapingScript, allowSymbolAlias);
            return true;
        }

        /// <summary>
        /// When <paramref name="glyphTypeface"/>, a covering face cached for <paramref name="familyName"/>,
        /// differs from the requested <paramref name="key"/> in any axis (style, weight or stretch) and is
        /// not the face already chosen for that key, asks the platform for the family's face at the
        /// requested key via <see cref="TryMatchCharacterFromPlatform"/> and returns it when it covers
        /// the codepoint and can shape; otherwise returns the input unchanged. A collection without a
        /// platform keeps the neighbouring match.
        /// </summary>
        /// <remarks>
        /// The cache holds only the faces earlier requests resolved, so its nearest face can be one the
        /// platform judged worse, such as an italic face for an upright request. The platform matches
        /// the request against every face of the family, so its answer is the match even when it is
        /// not the requested key, as for a SemiBold request a family answers with its Bold face. An
        /// answer of that family is cached under the requested key of <paramref name="familyName"/>,
        /// where the next request for it looks.
        /// </remarks>
        private GlyphTypeface PreferPlatformMatch(
            GlyphTypeface glyphTypeface,
            string familyName,
            ConcurrentDictionary<FontCollectionKey, GlyphTypeface?> glyphTypefaces,
            FontCollectionKey key,
            int codepoint,
            CultureInfo? culture,
            Script shapingScript,
            bool allowSymbolAlias)
        {
            // A face cached under the requested key is the answer chosen for that key, so the platform
            // would only return it again.
            if (glyphTypefaces.TryGetValue(key, out var cached) && ReferenceEquals(cached, glyphTypeface))
            {
                return glyphTypeface;
            }

            if (glyphTypeface.ToFontCollectionKey().StyleEquals(key))
            {
                return glyphTypeface;
            }

            if (TryMatchCharacterFromPlatform(codepoint, key, familyName, culture, out var platformMatch) &&
                platformMatch.CharacterToGlyphMap.ContainsGlyph(codepoint, allowSymbolAlias && IsOfFamily(platformMatch, familyName)) &&
                CanShape(platformMatch, shapingScript))
            {
                if (IsOfFamily(platformMatch, familyName))
                {
                    TryAddGlyphTypeface(familyName, key, platformMatch);
                }

                return platformMatch;
            }

            return glyphTypeface;
        }

        /// <summary>
        /// Gets whether a face belongs to a family. A face such as Arial Black reports its own family
        /// name and Arial as its typographic one.
        /// </summary>
        private static bool IsOfFamily(GlyphTypeface glyphTypeface, string familyName)
            => string.Equals(glyphTypeface.TypographicFamilyName, familyName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(glyphTypeface.FamilyName, familyName, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Picks a variant of the family that both is close to the requested key and actually maps
        /// the requested codepoint. Falls back through the existing weight/stretch search but
        /// filters every candidate through the font's character-to-glyph map.
        /// </summary>
        // A candidate satisfies a shaping-capability constraint when it can shape the requested
        // script; Script.Unknown means no constraint (the historical, unconstrained behaviour).
        private static bool CanShape(GlyphTypeface glyphTypeface, Script shapingScript)
            => shapingScript == Script.Unknown || glyphTypeface.CanShapeScript(shapingScript);

        private static bool TryGetCoveringMatch(
            ConcurrentDictionary<FontCollectionKey, GlyphTypeface?> glyphTypefaces,
            FontCollectionKey key,
            int codepoint,
            bool isLastResort,
            Script shapingScript,
            bool allowSymbolAlias,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            // Exact key first.
            if (glyphTypefaces.TryGetValue(key, out glyphTypeface) &&
                glyphTypeface != null &&
                glyphTypeface.IsLastResort == isLastResort &&
                glyphTypeface.CharacterToGlyphMap.ContainsGlyph(codepoint, allowSymbolAlias) &&
                CanShape(glyphTypeface, shapingScript))
            {
                return true;
            }

            GlyphTypeface? coveringNearest = null;
            int coveringDistance = int.MaxValue;

            var keys = glyphTypefaces.Keys.ToArray();

            Array.Sort(keys);

            foreach (var candidateKey in keys)
            {
                if (!glyphTypefaces.TryGetValue(candidateKey, out var candidate) ||
                    candidate == null ||
                    candidate.IsLastResort != isLastResort)
                {
                    continue;
                }

                if (!candidate.CharacterToGlyphMap.ContainsGlyph(codepoint, allowSymbolAlias) ||
                    !CanShape(candidate, shapingScript))
                {
                    continue;
                }

                var distance = KeyDistance(candidateKey, key);

                if (distance < coveringDistance)
                {
                    coveringDistance = distance;
                    coveringNearest = candidate;
                }
            }

            glyphTypeface = coveringNearest;

            return glyphTypeface != null;
        }

        private protected static int KeyDistance(FontCollectionKey a, FontCollectionKey b)
        {
            var weightDelta = (int)a.Weight - (int)b.Weight;

            if (weightDelta < 0)
            {
                weightDelta = -weightDelta;
            }

            var stretchDelta = (int)a.Stretch - (int)b.Stretch;

            if (stretchDelta < 0)
            {
                stretchDelta = -stretchDelta;
            }

            var styleDelta = a.Style == b.Style ? 0 : 1;

            return weightDelta + stretchDelta * 100 + styleDelta * 10_000;
        }

        public virtual bool TryCreateSyntheticGlyphTypeface(
            GlyphTypeface glyphTypeface,
            FontStyle style,
            FontWeight weight,
            FontStretch stretch,
            [NotNullWhen(true)] out GlyphTypeface? syntheticGlyphTypeface)
        {
            syntheticGlyphTypeface = null;

            //Source family should be present in the cache.
            if (!_glyphTypefaceCache.TryGetValue(glyphTypeface.FamilyName, out var glyphTypefaces))
            {
                return false;
            }

            var key = new FontCollectionKey(style, weight, stretch);

            var currentKey = glyphTypeface.ToFontCollectionKey();
                
            if (currentKey.StyleEquals(key))
            {
                return false;
            }

            var fontSimulations = GetFontSimulations(style, weight, glyphTypeface.Style, glyphTypeface.Weight);

            if (fontSimulations == FontSimulations.None)
            {
                return false;
            }

            fontSimulations |= GetRetainedSimulations(glyphTypeface, style, weight);

            // A synthetic for this key may already be cached under the source family, reached
            // through another of its names or by another thread.
            if (glyphTypefaces.TryGetValue(key, out var cachedGlyphTypeface) &&
                cachedGlyphTypeface is not null &&
                cachedGlyphTypeface.FontSimulations == fontSimulations)
            {
                syntheticGlyphTypeface = cachedGlyphTypeface;

                return true;
            }

            // The variant is cached on the source and shares its font data, render typeface and
            // variation position, so every key that needs the same simulations gets one instance.
            syntheticGlyphTypeface = glyphTypeface.WithSimulations(fontSimulations);

            //Add the TypographicFamilyName to the cache
            if (!string.IsNullOrEmpty(glyphTypeface.TypographicFamilyName))
            {
                TryAddGlyphTypeface(glyphTypeface.TypographicFamilyName, key, syntheticGlyphTypeface);
            }

            foreach (var kvp in glyphTypeface.FamilyNames)
            {
                TryAddGlyphTypeface(kvp.Value, key, syntheticGlyphTypeface);
            }

            return true;
        }

        public IEnumerator<FontFamily> GetEnumerator()
        {
            EnsureFamilies();

            return ((IEnumerable<FontFamily>)_fontFamilies).GetEnumerator();
        }

        public virtual bool TryGetGlyphTypeface(string familyName, FontStyle style, FontWeight weight,
                    FontStretch stretch, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            EnsureFamilies();

            var typeface = new Typeface(familyName, style, weight, stretch).Normalize(out familyName);

            var key = typeface.ToFontCollectionKey();

            return TryGetGlyphTypeface(familyName, key, allowNearestMatch: true, out glyphTypeface);
        }

        public virtual bool TryGetFamilyTypefaces(string familyName, [NotNullWhen(true)] out IReadOnlyList<Typeface>? familyTypefaces)
        {
            familyTypefaces = null;

            if (TryGetFamilyFaces(familyName, out var glyphTypefaces))
            {
                // Take a snapshot of the entries to avoid issues with concurrent modifications
                var entries = glyphTypefaces.ToArray();

                var typefaces = new Typeface[entries.Length];

                for (var i = 0; i < entries.Length; i++)
                {
                    var key = entries[i].Key;

                    typefaces[i] = new Typeface(new FontFamily(Key + "#" + familyName), key.Style, key.Weight, key.Stretch);
                }

                familyTypefaces = typefaces;

                return true;
            }

            return false;
        }

        public bool TryGetNearestMatch(string familyName, FontStyle style, FontWeight weight, FontStretch stretch, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            EnsureFamilies();

            if (!TryGetFamilyFaces(familyName, out var glyphTypefaces))
            {
                glyphTypeface = null;

                return false;
            }

            var key = new FontCollectionKey { Style = style, Weight = weight, Stretch = stretch };

            return TryGetNearestMatch(glyphTypefaces, key, out glyphTypeface);
        }

        /// <summary>
        /// Attempts to add the specified <see cref="GlyphTypeface"/> to the font collection.
        /// </summary>
        /// <remarks>This method checks the <see cref="GlyphTypeface.FamilyName"/> and, if applicable,
        /// the typographic family name and other family names provided by the <see cref="GlyphTypeface"/> interface.
        /// If any of these names can be associated with the glyph typeface, the typeface is added to the collection.
        /// The method ensures that duplicate entries are not added.</remarks>
        /// <param name="glyphTypeface">The glyph typeface to add. Must not be <see langword="null"/> and must have a non-empty <see
        /// cref="GlyphTypeface.FamilyName"/>.</param>
        /// <returns><see langword="true"/> if the glyph typeface was successfully added to the collection; otherwise, <see
        /// langword="false"/>.</returns>
        public bool TryAddGlyphTypeface(GlyphTypeface glyphTypeface)
        {
            var key = glyphTypeface.ToFontCollectionKey();

            return TryAddGlyphTypeface(glyphTypeface, key);
        }

        /// <summary>
        /// Attempts to add the specified glyph typeface to the collection using the provided key.
        /// </summary>
        /// <remarks>The method adds the glyph typeface using both its typographic family name and all
        /// available family names. If the glyph typeface or its family name is invalid, the method returns false and
        /// does not add the typeface.</remarks>
        /// <param name="glyphTypeface">The glyph typeface to add. Cannot be null, and its FamilyName property must not be null or empty.</param>
        /// <param name="key">The key that identifies the font collection to which the glyph typeface will be added.</param>
        /// <returns>true if the glyph typeface was successfully added to the collection; otherwise, false.</returns>
        public bool TryAddGlyphTypeface(GlyphTypeface glyphTypeface, FontCollectionKey key)
        {
            if (glyphTypeface == null || string.IsNullOrEmpty(glyphTypeface.FamilyName))
            {
                return false;
            }

            var result = false;

            //Add the TypographicFamilyName to the cache
            if (!string.IsNullOrEmpty(glyphTypeface.TypographicFamilyName))
            {
                if (TryAddOwnFamilyName(glyphTypeface.TypographicFamilyName, key, glyphTypeface))
                {
                    result = true;
                }
            }

            // FamilyNames holds only the Windows-platform names, so a font that names its family on
            // another platform alone would otherwise not be found under its own family name.
            if (TryAddOwnFamilyName(glyphTypeface.FamilyName, key, glyphTypeface))
            {
                result = true;
            }

            foreach (var kvp in glyphTypeface.FamilyNames)
            {
                if (TryAddOwnFamilyName(kvp.Value, key, glyphTypeface))
                {
                    result = true;
                }
            }

            if (result && RegistersInstanceFamilies)
            {
                AddInstanceFamilies(glyphTypeface);
            }

            return result;
        }

        /// <summary>
        /// Adds <paramref name="glyphTypeface"/> under one of the family names it declares. A font
        /// declaring a family name owns that family, so an instance family STAT composed under the
        /// same name for another font is dropped with the faces it created, instead of mixing
        /// faces of two fonts in one family.
        /// </summary>
        private bool TryAddOwnFamilyName(string familyName, FontCollectionKey key, GlyphTypeface glyphTypeface)
        {
            if (!string.IsNullOrEmpty(familyName) && _instanceFamilies.TryRemove(familyName, out var family))
            {
                family.Remove(this);
            }

            return TryAddGlyphTypeface(familyName, key, glyphTypeface);
        }

        /// <summary>
        /// Whether registering a variable face also makes the families of its instances
        /// addressable. A collection whose platform enumerates those families itself opts out.
        /// </summary>
        internal virtual bool RegistersInstanceFamilies => true;

        /// <summary>
        /// Registers the instance families of an unsimulated default-instance variable face
        /// without creating their faces; <see cref="MaterializeInstanceFamily"/> does that on the
        /// first lookup of a family. A family name another font of the collection already
        /// declares stays that font's.
        /// </summary>
        private void AddInstanceFamilies(GlyphTypeface glyphTypeface)
        {
            if (glyphTypeface.FontSimulations != FontSimulations.None ||
                !glyphTypeface.VariationPosition.IsDefault ||
                glyphTypeface.VariationAxes.Count == 0)
            {
                return;
            }

            foreach (var candidate in GetInstanceFamilies(glyphTypeface))
            {
                if (!_instanceFamilies.ContainsKey(candidate.FamilyName) &&
                    _glyphTypefaceCache.ContainsKey(candidate.FamilyName))
                {
                    continue;
                }

                var family = _instanceFamilies.GetOrAdd(candidate.FamilyName, static name => new InstanceFamily(name));

                if (family.TryAdd(glyphTypeface, candidate.Position))
                {
                    AddFontFamily(new FontFamily(Key + "#" + family.Name));
                }
            }
        }

        /// <summary>
        /// Returns the families the instances of <paramref name="root"/> belong to under the STAT
        /// naming model, each with one position in it: the default instance when the family holds
        /// it, else a Regular position, else the first. The family sits at that position's optical
        /// size and custom axis values, and font matching reaches the rest of it along the weight,
        /// width and slope axes. The families come from the fvar named instances and from the
        /// values STAT names on the other axes, which may have no named instance (Inter Variable's
        /// "Display" optical size). Families named like <paramref name="root"/> itself are left
        /// out: the root already represents them.
        /// </summary>
        internal static List<(string FamilyName, NormalizedVariationPosition Position)> GetInstanceFamilies(
            GlyphTypeface root)
        {
            var result = new List<(string FamilyName, NormalizedVariationPosition Position)>();
            var ranks = new List<int>();
            var indices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var names = new List<string>(1);
            var instances = root.NamedInstances;

            for (var i = 0; i < instances.Count; i++)
            {
                Add(instances[i].Coordinates, root.CreateNormalizedPosition(null, instances[i].Index));
            }

            foreach (var coordinates in VariableFontNaming.GetFamilyPositions(root.StatTable, root.VariationAxes))
            {
                var settings = new List<FontVariation>(coordinates.Count);

                foreach (var coordinate in coordinates)
                {
                    settings.Add(new FontVariation(coordinate.Key, coordinate.Value));
                }

                Add(coordinates, root.CreateNormalizedPosition(new FontVariationSettings(settings)));
            }

            return result;

            void Add(IReadOnlyDictionary<OpenTypeTag, float> coordinates, NormalizedVariationPosition position)
            {
                names.Clear();
                root.GetInstanceFamilyNames(coordinates, names);

                if (names.Count == 0)
                {
                    return;
                }

                var rank = position.IsDefault ? 2 : root.GetProjectedKey(position).StyleEquals(s_regularKey) ? 1 : 0;

                foreach (var name in names)
                {
                    if (IsOwnFamilyName(root, name))
                    {
                        continue;
                    }

                    if (!indices.TryGetValue(name, out var index))
                    {
                        indices.Add(name, result.Count);
                        result.Add((name, position));
                        ranks.Add(rank);
                    }
                    else if (rank > ranks[index])
                    {
                        result[index] = (result[index].FamilyName, position);
                        ranks[index] = rank;
                    }
                }
            }

            static bool IsOwnFamilyName(GlyphTypeface root, string name)
            {
                if (string.Equals(name, root.TypographicFamilyName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, root.FamilyName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                foreach (var familyName in root.FamilyNames.Values)
                {
                    if (string.Equals(name, familyName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        /// <summary>
        /// Returns the faces representing the instance family <paramref name="familyName"/>, one
        /// per variable face that has instances in it, creating and registering them under the
        /// family on first use.
        /// </summary>
        internal bool TryGetInstanceFamilyFaces(string familyName,
            [NotNullWhen(true)] out IReadOnlyList<GlyphTypeface>? faces)
        {
            if (!_instanceFamilies.TryGetValue(familyName, out var family))
            {
                faces = null;
                return false;
            }

            faces = family.Materialize(this);
            return faces.Count > 0;
        }

        private void MaterializeInstanceFamily(string familyName)
        {
            // TryGetValue takes no lock; IsEmpty takes all of them when the dictionary is empty,
            // which it is for every lookup in a collection without instance families.
            if (_instanceFamilies.TryGetValue(familyName, out var family) &&
                family.HasPending)
            {
                family.Materialize(this);
            }
        }

        private bool TryGetFamilyFaces(string familyName,
            [NotNullWhen(true)] out ConcurrentDictionary<FontCollectionKey, GlyphTypeface?>? glyphTypefaces)
        {
            MaterializeInstanceFamily(familyName);

            return _glyphTypefaceCache.TryGetValue(familyName, out glyphTypefaces);
        }

        /// <summary>
        /// The variable faces with instances in one STAT-derived family, each at the
        /// position its family sits at.
        /// </summary>
        private sealed class InstanceFamily
        {
            private readonly List<(GlyphTypeface Root, NormalizedVariationPosition Position)> _members = new(1);
            private readonly List<GlyphTypeface> _faces = new(1);
            private int _materializedCount;
            private bool _isRemoved;
            private volatile bool _hasPending;

            public InstanceFamily(string name) => Name = name;

            public string Name { get; }

            public bool HasPending => _hasPending;

            public bool TryAdd(GlyphTypeface root, NormalizedVariationPosition position)
            {
                lock (_members)
                {
                    if (_isRemoved)
                    {
                        return false;
                    }

                    foreach (var member in _members)
                    {
                        if (ReferenceEquals(member.Root, root))
                        {
                            return false;
                        }
                    }

                    _members.Add((root, position));
                    _hasPending = true;

                    return true;
                }
            }

            /// <summary>
            /// Creates the faces of members added since the last call and registers them under
            /// the family. The lock is held until they are registered, so a lookup that finds
            /// nothing pending also finds them in the family's cache. Returns every face the
            /// family has created.
            /// </summary>
            public IReadOnlyList<GlyphTypeface> Materialize(FontCollectionBase collection)
            {
                lock (_members)
                {
                    if (_isRemoved)
                    {
                        return Array.Empty<GlyphTypeface>();
                    }

                    for (; _materializedCount < _members.Count; _materializedCount++)
                    {
                        var (root, position) = _members[_materializedCount];
                        GlyphTypeface face;

                        try
                        {
                            face = root.WithVariation(position);
                        }
                        catch (ObjectDisposedException)
                        {
                            // A variable face disposed by its owner has released the resources
                            // a clone would share; the family gets no face from it.
                            continue;
                        }

                        collection.TryAddGlyphTypeface(Name, face.ToFontCollectionKey(), face);
                        _faces.Add(face);
                    }

                    _hasPending = false;

                    return _faces.ToArray();
                }
            }

            /// <summary>
            /// Stops the family from creating faces and removes those registered under its name.
            /// That cache entry holds only faces of the members (created here, or found for them
            /// by font matching), because a family name another font declares never becomes an
            /// instance family. The faces stay owned by their variable faces, which dispose them.
            /// </summary>
            public void Remove(FontCollectionBase collection)
            {
                lock (_members)
                {
                    Close();

                    if (collection._glyphTypefaceCache.TryGetValue(Name, out var glyphTypefaces))
                    {
                        glyphTypefaces.Clear();
                    }
                }
            }

            /// <summary>
            /// Stops the family from creating faces, leaving those it registered in place.
            /// </summary>
            public void Close()
            {
                lock (_members)
                {
                    _isRemoved = true;
                    _hasPending = false;
                }
            }
        }

        /// <summary>
        /// Attempts to add a glyph typeface from the specified font stream.
        /// </summary>
        /// <remarks>The method first attempts to create a glyph typeface from the provided font stream.
        /// If successful, it adds the created glyph typeface to the collection.</remarks>
        /// <param name="stream">The font stream containing the font data. The stream must be readable and positioned at the beginning of the
        /// font data.</param>
        /// <param name="glyphTypeface">When this method returns, contains the created <see cref="GlyphTypeface"/> instance if the operation
        /// succeeds; otherwise, <see langword="null"/>.</param>
        /// <returns><see langword="true"/> if the glyph typeface was successfully created and added; otherwise, <see
        /// langword="false"/>.</returns>
        public bool TryAddGlyphTypeface(Stream stream, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            glyphTypeface = null;

            if (!SfntFace.TryLoad(stream, out var face))
            {
                return false;
            }

            glyphTypeface = GlyphTypeface.TryCreate(face);

            if (glyphTypeface is null)
            {
                face.Dispose();

                return false;
            }

            return TryAddGlyphTypeface(glyphTypeface);
        }

        /// <summary>
        /// Attempts to add a font source to the font collection.
        /// </summary>
        /// <remarks>This method processes the specified font source and attempts to load all available
        /// fonts from it.  Fonts are added to the collection based on their family name and typographic family name (if
        /// available). If the <paramref name="source"/> is <see langword="null"/>, the method returns <see
        /// langword="false"/>.</remarks>
        /// <param name="source">The URI of the font source to add. This can be a file path, a resource URI, or another valid font source
        /// URI.</param>
        /// <returns><see langword="true"/> if at least one font from the specified source was successfully added to the font
        /// collection;  otherwise, <see langword="false"/>.</returns>
        public bool TryAddFontSource(Uri source)
        {
            if (source is null)
            {
                return false;
            }

            var result = false;

            switch (source.Scheme)
            {
                case "avares":
                case "resm":
                    {
                        var assetLoader = AvaloniaLocator.Current.GetRequiredService<IAssetLoader>();

                        var fontAssets = FontFamilyLoader.LoadFontAssets(source);

                        foreach (var fontAsset in fontAssets)
                        {
                            IReadOnlyList<SfntFace> faces;

                            using (var stream = assetLoader.Open(fontAsset))
                            {
                                faces = SfntFace.LoadFaces(stream);
                            }

                            foreach (var face in faces)
                            {
                                if (GlyphTypeface.TryCreate(face) is not { } glyphTypeface)
                                {
                                    face.Dispose();

                                    continue;
                                }

                                if (TryAddGlyphTypeface(glyphTypeface))
                                {
                                    result = true;
                                }
                            }
                        }

                        break;
                    }
                case "file":
                    {
                        // If the path is a file, load the font file directly
                        if (FontFamilyLoader.IsFontSource(source))
                        {
                            if (!File.Exists(source.LocalPath))
                            {
                                return false;
                            }

                            if (TryAddFontFile(source.LocalPath))
                            {
                                result = true;
                            }
                        }
                        // If the path is a directory, load all font files from that directory
                        else
                        {
                            if (!Directory.Exists(source.LocalPath))
                            {
                                return false;
                            }

                            foreach (var file in Directory.EnumerateFiles(source.LocalPath))
                            {
                                if (FontFamilyLoader.IsFontFile(file) && TryAddFontFile(file))
                                {
                                    result = true;
                                }
                            }
                        }

                        break;
                    }
                default:
                    //Unsupported scheme
                    return false;
            }

            return result;
        }

        /// <summary>
        /// Attempts to load every face of the specified font file (memory-mapped where the
        /// platform supports it) and add them to the collection.
        /// </summary>
        /// <param name="path">The path of the font file.</param>
        /// <returns><see langword="true"/> if at least one face was loaded and added; otherwise, <see langword="false"/>.</returns>
        private bool TryAddFontFile(string path)
        {
            var result = false;

            foreach (var face in SfntFace.LoadFaces(path))
            {
                if (GlyphTypeface.TryCreate(face) is not { } glyphTypeface)
                {
                    face.Dispose();

                    continue;
                }

                if (TryAddGlyphTypeface(glyphTypeface))
                {
                    result = true;
                }
            }

            return result;
        }

        /// <summary>
        /// Inserts the specified font family into the internal collection, maintaining the collection in sorted order
        /// by font family name.
        /// </summary>
        /// <remarks>If a font family with the same name already exists in the collection, the new
        /// instance will be inserted alongside it. The collection remains sorted after insertion.</remarks>
        /// <param name="fontFamily">The font family to add to the collection. Cannot be null.</param>
        protected void AddFontFamily(FontFamily fontFamily)
        {
            if (fontFamily == null)
            {
                throw new ArgumentNullException(nameof(fontFamily));
            }

            lock (_fontFamiliesLock)
            {
                var current = _fontFamilies;
                int index = Array.BinarySearch(current, fontFamily, FontFamilyNameComparer);

                // If an existing family with the same name is present, do nothing
                if (index >= 0)
                {
                    // BinarySearch found an equal entry, so avoid
                    // allocating a new array and inserting a duplicate.
                    return;
                }

                index = ~index;

                var copy = new FontFamily[current.Length + 1];

                if (index > 0)
                {
                    Array.Copy(current, 0, copy, 0, index);
                }

                copy[index] = fontFamily;

                if (index < current.Length)
                {
                    Array.Copy(current, index, copy, index + 1, current.Length - index);
                }

                // Publish new array for readers
                _fontFamilies = copy;
            }
        }

        /// <summary>
        /// Attempts to retrieve a glyph typeface that matches the specified font family name and font collection key.
        /// </summary>
        /// <remarks>This method performs a binary search to locate font families with names that match
        /// the specified <paramref name="familyName"/>. If multiple matches are found, the method iterates over them to
        /// find the best match based on the provided <paramref name="key"/>.</remarks>
        /// <param name="familyName">The name of the font family to search for. This parameter is case-insensitive.</param>
        /// <param name="key">The key representing the desired font collection attributes.</param>
        /// <param name="allowNearestMatch">Whether to allow a nearest match (as opposed to only an exact match).</param>
        /// <param name="glyphTypeface">When this method returns, contains the matching <see cref="GlyphTypeface"/> if a match is found; otherwise,
        /// <see langword="null"/>.</param>
        /// <returns><see langword="true"/> if a matching glyph typeface is found; otherwise, <see langword="false"/>.</returns>
        protected bool TryGetGlyphTypeface(
            string familyName,
            FontCollectionKey key,
            bool allowNearestMatch,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            glyphTypeface = null;

            if (TryGetFamilyFaces(familyName, out var glyphTypefaces))
            {
                if (TryGetMatch(glyphTypefaces, key, allowNearestMatch, out glyphTypeface, out var matchKind))
                {
                    var matchedKey = glyphTypeface.ToFontCollectionKey();

                    if (matchKind == MatchKind.VariedFace)
                    {
                        // Register the varied face under the requested key so the next request is
                        // an exact hit instead of another pass over the family's variation space.
                        TryAddGlyphTypeface(familyName, key, glyphTypeface);
                    }
                    else if (matchKind == MatchKind.Nearest && !matchedKey.StyleEquals(key))
                    {
                        if (TryCreateSyntheticGlyphTypeface(glyphTypeface, key.Style, key.Weight, key.Stretch, out var syntheticGlyphTypeface))
                        {
                            glyphTypeface = syntheticGlyphTypeface;
                        }

                        // TryCreateSyntheticGlyphTypeface registers the synthetic only under the
                        // source font's own family names, so a request arriving through a different
                        // name would otherwise miss the cache and re-synthesise on every call.
                        TryAddGlyphTypeface(familyName, key, glyphTypeface);
                    }

                    return true;
                }
            }

            // Binary search for the first possible prefix match using the snapshot array
            var snapshot = _fontFamilies;
            int left = 0;
            int right = snapshot.Length - 1;
            int firstMatch = -1;

            while (left <= right)
            {
                int mid = (left + right) / 2;

                var compare = string.Compare(snapshot[mid].Name, familyName, StringComparison.OrdinalIgnoreCase);

                // If the current name is lexicographically less than the search name, move right
                if (compare < 0)
                {
                    left = mid + 1;
                }
                else if (compare == 0)
                {
                    // Exact match found in snapshot. Use the exact family name for lookup
                    if (TryGetFamilyFaces(snapshot[mid].Name, out var exactGlyphTypefaces) &&
                        TryGetMatch(exactGlyphTypefaces, key, allowNearestMatch, out glyphTypeface, out var exactMatchKind))
                    {
                        if (exactMatchKind == MatchKind.VariedFace)
                        {
                            TryAddGlyphTypeface(snapshot[mid].Name, key, glyphTypeface);
                        }

                        return true;
                    }

                    // Exact family present but no matching typeface found.
                    return false;
                }
                else
                {
                    // Only check for prefix when snapshot[mid].Name is > familyName. This
                    // avoids the more expensive StartsWith call for names that are definitely
                    // ordered before the search term.
                    if (snapshot[mid].Name.StartsWith(familyName, StringComparison.OrdinalIgnoreCase))
                    {
                        firstMatch = mid;
                        right = mid - 1; // Continue searching to the left for the first match
                    }
                    else
                    {
                        right = mid - 1;
                    }
                }
            }

            if (firstMatch != -1)
            {
                // Iterate over all consecutive prefix matches
                for (int i = firstMatch; i < snapshot.Length; i++)
                {
                    var fontFamily = snapshot[i];

                    if (!fontFamily.Name.StartsWith(familyName, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    if (TryGetFamilyFaces(fontFamily.Name, out glyphTypefaces) &&
                        TryGetMatch(glyphTypefaces, key, allowNearestMatch, out glyphTypeface, out var prefixMatchKind))
                    {
                        // Registered like the direct lookup does, so the next request through this
                        // name is an exact hit instead of another pass over the variation space.
                        if (prefixMatchKind == MatchKind.VariedFace)
                        {
                            TryAddGlyphTypeface(fontFamily.Name, key, glyphTypeface);
                        }

                        return true;
                    }
                }
            }

            return false;
        }

        private bool TryGetMatch(
            IDictionary<FontCollectionKey, GlyphTypeface?> glyphTypefaces,
            FontCollectionKey key,
            bool allowNearestMatch,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface,
            out MatchKind matchKind)
        {
            if (glyphTypefaces.TryGetValue(key, out glyphTypeface) && glyphTypeface is not null)
            {
                matchKind = MatchKind.Exact;
                return true;
            }

            if (allowNearestMatch)
            {
                // A variable face can reach the requested weight, width or style along its axes,
                // which beats both a nearest static face and a simulation.
                var variableFaces = GetVariableFaces(glyphTypefaces);

                if (variableFaces is not null)
                {
                    if (TryGetVariedMatch(variableFaces, key, out glyphTypeface))
                    {
                        matchKind = MatchKind.VariedFace;
                        return true;
                    }

                    if (TryGetNearestMatch(CreateVariedCandidates(glyphTypefaces, variableFaces, key), key,
                            out glyphTypeface))
                    {
                        matchKind = MatchKind.Nearest;
                        return true;
                    }
                }
                else if (TryGetNearestMatch(glyphTypefaces, key, out glyphTypeface))
                {
                    matchKind = MatchKind.Nearest;
                    return true;
                }
            }

            matchKind = MatchKind.Exact;
            return false;
        }

        private enum MatchKind
        {
            /// <summary>The face is registered under the requested key.</summary>
            Exact,

            /// <summary>A variable face moved along its axes to match the requested key exactly.</summary>
            VariedFace,

            /// <summary>The closest available face; it may need simulation to close the gap.</summary>
            Nearest
        }

        /// <summary>
        /// Returns the unsimulated variable faces registered for a family, or <c>null</c> when the
        /// family has none. A default-instance face represents its whole design space. A varied
        /// clone counts only when the family does not hold its default instance: the family then
        /// sits at that clone's position (an optical-size or other named-instance family), and
        /// matching starts from there. Simulated faces are skipped: axis positions are always taken
        /// from the unsimulated design.
        /// </summary>
        private List<VariableFace>? GetVariableFaces(IDictionary<FontCollectionKey, GlyphTypeface?> glyphTypefaces)
        {
            List<VariableFace>? result = null;
            List<GlyphTypeface>? clones = null;

            foreach (var candidate in glyphTypefaces.Values)
            {
                if (candidate is null ||
                    candidate.VariationAxes.Count == 0 ||
                    candidate.FontSimulations != FontSimulations.None)
                {
                    continue;
                }

                if (!candidate.VariationPosition.IsDefault)
                {
                    (clones ??= new List<GlyphTypeface>(1)).Add(candidate);
                    continue;
                }

                AddFace(candidate);
            }

            if (clones is not null)
            {
                foreach (var clone in clones)
                {
                    // WithVariation(default) returns the clone's source. The clones of one source
                    // registered for a family were resolved from the same face and share its
                    // non-style axes, so one of them is enough.
                    if (!HasSource(clone.WithVariation(default)))
                    {
                        AddFace(clone);
                    }
                }
            }

            return result;

            void AddFace(GlyphTypeface candidate)
            {
                var face = _variableFaces.GetValue(candidate, static gt => new VariableFace(gt));

                result ??= new List<VariableFace>(1);

                if (!result.Contains(face))
                {
                    result.Add(face);
                }
            }

            bool HasSource(GlyphTypeface source)
            {
                if (result is not null)
                {
                    foreach (var face in result)
                    {
                        if (ReferenceEquals(face.Typeface.WithVariation(default), source))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }
        }

        /// <summary>
        /// Finds a varied face that matches <paramref name="key"/> exactly: a named instance
        /// first, then a position built from the axis values.
        /// </summary>
        private static bool TryGetVariedMatch(
            List<VariableFace> variableFaces,
            FontCollectionKey key,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            foreach (var face in variableFaces)
            {
                foreach (var instance in face.Instances)
                {
                    if (instance.Key == key)
                    {
                        glyphTypeface = face.Typeface.WithVariation(instance.Position);
                        return true;
                    }
                }
            }

            foreach (var face in variableFaces)
            {
                if (face.TryCreateAxisPosition(key, out var position))
                {
                    glyphTypeface = face.Typeface.WithVariation(position);
                    return true;
                }
            }

            glyphTypeface = null;
            return false;
        }

        /// <summary>
        /// Gets the position at which the variable <paramref name="face"/> draws
        /// <paramref name="key"/>: the named instance that projects to the key, else the axis
        /// position closest to it. Axes the key does not describe (optical size, custom axes)
        /// stay at the face's own position, and only named instances at that position count.
        /// </summary>
        private protected NormalizedVariationPosition GetStylePosition(GlyphTypeface face, FontCollectionKey key)
        {
            var variableFace = _variableFaces.GetValue(face, static gt => new VariableFace(gt));

            key = new FontCollectionKey(key.Style, key.Weight, key.Stretch);

            foreach (var instance in variableFace.Instances)
            {
                if (instance.Key == key)
                {
                    return instance.Position;
                }
            }

            variableFace.TryCreateAxisPosition(key, out var position);

            return position;
        }

        /// <summary>
        /// Builds the candidate set for a nearest match: the family's registered faces plus, for
        /// every variable face, its named instances and the position closest to
        /// <paramref name="key"/> its axis ranges allow. Variation candidates are keyed by the
        /// Weight / Style / Stretch they report, so the regular fallback search finds them.
        /// </summary>
        private static Dictionary<FontCollectionKey, GlyphTypeface?> CreateVariedCandidates(
            IDictionary<FontCollectionKey, GlyphTypeface?> glyphTypefaces,
            List<VariableFace> variableFaces,
            FontCollectionKey key)
        {
            var candidates = new Dictionary<FontCollectionKey, GlyphTypeface?>(glyphTypefaces);
            var closestFaces = new List<GlyphTypeface>(variableFaces.Count);

            foreach (var face in variableFaces)
            {
                face.TryCreateAxisPosition(key, out var closest);

                var closestFace = face.Typeface.WithVariation(closest);
                closestFaces.Add(closestFace);
                AddCandidate(closestFace);

                foreach (var instance in face.Instances)
                {
                    if (!candidates.ContainsKey(instance.Key))
                    {
                        candidates.Add(instance.Key, face.Typeface.WithVariation(instance.Position));
                    }
                }
            }

            // The weight fallback probes the requested weight in steps of 50, so it misses an axis
            // end off that grid (wght 900 for a request of 975) and ends on an arbitrary face. When
            // no candidate is further towards the request than the clamped position, that position
            // is the nearest weight, so it is also keyed at the requested weight.
            foreach (var closestFace in closestFaces)
            {
                if (closestFace.Weight != key.Weight && !HasWeightBeyond(closestFace.Weight))
                {
                    var aliasKey = new FontCollectionKey(closestFace.Style, key.Weight, closestFace.Stretch);

                    if (!candidates.ContainsKey(aliasKey))
                    {
                        candidates.Add(aliasKey, closestFace);
                    }
                }
            }

            return candidates;

            bool HasWeightBeyond(FontWeight weight)
            {
                foreach (var candidateKey in candidates.Keys)
                {
                    if (key.Weight > weight ? candidateKey.Weight > weight : candidateKey.Weight < weight)
                    {
                        return true;
                    }
                }

                return false;
            }

            void AddCandidate(GlyphTypeface candidate)
            {
                var candidateKey = new FontCollectionKey(candidate.Style, candidate.Weight, candidate.Stretch);

                if (!candidates.ContainsKey(candidateKey))
                {
                    candidates.Add(candidateKey, candidate);
                }
            }
        }

        /// <summary>
        /// The font matching view of a variable face: its named instances keyed by the
        /// Weight / Style / Stretch they project to, and the ranges of the axes that map onto
        /// those properties. Built once per face. The face may be a varied clone; the axes a style
        /// key does not describe (optical size and custom axes) then stay at the clone's position.
        /// </summary>
        private sealed class VariableFace
        {
            // The oblique angle CSS uses when font-style: oblique names none.
            private const float DefaultObliqueAngle = 14f;

            private readonly FontVariationAxis? _weight;
            private readonly FontVariationAxis? _width;
            private readonly FontVariationAxis? _italic;
            private readonly FontVariationAxis? _slant;
            private readonly float _normalWidth = 100f;

            public VariableFace(GlyphTypeface typeface)
            {
                Typeface = typeface;

                foreach (var axis in typeface.VariationAxes)
                {
                    if (axis.Tag == FvarAxisTags.Weight)
                    {
                        // Only the named instances say which weights an axis in multiples of normal has.
                        if (!GlyphTypeface.IsInMultiplesOfNormal(axis))
                        {
                            _weight = axis;
                        }
                    }
                    else if (axis.Tag == FvarAxisTags.Width)
                    {
                        _width = axis;
                        _normalWidth = GlyphTypeface.IsInMultiplesOfNormal(axis) ? 1f : 100f;
                    }
                    else if (axis.Tag == FvarAxisTags.Italic)
                    {
                        _italic = axis;
                    }
                    else if (axis.Tag == FvarAxisTags.Slant)
                    {
                        _slant = axis;
                    }
                }

                var namedInstances = typeface.NamedInstances;
                var instances = new List<(FontCollectionKey, NormalizedVariationPosition)>(namedInstances.Count);

                for (var i = 0; i < namedInstances.Count; i++)
                {
                    var position = typeface.CreateNormalizedPosition(null, namedInstances[i].Index);

                    // An instance at another optical size (or other non-style axis value) is a
                    // different design, not this face at another weight, width or style.
                    if (IsAtFacePosition(typeface, position))
                    {
                        instances.Add((typeface.GetProjectedKey(position), position));
                    }
                }

                Instances = instances.ToArray();
            }

            public GlyphTypeface Typeface { get; }

            public (FontCollectionKey Key, NormalizedVariationPosition Position)[] Instances { get; }

            /// <summary>
            /// Builds the position that brings the face closest to <paramref name="key"/>, each
            /// axis clamped to its range.
            /// </summary>
            /// <returns>
            /// <c>true</c> when the position matches the key exactly; <c>false</c> when an axis
            /// range or a missing axis leaves a gap.
            /// </returns>
            public bool TryCreateAxisPosition(FontCollectionKey key, out NormalizedVariationPosition position)
            {
                var settings = new List<FontVariation>(3);
                var isExact = true;

                if (_weight is { } weightAxis)
                {
                    var weight = Clamp((int)key.Weight, weightAxis);

                    settings.Add(new FontVariation(weightAxis.Tag, weight));
                    isExact &= weight == (int)key.Weight;
                }
                else
                {
                    isExact &= Typeface.Weight == key.Weight;
                }

                if (_width is { } widthAxis)
                {
                    var width = Clamp(GlyphTypeface.GetWidthPercentage(key.Stretch) / 100f * _normalWidth, widthAxis);

                    settings.Add(new FontVariation(widthAxis.Tag, width));
                    isExact &= GlyphTypeface.GetFontStretch(width / _normalWidth * 100f) == key.Stretch;
                }
                else
                {
                    isExact &= Typeface.Stretch == key.Stretch;
                }

                isExact &= AddStyle(key.Style, settings);

                // Start from the face's own position so the axes the key does not describe keep
                // their values; the settings replace only the style axes.
                position = Typeface.CreateNormalizedPosition(
                    new FontVariationSettings(settings), Typeface.VariationPosition);

                return isExact;
            }

            private static bool IsAtFacePosition(GlyphTypeface typeface, NormalizedVariationPosition position)
            {
                foreach (var axis in typeface.VariationAxes)
                {
                    if (IsStyleAxis(axis.Tag))
                    {
                        continue;
                    }

                    if (position.GetCoordinateOrDefault(axis.Tag) !=
                        typeface.VariationPosition.GetCoordinateOrDefault(axis.Tag))
                    {
                        return false;
                    }
                }

                return true;
            }

            private static bool IsStyleAxis(OpenTypeTag tag)
                => tag == FvarAxisTags.Weight || tag == FvarAxisTags.Width ||
                   tag == FvarAxisTags.Italic || tag == FvarAxisTags.Slant;

            private bool AddStyle(FontStyle style, List<FontVariation> settings)
            {
                if (style == FontStyle.Normal)
                {
                    if (_italic is null && _slant is null)
                    {
                        return Typeface.Style == FontStyle.Normal;
                    }

                    // An axis range may exclude upright, so exactness follows the clamped values
                    // with the thresholds the projected Style uses.
                    var isUpright = true;

                    if (_italic is { } uprightItalic)
                    {
                        var ital = Clamp(0f, uprightItalic);

                        settings.Add(new FontVariation(uprightItalic.Tag, ital));
                        isUpright &= ital < 0.5f;
                    }

                    if (_slant is { } uprightSlant)
                    {
                        var slnt = Clamp(0f, uprightSlant);

                        settings.Add(new FontVariation(uprightSlant.Tag, slnt));
                        isUpright &= slnt >= 0f;
                    }

                    return isUpright;
                }

                if (Typeface.Style == style)
                {
                    return true;
                }

                // Italic prefers the italic axis and Oblique the slant axis, but either may stand
                // in for the other, the way CSS falls back between the two styles.
                return style == FontStyle.Italic
                    ? TryAddItalic(settings) || TryAddSlant(settings)
                    : TryAddSlant(settings) || TryAddItalic(settings);
            }

            private bool TryAddItalic(List<FontVariation> settings)
            {
                if (_italic is not { } axis || axis.MaximumValue < 0.5f)
                {
                    return false;
                }

                settings.Add(new FontVariation(axis.Tag, Clamp(1f, axis)));
                return true;
            }

            private bool TryAddSlant(List<FontVariation> settings)
            {
                if (_slant is not { } axis || axis.MinimumValue >= 0f)
                {
                    return false;
                }

                // slnt is counter-clockwise, so a forward slant is a negative angle.
                settings.Add(new FontVariation(axis.Tag, Clamp(-DefaultObliqueAngle, axis)));
                return true;
            }

            private static float Clamp(float value, FontVariationAxis axis)
                => Math.Min(Math.Max(value, axis.MinimumValue), axis.MaximumValue);

            private static int Clamp(int value, FontVariationAxis axis)
                => (int)MathF.Round(Clamp((float)value, axis));
        }

        /// <summary>
        /// Attempts to retrieve the nearest matching <see cref="GlyphTypeface"/> for the specified font key from the
        /// provided collection of glyph typefaces.
        /// </summary>
        /// <remarks>This method attempts to find the best match for the specified font key by considering
        /// various fallback strategies, such as normalizing the font style, stretch, and weight.
        /// If no suitable match is found, the method will return the first available non-null <see cref="GlyphTypeface"/> from the
        /// collection, if any.</remarks>
        /// <param name="glyphTypefaces">A collection of glyph typefaces, indexed by <see cref="FontCollectionKey"/>.</param>
        /// <param name="key">The <see cref="FontCollectionKey"/> representing the desired font attributes.</param>
        /// <param name="glyphTypeface">When this method returns, contains the <see cref="GlyphTypeface"/> that most closely matches the specified
        /// key, if a match is found; otherwise, <see langword="null"/>.</param>
        /// <returns><see langword="true"/> if a matching <see cref="GlyphTypeface"/> is found; otherwise, <see
        /// langword="false"/>.</returns>
        protected bool TryGetNearestMatch(IDictionary<FontCollectionKey, GlyphTypeface?> glyphTypefaces,
            FontCollectionKey key, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            return TryGetNearestMatchCore(glyphTypefaces, key, isLastResort: false, out glyphTypeface)
                || TryGetNearestMatchCore(glyphTypefaces, key, isLastResort: true, out glyphTypeface);
        }

        private static bool TryGetNearestMatchCore(
            IDictionary<FontCollectionKey, GlyphTypeface?> glyphTypefaces,
            FontCollectionKey key,
            bool isLastResort,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            if (glyphTypefaces.TryGetValue(key, out glyphTypeface) &&
                glyphTypeface != null &&
                glyphTypeface.IsLastResort == isLastResort)
            {
                return true;
            }

            if (key.Style != FontStyle.Normal)
            {
                key = key with { Style = FontStyle.Normal };
            }

            if (key.Stretch != FontStretch.Normal)
            {
                if (TryFindStretchFallback(glyphTypefaces, key, isLastResort, out glyphTypeface))
                {
                    return true;
                }

                if (key.Weight != FontWeight.Normal)
                {
                    if (TryFindStretchFallback(glyphTypefaces, key with { Weight = FontWeight.Normal }, isLastResort, out glyphTypeface))
                    {
                        return true;
                    }
                }

                key = key with { Stretch = FontStretch.Normal };
            }

            if (TryFindWeightFallback(glyphTypefaces, key, isLastResort, out glyphTypeface))
            {
                return true;
            }

            if (TryFindStretchFallback(glyphTypefaces, key, isLastResort, out glyphTypeface))
            {
                return true;
            }

            //Take the first glyph typeface we can find.
            foreach (var typeface in glyphTypefaces.Values)
            {
                if (typeface != null && isLastResort == typeface.IsLastResort)
                {
                    glyphTypeface = typeface;

                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Attempts to add a glyph typeface to the cache for the specified font family and key.
        /// </summary>
        /// <remarks>If the specified font family does not exist in the cache, it is added along with the
        /// glyph typeface. The method ensures that the font family is inserted in a sorted order within the internal
        /// collection.</remarks>
        /// <param name="familyName">The name of the font family to which the glyph typeface belongs. Cannot be null or empty.</param>
        /// <param name="key">The key associated with the glyph typeface in the cache.</param>
        /// <param name="glyphTypeface">The glyph typeface to add to the cache. Can be null.</param>
        /// <returns><see langword="true"/> if the glyph typeface was successfully added to the cache; otherwise, <see
        /// langword="false"/>.</returns>
        protected bool TryAddGlyphTypeface(string familyName, FontCollectionKey key, GlyphTypeface? glyphTypeface)
        {
            if (string.IsNullOrEmpty(familyName))
            {
                return false;
            }

            // Check if the family already exists
            if (_glyphTypefaceCache.TryGetValue(familyName, out var glyphTypefaces))
            {
                if (glyphTypefaces.TryGetValue(key, out var existing))
                {
                    if (ReferenceEquals(existing, glyphTypeface) || (existing is null && glyphTypeface is null))
                    {
                        return true;
                    }

                    return existing is null && TryReplaceMiss(glyphTypefaces);
                }

                return TryAddAndPublish(glyphTypefaces);
            }

            // Family doesn't exist yet. Create a new dictionary instance and try to install it.
            var dict = _glyphTypefaceCache.GetOrAdd(familyName,
                new ConcurrentDictionary<FontCollectionKey, GlyphTypeface?>());

            // Add or compare the glyphTypeface in the resulting dictionary.
            if (dict.TryGetValue(key, out var existingAfter))
            {
                if (ReferenceEquals(existingAfter, glyphTypeface) || (existingAfter is null && glyphTypeface is null))
                {
                    return true;
                }

                return existingAfter is null && TryReplaceMiss(dict);
            }

            return TryAddAndPublish(dict);

            // A typeface found after a cached miss for its key (the provider answered another
            // style with this face) takes the miss's place, or the key would stay unresolvable.
            bool TryReplaceMiss(ConcurrentDictionary<FontCollectionKey, GlyphTypeface?> typefaces)
            {
                if (!typefaces.TryUpdate(key, glyphTypeface, null))
                {
                    return false;
                }

                AddFontFamily(new FontFamily(Key + "#" + familyName));

                return true;
            }

            // A family is listed with its first typeface. Cached misses (null entries) are never
            // listed: a listed family that does not resolve fails wherever it is bound.
            bool TryAddAndPublish(ConcurrentDictionary<FontCollectionKey, GlyphTypeface?> typefaces)
            {
                if (!typefaces.TryAdd(key, glyphTypeface))
                {
                    return false;
                }

                if (glyphTypeface != null)
                {
                    AddFontFamily(new FontFamily(Key + "#" + familyName));
                }

                return true;
            }
        }

        /// <summary>
        /// Attempts to locate a fallback glyph typeface with a similar font stretch to the specified key within the
        /// provided collection.
        /// </summary>
        /// <remarks>The search prioritizes font stretches closest to the requested value, expanding
        /// outward until a match is found or all options are exhausted.</remarks>
        /// <param name="glyphTypefaces">A dictionary mapping font collection keys to their corresponding glyph typefaces. Used as the source for
        /// searching fallback typefaces.</param>
        /// <param name="key">The font collection key specifying the desired font stretch and other font attributes to match.</param>
        /// <param name="isLastResort">Whether to match last resort fonts.</param>
        /// <param name="glyphTypeface">When this method returns, contains the found glyph typeface with a similar stretch if one exists; otherwise,
        /// null.</param>
        /// <returns>true if a suitable fallback glyph typeface is found; otherwise, false.</returns>
        private static bool TryFindStretchFallback(
           IDictionary<FontCollectionKey, GlyphTypeface?> glyphTypefaces,
           FontCollectionKey key,
           bool isLastResort,
           [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            glyphTypeface = null;

            var stretch = (int)key.Stretch;

            if (stretch < 5)
            {
                for (var i = 0; stretch + i < 9; i++)
                {
                    if (TryGetWithStretch(stretch + i, out glyphTypeface))
                    {
                        return true;
                    }
                }
            }
            else
            {
                for (var i = 0; stretch - i > 1; i++)
                {
                    if (TryGetWithStretch(stretch - i, out glyphTypeface))
                    {
                        return true;
                    }
                }
            }

            bool TryGetWithStretch(int effectiveStretch, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
                => glyphTypefaces.TryGetValue(key with { Stretch = (FontStretch)effectiveStretch }, out glyphTypeface) &&
                   glyphTypeface != null &&
                   glyphTypeface.IsLastResort == isLastResort;

            return false;
        }

        /// <summary>
        /// Attempts to locate a fallback glyph typeface in the specified collection that closely matches the weight of
        /// the provided key.
        /// </summary>
        /// <remarks>The method searches for the closest available weight to the requested value,
        /// considering both lighter and heavier alternatives within the collection. If no exact match is found, it
        /// progressively searches for the nearest available weight in both directions.</remarks>
        /// <param name="glyphTypefaces">A dictionary mapping font collection keys to glyph typeface instances. The method searches this collection
        /// for a suitable fallback.</param>
        /// <param name="key">The font collection key specifying the desired font attributes, including weight, for which a fallback glyph
        /// typeface is sought.</param>
        /// <param name="isLastResort">Whether to match last resort fonts.</param>
        /// <param name="glyphTypeface">When this method returns, contains the matching glyph typeface if a suitable fallback is found; otherwise,
        /// null.</param>
        /// <returns>true if a fallback glyph typeface matching the requested weight is found; otherwise, false.</returns>
        private static bool TryFindWeightFallback(
            IDictionary<FontCollectionKey, GlyphTypeface?> glyphTypefaces,
            FontCollectionKey key,
            bool isLastResort,
            [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
        {
            glyphTypeface = null;
            var weight = (int)key.Weight;

            //If the target weight given is between 400 and 500 inclusive
            if (weight >= 400 && weight <= 500)
            {
                //Look for available weights between the target and 500, in ascending order.
                for (var i = 0; weight + i <= 500; i += 50)
                {
                    if (TryGetWithWeight(weight + i, out glyphTypeface))
                    {
                        return true;
                    }
                }

                //If no match is found, look for available weights less than the target, in descending order.
                for (var i = 0; weight - i >= 100; i += 50)
                {
                    if (TryGetWithWeight(weight - i, out glyphTypeface))
                    {
                        return true;
                    }
                }

                //If no match is found, look for available weights greater than 500, in ascending order.
                for (var i = 0; weight + i <= 900; i += 50)
                {
                    if (TryGetWithWeight(weight + i, out glyphTypeface))
                    {
                        return true;
                    }
                }
            }

            //If a weight less than 400 is given, look for available weights less than the target, in descending order.
            if (weight < 400)
            {
                for (var i = 0; weight - i >= 100; i += 50)
                {
                    if (TryGetWithWeight(weight - i, out glyphTypeface))
                    {
                        return true;
                    }
                }

                //If no match is found, look for available weights less than the target, in descending order.
                for (var i = 0; weight + i <= 900; i += 50)
                {
                    if (TryGetWithWeight(weight + i, out glyphTypeface))
                    {
                        return true;
                    }
                }
            }

            //If a weight greater than 500 is given, look for available weights greater than the target, in ascending order.
            if (weight > 500)
            {
                for (var i = 0; weight + i <= 900; i += 50)
                {
                    if (TryGetWithWeight(weight + i, out glyphTypeface))
                    {
                        return true;
                    }
                }

                //If no match is found, look for available weights less than the target, in descending order.
                for (var i = 0; weight - i >= 100; i += 50)
                {
                    if (TryGetWithWeight(weight - i, out glyphTypeface))
                    {
                        return true;
                    }
                }
            }

            return false;

            bool TryGetWithWeight(int effectiveWeight, [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
                => glyphTypefaces.TryGetValue(key with { Weight = (FontWeight)effectiveWeight }, out glyphTypeface) &&
                   glyphTypeface != null &&
                   glyphTypeface.IsLastResort == isLastResort;
        }

        void IDisposable.Dispose()
        {
            Dispose(true);

            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases the collection's resources. The base implementation disposes every cached
        /// glyph typeface; derived collections that own additional resources (e.g. a system font
        /// provider) dispose them here.
        /// </summary>
        /// <param name="disposing">Always <see langword="true"/>; collections have no finalizer.</param>
        protected virtual void Dispose(bool disposing)
        {
            // Creating a face of an instance family needs its variable face, which is disposed
            // below.
            foreach (var family in _instanceFamilies.Values)
            {
                family.Close();
            }

            _instanceFamilies.Clear();

            foreach (var glyphTypefaces in _glyphTypefaceCache.Values)
            {
                // Variation clones and simulated variants are registered next to their faces but
                // share the root's resources, so the root releases them all exactly once.
                foreach (var pair in glyphTypefaces)
                {
                    pair.Value?.RootTypeface.Dispose();
                }
            }
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }
}
