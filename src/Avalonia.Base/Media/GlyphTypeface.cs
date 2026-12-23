using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using Avalonia.Logging;
using Avalonia.Media.Fonts;
using Avalonia.Media.Fonts.Tables;
using Avalonia.Media.Fonts.Tables.Bitmaps;
using Avalonia.Media.Fonts.Tables.Cff;
using Avalonia.Media.Fonts.Tables.Cmap;
using Avalonia.Media.Fonts.Tables.Colr;
using Avalonia.Media.Fonts.Tables.Glyf;
using Avalonia.Media.Fonts.Tables.Hvgl;
using Avalonia.Media.Fonts.Tables.Metrics;
using Avalonia.Media.Fonts.Tables.Name;
using Avalonia.Media.Fonts.Tables.Variation;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting.Unicode;
using Avalonia.Platform;

namespace Avalonia.Media
{
    /// <summary>
    /// Represents a glyph typeface, providing access to font metrics, glyph mappings, and other font-related
    /// properties.
    /// </summary>
    /// <remarks>The <see cref="GlyphTypeface"/> class is used to encapsulate font data, including metrics,
    /// character-to-glyph mappings, and supported OpenType features. It supports platform-specific typefaces and
    /// applies optional font simulations such as bold or oblique. This class is typically used in text rendering and
    /// shaping scenarios.</remarks>
    public sealed class GlyphTypeface
    {
        private static readonly IReadOnlyDictionary<CultureInfo, string> s_emptyStringDictionary =
            new Dictionary<CultureInfo, string>(0);

        private bool _isDisposed;

        private readonly IFontMemory _fontMemory;
        private IPlatformTypeface? _platformTypeface;
        private readonly object _platformTypefaceLock = new();

        // Why the render backend could not create a render typeface from this typeface's font
        // data; set once, under _platformTypefaceLock, so the backend is asked only once.
        private ExceptionDispatchInfo? _platformTypefaceFailure;

        private readonly NameTable? _nameTable;
        private readonly OS2Table _os2Table;
        private readonly CharacterToGlyphMap _cmapTable;
        private readonly HorizontalHeaderTable _hhTable;
        private readonly VerticalHeaderTable _vhTable;
        private readonly HorizontalMetricsTable? _hmTable;
        private readonly VerticalMetricsTable? _vmTable;

        private readonly GlyfTable? _glyfTable;
        private readonly bool _forcesIntegerPpem;
        private readonly ColrTable? _colrTable;
        private readonly CpalTable? _cpalTable;
        private readonly Fonts.Tables.Bitmaps.CbdtTable? _cbdtTable;
        private readonly Fonts.Tables.Bitmaps.SbixTable? _sbixTable;

        // CFF table — PostScript / Type 2 outlines (the .otf flavour). Null for TrueType (glyf)
        // fonts. A font carries exactly one outline format, so _glyfTable and _cffTable are mutually
        // exclusive; _cffTable is loaded only when _glyfTable is absent.
        private readonly CffTable? _cffTable;

        // CFF2 table — the variation-aware CFF (variable .otf). Mutually exclusive with _glyfTable and
        // _cffTable; loaded only when glyf is absent and the font has a CFF2 table. Its blends read the
        // clone's active variation coords, like gvar.
        private readonly Cff2Table? _cff2Table;
        private readonly HvglTable? _hvglTable;

        // Unified per-glyph cache: cheap ink boxes (CFF / CFF2; glyf reads its header instead) plus the
        // lazily-built outline geometry whose retained memory is capped by the GlyphCache budget with
        // CLOCK eviction. Null until first use; per instance, so a variation clone caches its own boxes
        // and outlines at its own variation point. The delegate is cached to keep the hot path alloc-free.
        private GlyphCache? _glyphCache;
        private Fonts.Rasterization.GlyphMaskCache? _glyphMaskCache;
        private Fonts.Rasterization.GlyphMaskCache<Fonts.Rasterization.ColorGlyphMaskKey>? _colorMaskCache;
        private Fonts.Rasterization.ColorFallbackImageCache? _colorFallbackImages;
        private Fonts.Rasterization.StrikeInkBoxes? _strikeInkBoxes;

        /// <summary>
        /// The boxes this typeface's glyphs' strike images cover, measured once per glyph;
        /// <c>null</c> for a typeface without bitmap strikes.
        /// </summary>
        internal Fonts.Rasterization.StrikeInkBoxes? StrikeInkBoxes =>
            BitmapSource is { } bitmaps
                ? _strikeInkBoxes ?? Interlocked.CompareExchange(ref _strikeInkBoxes,
                    new Fonts.Rasterization.StrikeInkBoxes(bitmaps), null) ?? _strikeInkBoxes
                : null;

        private Fonts.Rasterization.IBitmapGlyphDecoder? _bitmapGlyphDecoder;

        /// <summary>
        /// The decoder of this typeface's bitmap strike images, the render interface of the current
        /// application's <see cref="GlyphRasterizationContext"/>, or <c>null</c> without one. Taken
        /// when a strike image is first asked for and kept: render interfaces never change while an
        /// application runs.
        /// </summary>
        internal Fonts.Rasterization.IBitmapGlyphDecoder? BitmapGlyphDecoder
            => _bitmapGlyphDecoder ??= GlyphRasterizationContext.Current?.BitmapGlyphDecoder;
        private Fonts.Rasterization.GlyphMaskAtlas? _glyphMaskAtlas;
        private int _maskOwnerId;
        private static int s_lastMaskOwnerId;
        private Fonts.Rasterization.VerticalGridFit? _verticalGridFit;
        private Fonts.Rasterization.StemWidthTable? _stemWidthTable;
        private Fonts.Tables.GaspTable? _gaspTable;
        private Fonts.Rasterization.TrueType.TrueTypeProgramTables? _programTables;
        private Func<GlyphCacheEntry, BuiltGeometry>? _buildGlyphGeometry;
        private Func<GlyphCacheEntry, BuiltGeometry>? _buildColorDrawing;

        // Variation tables (null on static fonts). The fvar table is loaded after the
        // name table so axis / instance names can be resolved during parsing; avar is
        // optional and may be absent even on a variable font.
        private readonly FvarTable? _fvarTable;
        private readonly AvarTable? _avarTable;

        // gvar table — per-glyph point delta deformation. Null when the font has no
        // gvar (static fonts, or variable fonts that only carry metric deltas via
        // HVAR / VVAR / MVAR with no outline variation).
        private readonly GvarTable? _gvarTable;

        // cvar — tuple deltas over the control value table, applied per instance before
        // the control value program runs. Null when the font has no hinting variations.
        private readonly Fonts.Tables.Variation.CvarTable? _cvarTable;

        // HVAR table — per-glyph advance-width and side-bearing deltas. Null on static
        // fonts and on variable fonts that don't carry HVAR (rare; without it, a
        // wght=900 layout uses default-instance advances and glyphs overlap their
        // neighbors). Inter Variable carries HVAR; most production variable fonts do.
        private readonly HvarTable? _hvarTable;

        // MVAR table — font-wide metric deltas (ascender, descender, line gap, underline,
        // strikeout, etc.) at the active variation point. Loaded once per source typeface
        // and applied to the FontMetrics struct in the clone constructor — clones therefore
        // see Metrics that reflect their variation without paying any per-call cost.
        // Null on static fonts and on variable fonts that don't carry MVAR (which is fine —
        // it just means metrics don't vary across axis space, like Inter Variable's
        // ascent/descent).
        private readonly MvarTable? _mvarTable;

        // VVAR table — VVAR is HVAR's vertical-text counterpart, carrying per-glyph
        // advance-height and top-side-bearing deltas for vertical layout (CJK in
        // tategaki, Mongolian, classical scripts). Null on horizontal-only fonts and
        // on static fonts. Horizontal text never reads it.
        private readonly VvarTable? _vvarTable;

        // STAT table — style names of axis values, read only to group and name the instances of
        // a variable font. Parsed on first access on the root typeface; variation clones and
        // simulated variants read the root's. Parsing twice under a race is harmless (the
        // results are equal), so no lock is taken.
        private StatTable? _statTable;
        private volatile bool _statTableLoaded;

        // Source typeface for variation clones. Null for default-instance typefaces
        // (the source) — every WithVariation clone points back to its source so all
        // variations of the same font share a single cache and resource owner.
        private readonly GlyphTypeface? _sourceTypeface;

        // Whether this typeface owns its PlatformTypeface (and therefore disposes it).
        // True for default-instance typefaces and for every typeface that derives its
        // platform typeface from its font data, variation clones included. A variation
        // clone of a typeface built over a caller-supplied platform typeface shares the
        // source's instead and doesn't own it. Written under _platformTypefaceLock.
        private bool _ownsPlatformTypeface;

        // Variation point this typeface is bound to. default(NormalizedVariationPosition)
        // for the source and for static fonts; non-default for variation clones.
        private readonly NormalizedVariationPosition _variationPosition;

        // Precomputed projection of _variationPosition onto fvar's axis order. Allocated
        // once during clone construction and reused by every variation-aware lookup
        // (GetGlyphOutline, the gvar deformer, HVAR advance / LSB queries) instead of
        // re-projecting per call. Null on the source typeface and on static fonts —
        // both have IsDefault == true, and every consumer short-circuits before
        // touching this field.
        private readonly float[]? _activeCoords;

        /// <summary>
        /// The normalized variation coordinates for this instance (fvar axis order), or <c>null</c> at
        /// the default instance / on a static font. The COLR v1 variation resolver uses these to scale
        /// ItemVariationStore deltas; a <c>null</c>/empty value yields no deltas (the base design).
        /// </summary>
        internal float[]? ActiveVariationCoords => _activeCoords;

        /// <summary>The parsed COLR table, if the font carries one. Managed-rasterization use.</summary>
        internal Fonts.Tables.Colr.ColrTable? ColorTable => _colrTable;

        /// <summary>The parsed CPAL table, if the font carries one. Managed-rasterization use.</summary>
        internal Fonts.Tables.Colr.CpalTable? ColorPaletteTable => _cpalTable;

        /// <summary>The parsed CBLC/CBDT strike tables, if the font carries them.</summary>
        internal Fonts.Tables.Bitmaps.CbdtTable? BitmapTable => _cbdtTable;

        /// <summary>The font's bitmap strike source (CBDT or sbix), if it carries one.</summary>
        /// <summary>
        /// Which line-metric convention produced <see cref="Metrics"/> and from which raw
        /// values — diagnostic only. Fonts whose hhea and win metrics disagree (emoji fonts,
        /// mainly) measure differently per convention, and this string makes the decision
        /// visible instead of an investigation.
        /// </summary>
        internal string MetricsProvenance { get; private set; } = "";

        internal Fonts.Tables.Bitmaps.IBitmapGlyphSource? BitmapSource =>
            _cbdtTable ?? (Fonts.Tables.Bitmaps.IBitmapGlyphSource?)_sbixTable;

        /// <summary>
        /// Whether <paramref name="glyph"/> is a colour glyph: a COLR v0 or v1 base glyph with a
        /// palette to paint it, or a glyph with a CBDT or sbix strike image.
        /// </summary>
        /// <remarks>
        /// Font simulations apply to outline glyphs only; every rendering, bounds and outline
        /// path asks this to leave colour glyphs unsimulated. Colour fonts are overwhelmingly
        /// emoji and pictographs, which have no bold or italic design to stand in for, and
        /// Skia's own fake bold leaves colour layers and strikes untouched as well.
        /// </remarks>
        internal bool IsColorGlyph(ushort glyph)
        {
            if (_colrTable is not null && _cpalTable is not null &&
                (_colrTable.HasColorLayers(glyph) ||
                 (_colrTable.HasV1Data && _colrTable.TryGetBaseGlyphV1Record(glyph, out _))))
            {
                return true;
            }

            return BitmapSource?.HasGlyphImage(glyph) ?? false;
        }

        // Pre-computed per-region scaler arrays for each variation table's
        // ItemVariationStore. Built once at clone construction so per-glyph delta
        // lookups become array indices instead of per-axis F2DOT14 ramps. The active
        // coordinates are fixed for a clone's lifetime, and the regions are fixed
        // for the font's, so the scaler vector is invariant — no point computing it
        // per call. Measured ~4x speedup on a paragraph-size batch advance lookup.
        private readonly float[]? _hvarRegionScalers;
        private readonly float[]? _vvarRegionScalers;

        // Per-source variation cache. Only populated on the source typeface (clones
        // delegate WithVariation through _sourceTypeface so a single cache is shared).
        // Lazy-allocated on first variation request.
        private ConcurrentDictionary<NormalizedVariationPosition, GlyphTypeface>? _variationCache;

        // Simulated variants of this face, indexed by (int)simulations - 1. Only populated on a
        // face that is not itself a variant, so simulations resolve from one base and never stack.
        private GlyphTypeface?[]? _simulatedVariants;

        // The face a simulated variant was derived from. A variant shares its source's tables,
        // font memory, render typeface and shaper typeface, and owns none of them.
        private readonly GlyphTypeface? _simulationSource;

        // Ink bounds of this face's simulated glyphs, packed as four shorts and computed on first
        // use from the simulated outline. Zero marks a glyph that has not been computed.
        private long[]? _simulatedBounds;

        // An unsimulated view of a face whose simulations are baked in, created for its colour
        // glyph drawings. It shares everything with this face and owns nothing.
        private GlyphTypeface? _unsimulatedTypeface;

        private readonly bool _hasOs2Table;
        private readonly bool _hasHorizontalMetrics;
        private readonly bool _hasVerticalMetrics;
        private readonly string[] _designLanguages;
        private readonly string[] _supportedLanguages;

        private IReadOnlyList<OpenTypeTag>? _supportedFeatures;

        // Guards lazy creation of _textShaperTypeface so concurrent first access creates exactly one
        // shaper (otherwise the losing thread's shaper would leak). _textShaperTypeface is volatile so
        // the lock-free fast-path read in the getter safely observes the fully-published instance.
        private readonly object _textShaperLock = new();
        private volatile ITextShaperTypeface? _textShaperTypeface;

        // A shaper without variation support returns the source's own instance from WithVariation;
        // the clone then shares it and must leave its disposal to the source.
        private bool _ownsTextShaperTypeface = true;

        private UnicodeRange? _supportedUnicodeRange;

        // Lazily-built set of OpenType script tags the font declares in GSUB/GPOS, used by
        // CanShapeScript. Parsing copies the layout tables, so it is deferred until a complex script
        // is actually queried (most text never triggers it). Published via the volatile field.
        private volatile HashSet<OpenTypeTag>? _shapingScriptTags;

        // Decoded on the first ligature caret query and published with a compare-exchange. The list is
        // immutable, so a race only decodes it twice and every reader sees a complete list.
        private LigatureCaretList? _ligatureCarets;
        private bool _shapingScriptTagsUnknown;
        private readonly object _shapingScriptTagsLock = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="GlyphTypeface"/> class with the specified platform typeface and
        /// font simulations.
        /// </summary>
        /// <remarks>This constructor initializes the glyph typeface by loading various font tables,
        /// including OS/2, CMAP, and metrics tables, to calculate font metrics and other properties. It also determines
        /// font characteristics such as weight, style, stretch, and family names based on the provided typeface and
        /// font simulations.</remarks>
        /// <param name="typeface">The platform-specific typeface to be used for this <see cref="GlyphTypeface"/> instance. This parameter
        /// cannot be <c>null</c>.</param>
        /// <param name="fontSimulations">The font simulations to apply, such as bold or oblique. The default is <see cref="FontSimulations.None"/>.</param>
        /// <exception cref="InvalidOperationException">Thrown if required font tables (e.g., 'maxp') cannot be loaded.</exception>
        [Obsolete("Platform typefaces no longer carry font data; construct the GlyphTypeface over an IFontMemory instead.")]
        public GlyphTypeface(IPlatformTypeface typeface, FontSimulations fontSimulations = FontSimulations.None)
            : this(typeface as IFontMemory ?? throw new NotSupportedException(
                "The platform typeface does not carry font data; construct the GlyphTypeface over an IFontMemory instead."), fontSimulations)
        {
            _platformTypeface = typeface;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="GlyphTypeface"/> class over the specified font memory and
        /// font simulations, without any platform typeface involvement.
        /// </summary>
        /// <remarks>All font properties are parsed from the memory's OpenType tables. A platform typeface for
        /// rendering is created lazily on first access of <see cref="PlatformTypeface"/>.</remarks>
        /// <param name="fontMemory">The font memory holding the face's OpenType tables. This parameter cannot be <c>null</c>.</param>
        /// <param name="fontSimulations">The font simulations to apply, such as bold or oblique. The default is <see cref="FontSimulations.None"/>.</param>
        /// <exception cref="InvalidOperationException">Thrown if required font tables (e.g., 'maxp') cannot be loaded.</exception>
        public GlyphTypeface(IFontMemory fontMemory, FontSimulations fontSimulations = FontSimulations.None)
            : this(fontMemory, fontSimulations, FontStyle.Normal, FontWeight.Normal)
        {
        }

        /// <param name="fontMemory">The font memory holding the face's OpenType tables.</param>
        /// <param name="fontSimulations">The font simulations to apply.</param>
        /// <param name="platformStyle">The style the platform reports for the face as designed.</param>
        /// <param name="platformWeight">The weight the platform reports for the face as designed.</param>
        private GlyphTypeface(IFontMemory fontMemory, FontSimulations fontSimulations, FontStyle platformStyle,
            FontWeight platformWeight)
        {
            _fontMemory = fontMemory ?? throw new ArgumentNullException(nameof(fontMemory));

            // This is the default-instance constructor — the resulting typeface owns its
            // platform typeface and represents the unvaried design point.
            _ownsPlatformTypeface = true;
            _variationPosition = default;

            _hasOs2Table = OS2Table.TryLoad(this, out _os2Table);
            _cmapTable = CmapTable.Load(this);

            if (MetaTable.TryLoad(this, out var metaTable))
            {
                _designLanguages = metaTable.DesignLanguages;
                _supportedLanguages = metaTable.SupportedLanguages;
            }
            else
            {
                _designLanguages = Array.Empty<string>();
                _supportedLanguages = Array.Empty<string>();
            }

            if (_hasOs2Table && _os2Table.Version >= 1)
            {
                CodePageCoverage = (FontCodePageCoverage)(
                    _os2Table.CodePageRange1 | ((ulong)_os2Table.CodePageRange2 << 32));
            }
            else
            {
                CodePageCoverage = FontCodePageCoverage.None;
            }

            var maxpTable = MaxpTable.Load(this);

            GlyphCount = maxpTable.NumGlyphs;

            _hasHorizontalMetrics = HorizontalHeaderTable.TryLoad(this, out _hhTable);

            if (_hasHorizontalMetrics)
            {
                _hmTable = HorizontalMetricsTable.Load(this, _hhTable.NumberOfHMetrics, GlyphCount);
            }

            _hasVerticalMetrics = VerticalHeaderTable.TryLoad(this, out _vhTable);

            if (_hasVerticalMetrics)
            {
                _vmTable = VerticalMetricsTable.Load(this, _vhTable.NumberOfVMetrics, GlyphCount);
            }

            var ascent = 0;
            var descent = 0;
            var lineGap = 0;

            if (_hasOs2Table && (_os2Table.Selection & OS2Table.FontSelectionFlags.USE_TYPO_METRICS) != 0)
            {
                ascent = -_os2Table.TypoAscender;
                descent = -_os2Table.TypoDescender;
                lineGap = _os2Table.TypoLineGap;
                MetricsProvenance = FormattableString.Invariant(
                    $"typo (USE_TYPO_METRICS set): {_os2Table.TypoAscender}/{_os2Table.TypoDescender}/{_os2Table.TypoLineGap}; usWin {_os2Table.WinAscent}/{_os2Table.WinDescent}");
            }
            else if (_hasOs2Table && (_os2Table.WinAscent != 0 || _os2Table.WinDescent != 0))
            {
                // Without USE_TYPO_METRICS the Windows stacks size the text cell by the win
                // metrics — they are the font's clipping region, and fonts like Segoe UI Emoji
                // paint above the hhea ascender on that contract. Any hhea overshoot beyond the
                // cell becomes external leading, the GDI mapping DirectWrite reports and the
                // platform font stacks mirror.
                ascent = -_os2Table.WinAscent;
                descent = _os2Table.WinDescent;

                if (_hasHorizontalMetrics)
                {
                    lineGap = Math.Max(0,
                        _hhTable.Ascender - _hhTable.Descender + _hhTable.LineGap -
                        (_os2Table.WinAscent + _os2Table.WinDescent));
                }

                MetricsProvenance = FormattableString.Invariant(
                    $"usWin + GDI leading (USE_TYPO_METRICS unset): {_os2Table.WinAscent}/{_os2Table.WinDescent}, leading {lineGap}; hhea {(_hasHorizontalMetrics ? _hhTable.Ascender : 0)}/{(_hasHorizontalMetrics ? _hhTable.Descender : 0)}/{(_hasHorizontalMetrics ? _hhTable.LineGap : 0)}; typo {_os2Table.TypoAscender}/{_os2Table.TypoDescender}/{_os2Table.TypoLineGap}");
            }
            else
            {
                if (_hasHorizontalMetrics)
                {
                    ascent = -_hhTable.Ascender;
                    descent = -_hhTable.Descender;
                    lineGap = _hhTable.LineGap;
                    MetricsProvenance = FormattableString.Invariant(
                        $"hhea (no usable OS/2): {_hhTable.Ascender}/{_hhTable.Descender}/{_hhTable.LineGap}");
                }
            }

            if (_hasOs2Table && (ascent == 0 || descent == 0))
            {
                if (_os2Table.TypoAscender != 0 || _os2Table.TypoDescender != 0)
                {
                    ascent = -_os2Table.TypoAscender;
                    descent = -_os2Table.TypoDescender;
                    lineGap = _os2Table.TypoLineGap;
                    MetricsProvenance += " -> zero-corrected from typo";
                }
                else
                {
                    ascent = -_os2Table.WinAscent;
                    descent = _os2Table.WinDescent;
                    MetricsProvenance += " -> zero-corrected from usWin";
                }
            }

            HeadTable.TryLoad(this, out var headTable);

            if (headTable is not null)
            {
                _forcesIntegerPpem = (headTable.Flags & HeadFlags.ForcePpemToInteger) != 0;

                // Load glyf table once and cache for reuse by GetGlyphOutline
                GlyfTable.TryLoad(this, headTable, maxpTable, out _glyfTable);

                // Color bitmap strikes for the managed bitmap-glyph path: CBLC/CBDT (Google)
                // first, sbix (Apple) as the alternative; real fonts carry one or the other.
                if (!Fonts.Tables.Bitmaps.CbdtTable.TryLoad(this, out _cbdtTable))
                {
                    Fonts.Tables.Bitmaps.SbixTable.TryLoad(this, _glyfTable, _hmTable,
                        GetFontDesignEmHeight(headTable), out _sbixTable);
                }
            }

            IsLastResort = (headTable is not null && (headTable.Flags & HeadFlags.LastResortFont) != 0) ||
                           _cmapTable.Format == CmapFormat.Format13;

            var postTable = PostTable.Load(this);

            var isFixedPitch = postTable.IsFixedPitch;
            var underlineOffset = postTable.UnderlinePosition;
            var underlineSize = postTable.UnderlineThickness;
            var designEmHeight = GetFontDesignEmHeight(headTable);

            Metrics = new FontMetrics
            {
                DesignEmHeight = designEmHeight,
                Ascent = ascent,
                Descent = descent,
                LineGap = lineGap,
                UnderlinePosition = -underlineOffset,
                UnderlineThickness = underlineSize,
                StrikethroughPosition = _hasOs2Table ? -_os2Table.StrikeoutPosition : 0,
                StrikethroughThickness = _hasOs2Table ? _os2Table.StrikeoutSize : 0,
                IsFixedPitch = isFixedPitch
            };

            FontSimulations = fontSimulations;

            var fontWeight = GetFontWeight(_hasOs2Table ? _os2Table : null, headTable);

            Weight = (fontSimulations & FontSimulations.Bold) != 0 ? FontWeight.Bold : fontWeight;

            _nameTable = NameTable.Load(this);

            var style = GetFontStyle(_hasOs2Table ? _os2Table : null, headTable, postTable, _nameTable);

            Style = (fontSimulations & FontSimulations.Oblique) != 0 ? FontStyle.Italic : style;

            var stretch = GetFontStretch(_hasOs2Table ? _os2Table : null);

            Stretch = stretch;

            FamilyName = _nameTable?.FontFamilyName((ushort)CultureInfo.InvariantCulture.LCID) ?? "unknown";

            TypographicFamilyName = _nameTable?.GetNameById((ushort)CultureInfo.InvariantCulture.LCID, KnownNameIds.TypographicFamilyName) ?? FamilyName;

            if (_nameTable != null)
            {
                Dictionary<CultureInfo, string>? familyNames = null;
                Dictionary<CultureInfo, string>? faceNames = null;

                foreach (var nameRecord in _nameTable)
                {
                    if (nameRecord.NameID == KnownNameIds.FontFamilyName)
                    {
                        if (nameRecord.Platform != Fonts.Tables.PlatformID.Windows || nameRecord.LanguageID == 0)
                        {
                            continue;
                        }

                        var culture = GetCulture(nameRecord.LanguageID);

                        familyNames ??= new Dictionary<CultureInfo, string>(1);

                        if (!familyNames.ContainsKey(culture))
                        {
                            familyNames[culture] = nameRecord.GetValue();
                        }
                    }

                    if (nameRecord.NameID == KnownNameIds.FontSubfamilyName)
                    {
                        if (nameRecord.Platform != Fonts.Tables.PlatformID.Windows || nameRecord.LanguageID == 0)
                        {
                            continue;
                        }

                        var culture = GetCulture(nameRecord.LanguageID);

                        faceNames ??= new Dictionary<CultureInfo, string>(1);

                        if (!faceNames.ContainsKey(culture))
                        {
                            faceNames[culture] = nameRecord.GetValue();
                        }
                    }
                }

                FamilyNames = familyNames ?? s_emptyStringDictionary;
                FaceNames = faceNames ?? s_emptyStringDictionary;
            }
            else
            {
                FamilyNames = new Dictionary<CultureInfo, string> { { CultureInfo.InvariantCulture, FamilyName } };
                FaceNames = new Dictionary<CultureInfo, string> { { CultureInfo.InvariantCulture, Weight.ToString() } };
            }

            // Variable-font tables. fvar declares the axes and any named instances; avar
            // (optional) carries per-axis segment maps that correct the linear fvar
            // normalization. Both are absent on static fonts — they're read once here so
            // the per-call cost on VariationAxes / CreateNormalizedPosition is just a field
            // access.
            FvarTable.TryLoad(this, _nameTable, out _fvarTable);
            if (_fvarTable is not null)
            {
                AvarTable.TryLoad(this, out _avarTable);

                // gvar provides per-glyph point deltas. Loaded here (after fvar) so the
                // axis count cross-check works; loaded once per typeface so per-call
                // GetGlyphOutline only pays a field-access cost when no variation is
                // active.
                GvarTable.TryLoad(this, _fvarTable.Axes.Length, GlyphCount, out _gvarTable);

                // cvar rides gvar's formats and shares its tuple records; loaded after gvar
                // so shared-tuple references resolve.
                Fonts.Tables.Variation.CvarTable.TryLoad(this, _fvarTable.Axes.Length, _gvarTable, out _cvarTable);

                // HVAR provides per-glyph horizontal-advance deltas (and optionally LSB /
                // RSB deltas). Loaded once per typeface; per-call TryGetHorizontalGlyphAdvance
                // pays a field-access + IsDefault check when no variation is active.
                HvarTable.TryLoad(this, _fvarTable.Axes.Length, out _hvarTable);

                // MVAR provides font-wide metric deltas (ascent, descent, line gap,
                // underline, strikeout). Loaded here so clones can apply the deltas to
                // their FontMetrics struct in their own constructor — see the clone ctor.
                MvarTable.TryLoad(this, _fvarTable.Axes.Length, out _mvarTable);

                // VVAR is HVAR for vertical text. Loaded the same way; per-call
                // TryGetVerticalGlyphAdvance pays the same minimal check.
                VvarTable.TryLoad(this, _fvarTable.Axes.Length, out _vvarTable);
            }

            // Cooper Black and Lucida Calligraphy are designed bold and slanted without declaring it, which
            // the platform knows. For a variable font the platform describes one instance, not the font.
            if (_fvarTable is null)
            {
                if (platformWeight >= FontWeight.SemiBold && Weight < FontWeight.SemiBold)
                {
                    Weight = platformWeight;
                }

                if (Style == FontStyle.Normal)
                {
                    Style = platformStyle;
                }
            }
            else if (HasAxisInMultiplesOfNormal(FvarAxisTags.Weight) && (fontSimulations & FontSimulations.Bold) == 0)
            {
                // The OS/2 table of such a font does not state the weight in OpenType units either.
                Weight = GetNamedInstanceWeight(this, default);
            }

            // PostScript outlines: OTF fonts have no glyf table. CFF2 (variable — its vstore needs the
            // fvar axis count, so this runs after fvar) is tried first, then plain CFF. Cached for reuse
            // by GetGlyphOutline like glyf.
            if (_glyfTable is null)
            {
                if (!Cff2Table.TryLoad(this, _fvarTable?.Axes.Length ?? 0, out _cff2Table))
                {
                    CffTable.TryLoad(this, out _cffTable);
                }
            }

            // Hierarchical Variable Font outlines (Apple's system fonts), drawn by the system's
            // renderer; only when the font has no other outline table.
            if (_glyfTable is null && _cff2Table is null && _cffTable is null)
            {
                HvglTable.TryLoad(this, _fvarTable?.Axes.Length ?? 0, out _hvglTable);
            }

            // COLR / CPAL color glyphs. COLR runs after fvar: its ItemVariationStore validates its
            // region records against the fvar axis count and is dropped on a mismatch.
            if (headTable is not null)
            {
                ColrTable.TryLoad(this, out _colrTable);
                CpalTable.TryLoad(this, out _cpalTable);
            }

            static CultureInfo GetCulture(int lcid)
            {
                if (lcid == ushort.MaxValue)
                {
                    return CultureInfo.InvariantCulture;
                }

                try
                {
                    return CultureInfo.GetCultureInfo(lcid);
                }
                catch (CultureNotFoundException)
                {
                    return CultureInfo.InvariantCulture;
                }
            }
        }

        /// <summary>
        /// Clone constructor for <see cref="WithVariation"/>. Builds a new
        /// <see cref="GlyphTypeface"/> that reference-shares every parsed table with
        /// <paramref name="source"/> but is bound to a different variation point.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Reference-shared (no per-clone allocation): every Tables/* parser instance,
        /// the name records, the family / face name dictionaries, the character map,
        /// and the glyph count. None of these depend on variation — the per-glyph
        /// delta tables (HVAR / VVAR / gvar) are read on demand against the clone's
        /// variation point, and MVAR's font-wide deltas are applied to a fresh
        /// <see cref="FontMetrics"/> struct here at clone time.
        /// </para>
        /// <para>
        /// Per-clone: the lazily created platform typeface (derived from the shared font
        /// data by <see cref="IPlatformRenderInterface.CreateTypeface"/>, which can read
        /// the clone's <see cref="VariationPosition"/>), the variation position, the lazy shaper typeface (cleared so the clone
        /// materializes its own variation-aware shaper), and <see cref="Weight"/> /
        /// <see cref="Style"/> / <see cref="Stretch"/>, which are projected from the
        /// <c>wght</c>, <c>ital</c> / <c>slnt</c> and <c>wdth</c> axes of the position.
        /// </para>
        /// </remarks>
        private GlyphTypeface(GlyphTypeface source, NormalizedVariationPosition variation)
        {
            _sourceTypeface = source;

            // The font bytes are variation-invariant, so the clone reads its tables from the
            // source's memory. The source owns that memory; the clone never disposes it.
            _fontMemory = source._fontMemory;

            _variationPosition = variation;

            // Reference-share all parsed tables.
            _nameTable = source._nameTable;
            _os2Table = source._os2Table;
            _cmapTable = source._cmapTable;
            _hhTable = source._hhTable;
            _vhTable = source._vhTable;
            _hmTable = source._hmTable;
            _vmTable = source._vmTable;
            _glyfTable = source._glyfTable;
            _forcesIntegerPpem = source._forcesIntegerPpem;
            _colrTable = source._colrTable;
            _cpalTable = source._cpalTable;
            _cbdtTable = source._cbdtTable;
            _sbixTable = source._sbixTable;
            _cffTable = source._cffTable;
            _cff2Table = source._cff2Table;
            _hvglTable = source._hvglTable;
            _fvarTable = source._fvarTable;
            _avarTable = source._avarTable;
            _gvarTable = source._gvarTable;
            _cvarTable = source._cvarTable;
            _hvarTable = source._hvarTable;
            _mvarTable = source._mvarTable;
            _vvarTable = source._vvarTable;

            _hasOs2Table = source._hasOs2Table;
            _hasHorizontalMetrics = source._hasHorizontalMetrics;
            _hasVerticalMetrics = source._hasVerticalMetrics;

            // Face-level coverage metadata — variation-invariant, shared from the source.
            _designLanguages = source._designLanguages;
            _supportedLanguages = source._supportedLanguages;
            CodePageCoverage = source.CodePageCoverage;

            // Shareable face-level metadata.
            FamilyName = source.FamilyName;
            TypographicFamilyName = source.TypographicFamilyName;
            FamilyNames = source.FamilyNames;
            FaceNames = source.FaceNames;
            GlyphCount = source.GlyphCount;
            IsLastResort = source.IsLastResort;
            FontSimulations = source.FontSimulations;

            // Weight / Style / Stretch describe the face the clone draws, so font matching sees
            // a wght=700 clone as Bold and does not synthesize bold on top of it. Axes the font
            // lacks keep the source's static values.
            Weight = ProjectWeight(source, variation);
            Style = ProjectStyle(source, variation);
            Stretch = ProjectStretch(source, variation);

            // Metrics: apply MVAR deltas to the source's default-instance metrics. The
            // sign conventions follow GlyphTypeface's source constructor — Avalonia's
            // Ascent / Descent / UnderlinePosition / StrikethroughPosition are stored
            // negated relative to their OpenType raw values, so the corresponding MVAR
            // deltas get subtracted; thicknesses and line gap are added as-is.
            Metrics = source._mvarTable is not null
                ? ApplyMvarDeltas(source.Metrics, source._mvarTable, variation, source._fvarTable!)
                : source.Metrics;

            // _supportedFeatures is lazy — let each clone materialize independently.
            // _textShaperTypeface is intentionally null so the getter derives a variation-aware
            // shaper from the source's shaper via ITextShaperTypeface.WithVariation.

            // Project the variation settings onto fvar's axis order once. WithVariation
            // guarantees clones only exist for variable fonts, so _fvarTable is always
            // non-null when we get here, and IsDefault is always false (default settings
            // short-circuit to 'return source' before any clone is built).
            var axes = source._fvarTable!.AxisTags;
            _activeCoords = new float[axes.Length];
            for (var i = 0; i < axes.Length; i++)
            {
                variation.TryGetCoordinate(axes[i], out var v);
                _activeCoords[i] = v;
            }

            // Pre-compute per-region scalers for every ItemVariationStore that's likely
            // to be queried per-glyph. Done once here so HVAR / VVAR per-glyph delta
            // lookups become array indices.
            if (source._hvarTable is not null)
            {
                _hvarRegionScalers = new float[source._hvarTable.Store.RegionCount];
                source._hvarTable.Store.ComputeRegionScalers(_activeCoords, _hvarRegionScalers);
            }
            if (source._vvarTable is not null)
            {
                _vvarRegionScalers = new float[source._vvarTable.Store.RegionCount];
                source._vvarTable.Store.ComputeRegionScalers(_activeCoords, _vvarRegionScalers);
            }
        }

        /// <summary>
        /// Clone constructor for <see cref="WithSimulations"/>. Builds a view of
        /// <paramref name="source"/> that draws with <paramref name="simulations"/>.
        /// </summary>
        /// <remarks>
        /// Simulations change only outlines and ink bounds, never advances, metrics or shaping
        /// input, so everything is reference-shared with the source: parsed tables, font memory,
        /// metrics, the variation position and its precomputed coordinates, and the lazily created
        /// render and shaper typefaces (the renderer applies the simulations per draw). Only
        /// <see cref="FontSimulations"/>, <see cref="Weight"/> and <see cref="Style"/> differ.
        /// </remarks>
        private GlyphTypeface(GlyphTypeface source, FontSimulations simulations)
        {
            _simulationSource = source;

            _fontMemory = source._fontMemory;
            _variationPosition = source._variationPosition;
            _activeCoords = source._activeCoords;
            _hvarRegionScalers = source._hvarRegionScalers;
            _vvarRegionScalers = source._vvarRegionScalers;

            _nameTable = source._nameTable;
            _os2Table = source._os2Table;
            _cmapTable = source._cmapTable;
            _hhTable = source._hhTable;
            _vhTable = source._vhTable;
            _hmTable = source._hmTable;
            _vmTable = source._vmTable;
            _glyfTable = source._glyfTable;
            _forcesIntegerPpem = source._forcesIntegerPpem;
            _colrTable = source._colrTable;
            _cpalTable = source._cpalTable;
            _cbdtTable = source._cbdtTable;
            _cffTable = source._cffTable;
            _cff2Table = source._cff2Table;
            _hvglTable = source._hvglTable;
            _fvarTable = source._fvarTable;
            _sbixTable = source._sbixTable;
            _avarTable = source._avarTable;
            _gvarTable = source._gvarTable;
            _cvarTable = source._cvarTable;
            _hvarTable = source._hvarTable;
            _mvarTable = source._mvarTable;
            _vvarTable = source._vvarTable;

            _hasOs2Table = source._hasOs2Table;
            _hasHorizontalMetrics = source._hasHorizontalMetrics;
            _hasVerticalMetrics = source._hasVerticalMetrics;

            _designLanguages = source._designLanguages;
            _supportedLanguages = source._supportedLanguages;
            CodePageCoverage = source.CodePageCoverage;

            FamilyName = source.FamilyName;
            TypographicFamilyName = source.TypographicFamilyName;
            FamilyNames = source.FamilyNames;
            FaceNames = source.FaceNames;
            GlyphCount = source.GlyphCount;
            IsLastResort = source.IsLastResort;
            Metrics = source.Metrics;
            Stretch = source.Stretch;
            MetricsProvenance = source.MetricsProvenance;

            FontSimulations = simulations;

            // Font matching must see the simulated face as Bold / Italic so it does not simulate
            // again on top of it; a face already heavier than Bold keeps its own weight.
            Weight = (simulations & FontSimulations.Bold) != 0 && source.Weight < FontWeight.Bold
                ? FontWeight.Bold
                : source.Weight;

            Style = (simulations & FontSimulations.Oblique) != 0 ? FontStyle.Italic : source.Style;
        }

        /// <summary>
        /// Builds a varied <see cref="FontMetrics"/> by applying MVAR deltas to the
        /// source's default-instance metrics at the clone's variation point.
        /// </summary>
        /// <remarks>
        /// Sign conventions match GlyphTypeface's source constructor: <c>hasc</c>,
        /// <c>hdsc</c>, <c>undo</c>, <c>stro</c> deltas are <b>subtracted</b> because
        /// Avalonia stores Ascent / Descent / UnderlinePosition / StrikethroughPosition
        /// negated relative to their OpenType raw values; <c>hlgp</c>, <c>unds</c>,
        /// <c>strs</c> are added as-is. Missing MVAR records on a tag leave that field
        /// at the source's value (i.e. constant across axis space — common for fonts
        /// like Inter that hold ascent/descent fixed across the weight axis).
        /// </remarks>
        private static FontMetrics ApplyMvarDeltas(
            FontMetrics baseMetrics,
            MvarTable mvar,
            NormalizedVariationPosition variation,
            FvarTable fvar)
        {
            // Project the variation onto fvar's axis order. We don't reuse the
            // GlyphTypeface._activeCoords cache here because Metrics is computed inside
            // the clone constructor itself, before _activeCoords has been assigned.
            var axes = fvar.AxisTags;
            Span<float> coords = stackalloc float[axes.Length];
            for (var i = 0; i < axes.Length; i++)
            {
                variation.TryGetCoordinate(axes[i], out var v);
                coords[i] = v;
            }

            var ascent = baseMetrics.Ascent;
            var descent = baseMetrics.Descent;
            var lineGap = baseMetrics.LineGap;
            var underlinePosition = baseMetrics.UnderlinePosition;
            var underlineThickness = baseMetrics.UnderlineThickness;
            var strikethroughPosition = baseMetrics.StrikethroughPosition;
            var strikethroughThickness = baseMetrics.StrikethroughThickness;

            if (mvar.TryGetMetricDelta(MvarTags.HorizontalAscender, coords, out var d))
                ascent -= (int)MathF.Round(d);
            if (mvar.TryGetMetricDelta(MvarTags.HorizontalDescender, coords, out d))
                descent -= (int)MathF.Round(d);
            if (mvar.TryGetMetricDelta(MvarTags.HorizontalLineGap, coords, out d))
                lineGap += (int)MathF.Round(d);
            if (mvar.TryGetMetricDelta(MvarTags.UnderlineOffset, coords, out d))
                underlinePosition -= (int)MathF.Round(d);
            if (mvar.TryGetMetricDelta(MvarTags.UnderlineSize, coords, out d))
                underlineThickness += (int)MathF.Round(d);
            if (mvar.TryGetMetricDelta(MvarTags.StrikeoutOffset, coords, out d))
                strikethroughPosition -= (int)MathF.Round(d);
            if (mvar.TryGetMetricDelta(MvarTags.StrikeoutSize, coords, out d))
                strikethroughThickness += (int)MathF.Round(d);

            return baseMetrics with
            {
                Ascent = ascent,
                Descent = descent,
                LineGap = lineGap,
                UnderlinePosition = underlinePosition,
                UnderlineThickness = underlineThickness,
                StrikethroughPosition = strikethroughPosition,
                StrikethroughThickness = strikethroughThickness,
            };
        }

        /// <summary>
        /// Gets the Weight / Style / Stretch a clone of this typeface at
        /// <paramref name="variation"/> reports, without creating the clone.
        /// </summary>
        internal FontCollectionKey GetProjectedKey(NormalizedVariationPosition variation)
        {
            // Positions are absolute, so a clone at a position draws what its source draws there.
            // The clone's own Weight / Style / Stretch describe only its own position and would
            // misreport the default position and the axes the font lacks.
            if (_sourceTypeface is not null)
            {
                return _sourceTypeface.GetProjectedKey(variation);
            }

            if (_fvarTable is null || variation.IsDefault)
            {
                return new FontCollectionKey(Style, Weight, Stretch);
            }

            return new FontCollectionKey(
                ProjectStyle(this, variation),
                ProjectWeight(this, variation),
                ProjectStretch(this, variation));
        }

        private static FontWeight ProjectWeight(GlyphTypeface source, NormalizedVariationPosition variation)
        {
            if (!source.TryGetUserAxisValue(variation, FvarAxisTags.Weight, out var wght))
            {
                return source.Weight;
            }

            var weight = source.HasAxisInMultiplesOfNormal(FvarAxisTags.Weight)
                ? GetNamedInstanceWeight(source, variation)
                : (FontWeight)Math.Clamp((int)MathF.Round(wght), 1, 1000);

            // A bold-simulated source reports Bold whatever its design weight; the emboldened
            // outlines stay at least that heavy at every position.
            if ((source.FontSimulations & FontSimulations.Bold) != 0 && weight < FontWeight.Bold)
            {
                weight = FontWeight.Bold;
            }

            return weight;
        }

        private static FontStyle ProjectStyle(GlyphTypeface source, NormalizedVariationPosition variation)
        {
            // An oblique-simulated source is slanted at every position.
            if ((source.FontSimulations & FontSimulations.Oblique) != 0)
            {
                return source.Style;
            }

            var hasItal = source.TryGetUserAxisValue(variation, FvarAxisTags.Italic, out var ital);
            var hasSlnt = source.TryGetUserAxisValue(variation, FvarAxisTags.Slant, out var slnt);

            if (hasItal && ital >= 0.5f)
            {
                return FontStyle.Italic;
            }

            // slnt is measured counter-clockwise, so a conventional forward slant is negative.
            if (hasSlnt && slnt < 0f)
            {
                return FontStyle.Oblique;
            }

            return hasItal || hasSlnt ? FontStyle.Normal : source.Style;
        }

        private static FontStretch ProjectStretch(GlyphTypeface source, NormalizedVariationPosition variation)
        {
            if (!source.TryGetUserAxisValue(variation, FvarAxisTags.Width, out var wdth))
            {
                return source.Stretch;
            }

            return GetFontStretch(source.HasAxisInMultiplesOfNormal(FvarAxisTags.Width) ? wdth * 100f : wdth);
        }

        /// <summary>
        /// Gets whether a weight or width axis is in multiples of the normal design, as in Apple's original
        /// variation fonts, instead of OpenType units: the wght axis of the font Skia runs from 0.48 to 3.2.
        /// </summary>
        internal static bool IsInMultiplesOfNormal(FontVariationAxis axis)
        {
            // The lightest named weight is 100 and the narrowest named width is 50 percent, so an axis in
            // OpenType units reaches further than this.
            const float LowestOpenTypeMaximum = 50f;

            return axis.MaximumValue < LowestOpenTypeMaximum;
        }

        private bool HasAxisInMultiplesOfNormal(OpenTypeTag tag)
        {
            foreach (var axis in _fvarTable!.Axes)
            {
                if (axis.Tag == tag)
                {
                    return IsInMultiplesOfNormal(axis);
                }
            }

            return false;
        }

        /// <summary>
        /// Gets the weight the name of the named instance at the weight of <paramref name="variation"/>
        /// states, or the normal weight when there is no such instance.
        /// </summary>
        private static FontWeight GetNamedInstanceWeight(GlyphTypeface source, NormalizedVariationPosition variation)
        {
            // Coordinates are quantized to F2Dot14, and platforms report instance values rounded.
            const float Tolerance = 1f / 1024f;

            var coordinate = variation.GetCoordinateOrDefault(FvarAxisTags.Weight);

            foreach (var instance in source._fvarTable!.Instances)
            {
                var position = source.CreateNormalizedPosition(null, instance.Index);

                if (MathF.Abs(position.GetCoordinateOrDefault(FvarAxisTags.Weight) - coordinate) > Tolerance)
                {
                    continue;
                }

                // Style words are read after the family name.
                return new Typeface(new FontFamily("Family " + instance.Name)).Normalize(out _).Weight;
            }

            return FontWeight.Normal;
        }

        /// <summary>
        /// Maps a <c>wdth</c> axis value (percent of normal width) to the nearest
        /// <see cref="FontStretch"/>, using the OS/2 <c>usWidthClass</c> percentages.
        /// </summary>
        internal static FontStretch GetFontStretch(float widthPercentage)
        {
            // The thresholds are the midpoints between neighbouring usWidthClass percentages.
            return widthPercentage switch
            {
                < 56.25f => FontStretch.UltraCondensed,
                < 68.75f => FontStretch.ExtraCondensed,
                < 81.25f => FontStretch.Condensed,
                < 93.75f => FontStretch.SemiCondensed,
                < 106.25f => FontStretch.Normal,
                < 118.75f => FontStretch.SemiExpanded,
                < 137.5f => FontStretch.Expanded,
                < 175f => FontStretch.ExtraExpanded,
                _ => FontStretch.UltraExpanded
            };
        }

        /// <summary>
        /// Maps a <see cref="FontStretch"/> to its <c>wdth</c> axis value (percent of normal
        /// width), the OS/2 <c>usWidthClass</c> percentage.
        /// </summary>
        internal static float GetWidthPercentage(FontStretch stretch)
        {
            return stretch switch
            {
                FontStretch.UltraCondensed => 50f,
                FontStretch.ExtraCondensed => 62.5f,
                FontStretch.Condensed => 75f,
                FontStretch.SemiCondensed => 87.5f,
                FontStretch.SemiExpanded => 112.5f,
                FontStretch.Expanded => 125f,
                FontStretch.ExtraExpanded => 150f,
                FontStretch.UltraExpanded => 200f,
                _ => 100f
            };
        }

        /// <summary>
        /// Converts the normalized coordinate of <paramref name="axis"/> in
        /// <paramref name="position"/> back to user space, undoing the avar correction and the
        /// fvar normalization <see cref="CreateNormalizedPosition(FontVariationSettings, int?)"/> applies.
        /// </summary>
        /// <remarks>
        /// Normalized coordinates are quantized to F2Dot14, so the result can differ from the
        /// user value the position was created from by a fraction of a unit.
        /// </remarks>
        /// <returns><c>false</c> when the font has no such axis.</returns>
        internal bool TryGetUserAxisValue(NormalizedVariationPosition position, OpenTypeTag axis, out float userValue)
        {
            userValue = 0f;

            if (_fvarTable is null)
            {
                return false;
            }

            var axes = _fvarTable.Axes;

            for (var i = 0; i < axes.Length; i++)
            {
                var record = axes[i];

                if (record.Tag != axis)
                {
                    continue;
                }

                var normalized = position.GetCoordinateOrDefault(axis);

                if (_avarTable is not null)
                {
                    normalized = _avarTable.Unmap(i, normalized);
                }

                userValue = normalized < 0f
                    ? record.DefaultValue + normalized * (record.DefaultValue - record.MinimumValue)
                    : record.DefaultValue + normalized * (record.MaximumValue - record.DefaultValue);

                return true;
            }

            return false;
        }

        /// <summary>
        /// Gets the position of the named instance a platform applied inside the typeface it matched this
        /// face with, or the default position when it applied none or the font data comes from a file.
        /// </summary>
        internal NormalizedVariationPosition GetPlatformInstancePosition()
        {
            if (_fvarTable is null ||
                _fontMemory is not IPlatformVariableInstance { MayBeNamedInstance: true } instance)
            {
                return default;
            }

            return FindPlatformInstancePosition(instance, RootTypeface.Weight, RootTypeface.Stretch);
        }

        /// <summary>
        /// Finds the position of the named instance a platform applied inside a typeface whose tables describe the
        /// default instance.
        /// </summary>
        /// <remarks>
        /// An instance the platform names is taken when its advances match what the platform draws.
        /// Apple's platforms name it by its PostScript name and draw it at an optical size of their own.
        /// Otherwise the candidates are the default instance and the named instances whose weight
        /// and width match the face the platform reports, and the one whose advances match the
        /// drawn advances wins, the default instance on a tie. Weight and width alone do not tell
        /// apart instances that differ on another axis, such as the optical sizes of Segoe UI
        /// Variable; their advances do. Instances whose advances do not vary between them, such as
        /// the weights of Bahnschrift, are told apart by weight.
        /// </remarks>
        /// <param name="platform">The platform typeface.</param>
        /// <param name="designWeight">The weight the OS/2 table declares for the default instance.</param>
        /// <param name="designStretch">The stretch the OS/2 table declares for the default instance.</param>
        /// <returns>The position of the named instance, or the default position for the default instance.</returns>
        private NormalizedVariationPosition FindPlatformInstancePosition(IPlatformVariableInstance platform,
            FontWeight designWeight, FontStretch designStretch)
        {
            var fvar = _fvarTable!;
            var instances = fvar.Instances;
            var hmTable = _hmTable;

            if (instances.IsEmpty || hmTable is null || GlyphCount < 2)
            {
                return default;
            }

            var sampleCount = Math.Min(GlyphCount - 1, 64);
            var glyphs = new ushort[sampleCount];

            for (var i = 0; i < sampleCount; i++)
            {
                glyphs[i] = (ushort)(i + 1);
            }

            var drawn = new float[sampleCount];
            var advances = new ushort[sampleCount];
            var canMeasure = platform.TryGetGlyphAdvances(glyphs, drawn);

            // The platform's variation of a few glyphs differs from the HVAR advance by more than
            // delta rounding, so an instance matches with a few glyphs off.
            var tolerance = sampleCount / 16;

            if (platform.TryGetNamedInstanceIndex(out var named) && (uint)named < (uint)instances.Length &&
                (!canMeasure || CountMismatches(CreateNormalizedPosition(null, named)) <= tolerance))
            {
                return CreateNormalizedPosition(null, named);
            }

            if (platform.InstancePostScriptName is { Length: > 0 } postScriptName &&
                FindInstanceByPostScriptName(postScriptName) is { } index)
            {
                var position = CreateNormalizedPosition(null, index);

                if (canMeasure && CountMismatches(position) > tolerance)
                {
                    // CoreText sets the optical size to the size of the font, which is 12 points for a
                    // typeface matched without a size.
                    var atDefaultSize = CreateNormalizedPosition(
                        new FontVariationSettings(new[] { new FontVariation(FvarAxisTags.OpticalSize, 12) }), index);

                    if (CountMismatches(atDefaultSize) <= tolerance)
                    {
                        return atDefaultSize;
                    }
                }

                // The name alone identifies the instance: a font without HVAR has no advances to compare.
                return position;
            }

            if (!canMeasure)
            {
                return default;
            }

            var weight = platform.InstanceWeight;
            var stretch = platform.InstanceStretch;
            var defaultWeight = GetDefaultValue(FvarAxisTags.Weight);
            var defaultWidth = GetDefaultValue(FvarAxisTags.Width);

            var best = -1;
            var bestMismatches = int.MaxValue;

            if (IsPlatformFace(defaultWeight, defaultWidth))
            {
                bestMismatches = CountMismatches(default);
            }

            for (var i = 0; i < instances.Length; i++)
            {
                var coordinates = instances[i].Coordinates;

                if (!IsPlatformFace(
                        coordinates.TryGetValue(FvarAxisTags.Weight, out var wght) ? wght : defaultWeight,
                        coordinates.TryGetValue(FvarAxisTags.Width, out var wdth) ? wdth : defaultWidth))
                {
                    continue;
                }

                var mismatches = CountMismatches(CreateNormalizedPosition(null, i));

                if (mismatches < bestMismatches)
                {
                    best = i;
                    bestMismatches = mismatches;
                }
            }

            return bestMismatches <= tolerance && best >= 0 ? CreateNormalizedPosition(null, best) : default;

            float? GetDefaultValue(OpenTypeTag tag)
            {
                foreach (var axis in fvar.Axes)
                {
                    if (axis.Tag == tag)
                    {
                        return axis.DefaultValue;
                    }
                }

                return null;
            }

            bool IsPlatformFace(float? wght, float? wdth)
                => (wght is { } w ? (FontWeight)Math.Clamp((int)MathF.Round(w), 1, 1000) : designWeight) == weight &&
                   (wdth is { } d ? GetFontStretch(d) : designStretch) == stretch;

            int CountMismatches(NormalizedVariationPosition position)
            {
                float[]? scalers = null;

                if (!position.IsDefault && _hvarTable is not null)
                {
                    var axes = fvar.AxisTags;
                    var coordinates = new float[axes.Length];

                    for (var i = 0; i < axes.Length; i++)
                    {
                        position.TryGetCoordinate(axes[i], out coordinates[i]);
                    }

                    scalers = new float[_hvarTable.Store.RegionCount];
                    _hvarTable.Store.ComputeRegionScalers(coordinates, scalers);
                }

                if (!hmTable.TryGetAdvances(glyphs, advances, _hvarTable, scalers))
                {
                    return int.MaxValue;
                }

                var count = 0;

                for (var i = 0; i < sampleCount; i++)
                {
                    if (MathF.Abs(advances[i] - drawn[i]) > 1f)
                    {
                        count++;
                    }
                }

                return count;
            }
        }

        /// <summary>
        /// Finds the named instance with the given PostScript name. An instance the font does not name gets
        /// the name CoreText composes: Skia-Regular_Light-Extended for the instance Light Extended.
        /// </summary>
        private int? FindInstanceByPostScriptName(string postScriptName)
        {
            if (_nameTable is null)
            {
                return null;
            }

            var culture = (ushort)CultureInfo.InvariantCulture.LCID;
            string? fontName = null;

            foreach (var instance in _fvarTable!.Instances)
            {
                string instanceName;

                if (instance.PostScriptNameId is { } nameId)
                {
                    instanceName = _nameTable.GetNameById(culture, (ushort)nameId);
                }
                else
                {
                    fontName ??= _nameTable.GetNameById(culture, KnownNameIds.PostscriptName);
                    instanceName = fontName + "_" + instance.Name.Replace(' ', '-');
                }

                if (string.Equals(instanceName, postScriptName, StringComparison.Ordinal))
                {
                    return instance.Index;
                }
            }

            return null;
        }

        private static ushort GetFontDesignEmHeight(HeadTable? headTable)
        {
            var unitsPerEm = headTable?.UnitsPerEm ?? 0;

            // Bitmap fonts may specify 0 or miss the head table completely.
            // Use 2048 as sensible default (used by most fonts).
            if (unitsPerEm == 0)
                unitsPerEm = 2048;

            return unitsPerEm;
        }

        internal static GlyphTypeface? TryCreate(IFontMemory fontMemory, FontSimulations fontSimulations = FontSimulations.None)
            => TryCreate(fontMemory, fontSimulations, FontStyle.Normal, FontWeight.Normal);

        /// <summary>
        /// Creates the glyph typeface of a face whose designed style and weight the platform reports.
        /// </summary>
        internal static GlyphTypeface? TryCreate(IFontMemory fontMemory, FontStyle platformStyle, FontWeight platformWeight)
            => TryCreate(fontMemory, FontSimulations.None, platformStyle, platformWeight);

        private static GlyphTypeface? TryCreate(IFontMemory fontMemory, FontSimulations fontSimulations,
            FontStyle platformStyle, FontWeight platformWeight)
        {
            try
            {
                return new GlyphTypeface(fontMemory, fontSimulations, platformStyle, platformWeight);
            }
            catch (Exception ex)
            {
                Logger.TryGet(LogEventLevel.Warning, LogArea.Fonts)?.Log(
                    null,
                    "Could not create glyph typeface from font memory with simulations {Simulations}: {Exception}",
                    fontSimulations,
                    ex);

                return null;
            }
        }

        /// <summary>
        /// Gets the family name of the font.
        /// </summary>
        public string FamilyName { get; }

        /// <summary>
        /// Gets the typographic family name of the font.
        /// </summary>
        public string TypographicFamilyName { get; }

        /// <summary>
        /// Gets a read-only mapping of localized culture-specific family names.
        /// </summary>
        /// <remarks>The dictionary contains entries for each supported culture, where the key is a <see
        /// cref="CultureInfo"/> representing the culture, and the value is the corresponding localized family name. The
        /// dictionary may be empty if no family names are available.</remarks>
        public IReadOnlyDictionary<CultureInfo, string> FamilyNames { get; }

        /// <summary>
        /// Gets a read-only mapping of culture-specific face names.
        /// </summary>
        /// <remarks>Each entry in the dictionary maps a <see cref="System.Globalization.CultureInfo"/> to
        /// the corresponding localized face name. The dictionary is empty if no face names are defined.</remarks>
        public IReadOnlyDictionary<CultureInfo, string> FaceNames { get; }

        /// <summary>
        /// Gets a read-only mapping of Unicode character codes to glyph indices for the font.
        /// </summary>
        /// <remarks>This dictionary provides the correspondence between Unicode code points and the
        /// glyphs defined in the font. The mapping can be used to look up the glyph index for a given character when
        /// rendering or processing text. The set of mapped characters depends on the font's supported character
        /// set.</remarks>
        public CharacterToGlyphMap CharacterToGlyphMap => _cmapTable;

        /// <summary>
        /// Gets the font metrics associated with this font.
        /// </summary>
        public FontMetrics Metrics { get; }

        /// <summary>
        /// Gets the font weight.
        /// </summary>
        public FontWeight Weight { get; }

        /// <summary>
        /// Gets the font style.
        /// </summary>
        public FontStyle Style { get; }

        /// <summary>
        /// Gets the font stretch.
        /// </summary>
        public FontStretch Stretch { get; }

        /// <summary>
        /// Gets the font simulation settings applied to the <see cref="GlyphTypeface"/>.
        /// </summary>
        public FontSimulations FontSimulations { get; }

        /// <summary>
        /// Gets the number of glyphs held by this font.
        /// </summary>
        public int GlyphCount { get; }

        /// <summary>
        /// Gets the list of OpenType feature tags supported by the font.
        /// </summary>
        /// <remarks>The returned list reflects the features available in the underlying font and is
        /// read-only. The order of features in the list is not guaranteed. This property does not return null; if the
        /// font does not support any features, the list will be empty.</remarks>
        public IReadOnlyList<OpenTypeTag> SupportedFeatures
        {
            get
            {
                if (_supportedFeatures != null)
                {
                    return _supportedFeatures;
                }

                _supportedFeatures = LoadSupportedFeatures();

                return _supportedFeatures;
            }
        }

        /// <summary>
        /// Gets the union of Unicode codepoint ranges covered by the font's character map.
        /// </summary>
        /// <remarks>
        /// The returned <see cref="UnicodeRange"/> is derived from the cmap table and represents every
        /// codepoint for which the font defines a glyph. It is computed lazily on first access and cached
        /// for the lifetime of the <see cref="GlyphTypeface"/>. Prefer this property over enumerating
        /// <see cref="CharacterToGlyphMap"/> when only coverage information (not glyph IDs) is required.
        /// </remarks>
        public UnicodeRange SupportedUnicodeRange
        {
            get
            {
                if (_supportedUnicodeRange.HasValue)
                {
                    return _supportedUnicodeRange.Value;
                }

                _supportedUnicodeRange = BuildSupportedUnicodeRange();

                return _supportedUnicodeRange.Value;
            }
        }

        /// <summary>
        /// Gets the codepage coverage advertised by the font via the OpenType
        /// <c>OS/2.ulCodePageRange1/2</c> bitfields.
        /// </summary>
        /// <remarks>
        /// Returns <see cref="FontCodePageCoverage.None"/> when the font does not ship an OS/2 table
        /// or only supplies an OS/2 version &lt; 1 (where the codepage range fields are not present).
        /// </remarks>
        public FontCodePageCoverage CodePageCoverage { get; }

        /// <summary>
        /// Gets the BCP-47 language tags the font's designer declared as the design target for the
        /// font (the <c>dlng</c> data tag in the OpenType <c>meta</c> table).
        /// </summary>
        /// <remarks>
        /// Returns an empty span when the font does not ship a <c>meta</c> table or omits the
        /// <c>dlng</c> data tag.
        /// </remarks>
        public ReadOnlySpan<string> DesignLanguages => _designLanguages;

        /// <summary>
        /// Gets the BCP-47 language tags the font advertises as supported (the <c>slng</c> data tag
        /// in the OpenType <c>meta</c> table).
        /// </summary>
        /// <remarks>
        /// Returns an empty span when the font does not ship a <c>meta</c> table or omits the
        /// <c>slng</c> data tag.
        /// </remarks>
        public ReadOnlySpan<string> SupportedLanguages => _supportedLanguages;

        /// <summary>
        /// Determines whether this font self-declares coverage for the supplied culture via its
        /// OpenType <c>meta</c> table <c>dlng</c> or <c>slng</c> tag list.
        /// </summary>
        /// <param name="culture">
        /// The culture to check. If <c>null</c> the method returns <c>false</c>.
        /// </param>
        /// <returns>
        /// <c>true</c> when one of the declared language tags is a BCP-47 prefix of the culture's
        /// <see cref="CultureInfo.Name"/> (or vice versa, when the font specifies a narrower tag).
        /// </returns>
        /// <remarks>
        /// The match is case-insensitive and BCP-47-aware: the comparison succeeds when one tag is
        /// a prefix of the other up to a subtag boundary (e.g. <c>"ja"</c> matches <c>"ja-JP"</c>,
        /// and <c>"zh-Hans"</c> matches <c>"zh-Hans-CN"</c>). Returns <c>false</c> when the font
        /// declares no design or supported languages.
        /// </remarks>
        public bool DeclaresLanguageCoverage(CultureInfo? culture)
        {
            if (culture == null || culture == CultureInfo.InvariantCulture)
            {
                return false;
            }

            if (_designLanguages.Length == 0 && _supportedLanguages.Length == 0)
            {
                return false;
            }

            var name = culture.Name;

            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            return MatchesAny(_designLanguages, name) || MatchesAny(_supportedLanguages, name);

            static bool MatchesAny(string[] tags, string cultureName)
            {
                foreach (var tag in tags)
                {
                    if (IsBcp47PrefixMatch(tag, cultureName))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        /// <summary>
        /// Whether one of the font's design languages (the <c>dlng</c> list of its <c>meta</c> table)
        /// is written in one of the scripts <paramref name="scriptSubtags"/> (ISO 15924 subtags such
        /// as <c>"Jpan"</c> or <c>"Hant"</c>). A design language counts as a language tag
        /// (<c>"ja"</c>, <c>"zh-Hant"</c>) or as the script subtag alone (<c>"Jpan"</c>). A bare
        /// <c>"zh"</c> is read as Simplified Chinese, its likely script. A design language of
        /// <c>"Hani"</c> names no regional design, so it designs for none of the Han writing systems,
        /// and for neither kana nor Hangul.
        /// </summary>
        internal bool DesignsForWritingSystem(params ReadOnlySpan<string> scriptSubtags)
        {
            foreach (var tag in _designLanguages)
            {
                var subtag = Fonts.Bcp47ScriptResolver.GetScriptSubtagOfTag(tag);

                foreach (var scriptSubtag in scriptSubtags)
                {
                    if (subtag == scriptSubtag)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsBcp47PrefixMatch(string tag, string cultureName)
        {
            // Either side may be the narrower one — match if one is a subtag-prefix of the other.
            return IsPrefix(tag, cultureName) || IsPrefix(cultureName, tag);

            static bool IsPrefix(string prefix, string candidate)
            {
                if (prefix.Length == 0 || prefix.Length > candidate.Length)
                {
                    return false;
                }

                if (!candidate.AsSpan(0, prefix.Length).Equals(prefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // Either exact match, or the next character is a subtag separator.
                return prefix.Length == candidate.Length
                    || candidate[prefix.Length] == '-'
                    || candidate[prefix.Length] == '_';
            }
        }

        /// <summary>
        /// Determines whether the font advertises support for the supplied Unicode script.
        /// </summary>
        /// <remarks>
        /// When the font ships an OS/2 table the answer is taken from the OS/2 ulUnicodeRange bitfield
        /// (the font's own self-declaration of script coverage). When OS/2 is absent or the bit is unset,
        /// this falls back to probing the cmap with a representative codepoint for the script. Returns
        /// <c>true</c> for scripts that don't have a meaningful per-script signal (for example
        /// <see cref="Script.Common"/> or <see cref="Script.Unknown"/>).
        /// </remarks>
        public bool SupportsScript(Script script)
        {
            // For scripts we don't track per-script, treat the font as supporting them — the cmap
            // is still the final authority via TryGetGlyph at the call site.
            if (!FontFallbackScriptHints.TryGetOS2Bit(script, out var bit) &&
                FontFallbackScriptHints.GetProbeCodepoint(script) == 0)
            {
                return true;
            }

            if (_hasOs2Table && bit >= 0)
            {
                var range = bit switch
                {
                    < 32 => _os2Table.UnicodeRange1,
                    < 64 => _os2Table.UnicodeRange2,
                    < 96 => _os2Table.UnicodeRange3,
                    _ => _os2Table.UnicodeRange4,
                };

                if ((range & (1u << (bit & 31))) != 0)
                {
                    return true;
                }
            }

            var probe = FontFallbackScriptHints.GetProbeCodepoint(script);

            if (probe != 0 && _cmapTable.TryGetGlyph(probe, out _))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Determines whether this font can <em>shape</em> the specified script, not merely map its
        /// codepoints. Scripts that need OpenType complex shaping (e.g. Arabic joining, Indic
        /// conjuncts) require the font to declare the script in its GSUB/GPOS tables; scripts that
        /// render acceptably from cmap alone always return <c>true</c>. Used by the fallback itemizer
        /// to avoid selecting a font that has the glyphs but cannot form them correctly.
        /// </summary>
        public bool CanShapeScript(Script script)
        {
            if (!FontFallbackScriptHints.TryGetComplexShapingTags(script, out var primary, out var secondary))
            {
                // Simple script: cmap coverage (checked by the caller) is sufficient.
                return true;
            }

            var tags = EnsureShapingScriptTags();

            // A present-but-unparseable GSUB/GPOS leaves capability unknown — don't reject on that
            // basis; cmap remains the authority as it was before.
            if (_shapingScriptTagsUnknown)
            {
                return true;
            }

            return tags.Contains(primary) || tags.Contains(secondary);
        }

        private HashSet<OpenTypeTag> EnsureShapingScriptTags()
        {
            var tags = _shapingScriptTags;

            if (tags is not null)
            {
                return tags;
            }

            lock (_shapingScriptTagsLock)
            {
                if (_shapingScriptTags is not null)
                {
                    return _shapingScriptTags;
                }

                var set = new HashSet<OpenTypeTag>();

                // Set the "unknown" flag before publishing the set so a lock-free reader that sees the
                // volatile set also sees the flag.
                _shapingScriptTagsUnknown = !ScriptListTable.TryReadScriptTags(this, set);

                return _shapingScriptTags = set;
            }
        }

        private UnicodeRange BuildSupportedUnicodeRange()
        {
            var segments = new List<UnicodeRangeSegment>();
            var enumerator = _cmapTable.GetMappedRanges();

            while (enumerator.MoveNext())
            {
                var range = enumerator.Current;
                segments.Add(new UnicodeRangeSegment(range.Start, range.End));
            }

            if (segments.Count == 0)
            {
                return new UnicodeRange(0, -1);
            }

            return new UnicodeRange(segments);
        }

        /// <summary>
        /// Gets the font memory holding the face's OpenType tables. All managed table parsing and
        /// text shaping read font data through this property.
        /// </summary>
        public IFontMemory FontMemory => _fontMemory;

        /// <summary>
        /// Gets the variation point this typeface is bound to.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Equals <c>default(NormalizedVariationPosition)</c> for static fonts and for
        /// variable fonts at their default instance. Non-default for typefaces produced
        /// by <see cref="WithVariation"/> on a variable font.
        /// </para>
        /// <para>
        /// These are the normalized coordinates used by gvar / HVAR / MVAR / VVAR
        /// consumers. They are produced from human-readable user-space values
        /// (e.g. <c>wght = 700</c>) by <see cref="CreateNormalizedPosition(FontVariationSettings, int?)"/>.
        /// </para>
        /// </remarks>
        internal NormalizedVariationPosition VariationPosition => _variationPosition;

        /// <summary>
        /// Gets the font's STAT table, or <c>null</c> when the font has none or it is malformed.
        /// </summary>
        internal StatTable? StatTable
        {
            get
            {
                var source = RootTypeface;

                if (!source._statTableLoaded)
                {
                    Fonts.Tables.Variation.StatTable.TryLoad(source, out var statTable);

                    // Publish the table before the flag so a reader that sees the flag sees it.
                    source._statTable = statTable;
                    source._statTableLoaded = true;
                }

                return source._statTable;
            }
        }

        /// <summary>
        /// Composes the family and style name of this variable font's instance at the user-space
        /// <paramref name="userCoordinates"/>, such as a named instance's coordinates.
        /// </summary>
        /// <returns>
        /// <c>false</c> for static fonts, and for coordinates that are no named instance of a font
        /// without STAT axis values.
        /// </returns>
        internal bool TryGetInstanceNames(
            IReadOnlyDictionary<OpenTypeTag, float> userCoordinates,
            out FontInstanceNames names)
        {
            if (_fvarTable is null)
            {
                names = default;
                return false;
            }

            var nameTable = _nameTable;
            var familyName = string.IsNullOrEmpty(TypographicFamilyName) ? FamilyName : TypographicFamilyName;

            return VariableFontNaming.TryGetInstanceNames(
                StatTable,
                _fvarTable.Axes,
                _fvarTable.Instances,
                familyName,
                userCoordinates,
                nameId => nameTable?.GetNameById((ushort)CultureInfo.InvariantCulture.LCID, nameId),
                out names);
        }

        /// <summary>
        /// Adds the family names of this variable font's instance at the user-space
        /// <paramref name="userCoordinates"/> to <paramref name="familyNames"/>: the invariant name
        /// <see cref="TryGetInstanceNames(IReadOnlyDictionary{OpenTypeTag, float}, out FontInstanceNames)"/>
        /// composes, then one per language that localizes the typographic family name.
        /// </summary>
        /// <remarks>
        /// A localized family is composed from that language's typographic family name (or its
        /// family name, for a font without typographic names) and that language's STAT value names,
        /// each falling back to its en-US record the way the invariant name does.
        /// </remarks>
        internal void GetInstanceFamilyNames(
            IReadOnlyDictionary<OpenTypeTag, float> userCoordinates,
            ICollection<string> familyNames)
        {
            if (_fvarTable is null || !TryGetInstanceNames(userCoordinates, out var names))
            {
                return;
            }

            AddName(names.FamilyName);

            if (_nameTable is not { } nameTable)
            {
                return;
            }

            const ushort USEnglish = 0x0409;

            Dictionary<ushort, (string? Typographic, string? Family)>? localized = null;
            var hasTypographicFamily = false;

            foreach (var record in nameTable)
            {
                var isTypographic = record.NameID == KnownNameIds.TypographicFamilyName;

                if (record.Platform != Fonts.Tables.PlatformID.Windows ||
                    (!isTypographic && record.NameID != KnownNameIds.FontFamilyName))
                {
                    continue;
                }

                hasTypographicFamily |= isTypographic;

                if (record.LanguageID == 0 || record.LanguageID == USEnglish)
                {
                    continue;
                }

                localized ??= new Dictionary<ushort, (string?, string?)>();
                localized.TryGetValue(record.LanguageID, out var entry);

                if (isTypographic)
                {
                    entry.Typographic ??= record.GetValue();
                }
                else
                {
                    entry.Family ??= record.GetValue();
                }

                localized[record.LanguageID] = entry;
            }

            if (localized is null)
            {
                return;
            }

            foreach (var language in localized)
            {
                // The name ID 1 family of a font with typographic names is its legacy
                // four-style family, which a localized typographic family is not derived from.
                var familyName = hasTypographicFamily ? language.Value.Typographic : language.Value.Family;

                if (string.IsNullOrEmpty(familyName))
                {
                    continue;
                }

                var languageId = language.Key;

                if (VariableFontNaming.TryGetInstanceNames(
                        StatTable,
                        _fvarTable.Axes,
                        _fvarTable.Instances,
                        familyName,
                        userCoordinates,
                        nameId => nameTable.GetNameById(languageId, nameId),
                        out var localizedNames))
                {
                    AddName(localizedNames.FamilyName);
                }
            }

            void AddName(string name)
            {
                if (!string.IsNullOrEmpty(name) && !familyNames.Contains(name))
                {
                    familyNames.Add(name);
                }
            }
        }

        /// <summary>
        /// Gets the variation axes declared by the font's <c>fvar</c> table, in declaration
        /// order. Empty for static fonts.
        /// </summary>
        /// <remarks>
        /// Axes describe the design dimensions the font exposes — common ones are
        /// <c>wght</c> (weight), <c>wdth</c> (width), <c>opsz</c> (optical size),
        /// <c>ital</c> (italic), and <c>slnt</c> (slant). Each <see cref="FontVariationAxis"/>
        /// carries its minimum / default / maximum user-space values and a human-readable
        /// name. Desired user-space values are expressed as a
        /// <see cref="FontVariationSettings"/>; the renderer normalizes them per font when
        /// the settings are applied.
        /// </remarks>
        public IReadOnlyList<FontVariationAxis> VariationAxes
            => _fvarTable?.Axes ?? (IReadOnlyList<FontVariationAxis>)Array.Empty<FontVariationAxis>();

        /// <summary>
        /// Gets the named variation instances declared by the font's <c>fvar</c> table, in
        /// declaration order. Empty for static fonts.
        /// </summary>
        /// <remarks>
        /// Named instances are pre-defined points in variation space the font designer has
        /// labeled (e.g. "SemiBold" at <c>wght=600</c>). Pass an instance's
        /// <see cref="FontVariationInstance.Index"/> to
        /// <see cref="CreateNormalizedPosition(FontVariationSettings, int?)"/> as a shorthand for "give me the
        /// position of this preset".
        /// </remarks>
        public IReadOnlyList<FontVariationInstance> NamedInstances
            => _fvarTable?.Instances ?? (IReadOnlyList<FontVariationInstance>)Array.Empty<FontVariationInstance>();

        /// <summary>
        /// Gets the platform-specific typeface associated with this font.
        /// </summary>
        /// <remarks>For instances created over an <see cref="IFontMemory"/> the platform typeface is
        /// created lazily on first access and cached for the lifetime of the <see cref="GlyphTypeface"/>.</remarks>
        public IPlatformTypeface PlatformTypeface
        {
            get
            {
                if (_platformTypeface is { } platformTypeface)
                {
                    return platformTypeface;
                }

                if (TryCreatePlatformTypeface(out var created))
                {
                    return created;
                }

                _platformTypefaceFailure!.Throw();

                return null!;
            }
        }

        /// <summary>
        /// Gets the render typeface, or <see langword="false"/> when the render backend cannot
        /// create one from this typeface's font data. The backend is asked once; a refusal is
        /// remembered for the typeface's lifetime.
        /// </summary>
        internal bool TryGetPlatformTypeface([NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
        {
            platformTypeface = _platformTypeface;

            return platformTypeface is not null || TryCreatePlatformTypeface(out platformTypeface);
        }

        private bool TryCreatePlatformTypeface([NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
        {
            lock (_platformTypefaceLock)
            {
                if (_platformTypeface is { } existing)
                {
                    platformTypeface = existing;

                    return true;
                }

                platformTypeface = null;

                if (_platformTypefaceFailure is not null)
                {
                    return false;
                }

                if (_isDisposed)
                {
                    throw new ObjectDisposedException(nameof(GlyphTypeface));
                }

                // A simulated variant draws its source's render typeface with its own simulations.
                if (_simulationSource is { } simulationSource)
                {
                    if (!simulationSource.TryGetPlatformTypeface(out var sharedPlatformTypeface))
                    {
                        _platformTypefaceFailure = simulationSource._platformTypefaceFailure;

                        return false;
                    }

                    _ownsPlatformTypeface = false;
                    _platformTypeface = platformTypeface = sharedPlatformTypeface;

                    return true;
                }

                // A variation clone of a typeface built over a caller-supplied platform typeface
                // has no font data a render typeface can be derived from, so it shares the
                // source's handle and leaves its release to the source.
                if (_sourceTypeface is { } source && _fontMemory is IPlatformTypeface)
                {
                    if (!source.TryGetPlatformTypeface(out var sourcePlatformTypeface))
                    {
                        _platformTypefaceFailure = source._platformTypefaceFailure;

                        return false;
                    }

                    _ownsPlatformTypeface = false;
                    _platformTypeface = platformTypeface = sourcePlatformTypeface;

                    return true;
                }

                // The render backend derives its typeface from the glyph typeface's font data,
                // mirroring the text shaper's typeface factory. A variation clone derives its own
                // from the shared font data and owns it. A backend that cannot load the data
                // throws, and that is remembered: the managed rasterizer draws such a typeface.
                var renderInterface = AvaloniaLocator.Current.GetService<IPlatformRenderInterface>()
                    ?? throw new InvalidOperationException(
                        "No render interface is available to create a platform typeface.");

                try
                {
                    platformTypeface = renderInterface.CreateTypeface(this);
                }
                catch (InvalidOperationException e)
                {
                    _platformTypefaceFailure = ExceptionDispatchInfo.Capture(e);

                    return false;
                }

                _ownsPlatformTypeface = true;
                _platformTypeface = platformTypeface;

                return true;
            }
        }

        /// <summary>
        /// Gets the typeface information used by the text shaper for this font.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The returned typeface is created on demand and cached for subsequent accesses.
        /// This property is typically used by text rendering components that require
        /// low-level font shaping details.
        /// </para>
        /// <para>
        /// For variation clones, the shaper is derived from the source's shaper via
        /// <see cref="ITextShaperTypeface.WithVariation"/> so face-level state (HarfBuzz
        /// <c>hb_face_t</c>, parsed shaping tables) stays shared. The HarfBuzz shaper
        /// returns a distinct shaping font carrying the clone's normalized coordinates,
        /// which the clone owns and releases on <see cref="Dispose()"/>. A shaper without
        /// variation support returns the source's instance, and the clone is shaped at
        /// the default instance.
        /// </para>
        /// </remarks>
        public ITextShaperTypeface TextShaperTypeface
        {
            get
            {
                var shaper = _textShaperTypeface;
                if (shaper != null)
                {
                    return shaper;
                }

                lock (_textShaperLock)
                {
                    if (_textShaperTypeface != null)
                    {
                        return _textShaperTypeface;
                    }

                    if (_simulationSource is not null)
                    {
                        // Simulations do not change shaping input, so a variant shapes with its
                        // source's typeface.
                        _textShaperTypeface = _simulationSource.TextShaperTypeface;
                    }
                    else if (_sourceTypeface is not null)
                    {
                        var sourceShaper = _sourceTypeface.TextShaperTypeface;
                        var variedShaper = sourceShaper.WithVariation(_variationPosition);

                        _ownsTextShaperTypeface = !ReferenceEquals(variedShaper, sourceShaper);
                        _textShaperTypeface = variedShaper;
                    }
                    else
                    {
                        var textShaper = AvaloniaLocator.Current.GetRequiredService<ITextShaperImpl>();
                        _textShaperTypeface = textShaper.CreateTypeface(this);
                    }

                    return _textShaperTypeface;
                }
            }
        }

        /// <summary>
        /// Gets whether the font should be used as a last resort, if no other fonts matched.
        /// </summary>
        internal bool IsLastResort { get; }

        /// <summary>
        /// Gets the caret positions the font defines inside a ligature glyph, from the ligature caret list
        /// of its <c>GDEF</c> table.
        /// </summary>
        /// <remarks>
        /// A ligature glyph that stands for several characters (an "ffi" ligature, for example) can carry
        /// caret positions that divide it into its components, so a caret can be placed between them.
        /// Positions are in design units (see <see cref="FontMetrics.DesignEmHeight"/>), measured from the
        /// glyph origin along the horizontal advance, and returned in increasing order whatever the text
        /// direction. Multiply by the font rendering em size divided by the design em height to get device
        /// independent units. On a variable font instance the carets include their variation deltas for
        /// the instance. Device table adjustments for specific pixel sizes are not applied. Carets
        /// defined as an outline contour point cannot be resolved, so a glyph with such a caret reports
        /// none; callers that need positions then usually divide the advance evenly.
        /// The caret list is decoded once per typeface, on the first call; the returned span stays valid
        /// for the lifetime of the typeface and must not be modified.
        /// </remarks>
        /// <param name="glyphIndex">The ligature glyph.</param>
        /// <returns>
        /// The caret positions in increasing order; empty when the font defines none for the glyph, they
        /// cannot be resolved, or the typeface is disposed.
        /// </returns>
        public ReadOnlySpan<int> GetLigatureCaretPositions(ushort glyphIndex)
        {
            if (_isDisposed)
            {
                return default;
            }

            var ligatureCarets = Volatile.Read(ref _ligatureCarets) ?? DecodeLigatureCarets();

            return ligatureCarets.GetCarets(glyphIndex);
        }

        // Every variation instance is its own typeface with fixed coordinates, so the deltas are applied
        // while decoding and the decoded list belongs to the instance.
        private LigatureCaretList DecodeLigatureCarets()
        {
            var decoded = GdefTable.TryLoad(this)?.DecodeLigatureCarets(ActiveVariationCoords)
                ?? LigatureCaretList.Empty;

            return Interlocked.CompareExchange(ref _ligatureCarets, decoded, null) ?? decoded;
        }

        /// <summary>
        /// Attempts to retrieve the horizontal advance width for the specified glyph.
        /// </summary>
        /// <remarks>Returns false if horizontal metrics are not available or if the specified glyph is
        /// not present in the metrics table.</remarks>
        /// <param name="glyphIndex">The identifier of the glyph for which to obtain the horizontal advance width.</param>
        /// <param name="advance">When this method returns, contains the horizontal advance width of the glyph if found; otherwise, zero. This
        /// parameter is passed uninitialized.</param>
        /// <returns>true if the horizontal advance width was successfully retrieved; otherwise, false.</returns>
        public bool TryGetHorizontalGlyphAdvance(ushort glyphIndex, out ushort advance)
        {
            advance = default;

            if (!_hasHorizontalMetrics || _hmTable is null)
            {
                return false;
            }

            if (!_hmTable.TryGetAdvance(glyphIndex, out advance))
            {
                return false;
            }

            // HVAR: variation-aware advance widths. Without this, a bolder glyph keeps
            // its default-instance advance and overlaps the next slot. The
            // _hvarRegionScalers null check is the fast path that lets static-font and
            // default-instance callers pay nothing beyond a field access.
            if (_hvarTable is not null && _hvarRegionScalers is not null)
            {
                if (_hvarTable.TryGetAdvanceDeltaWithScalers(glyphIndex, _hvarRegionScalers, out var delta))
                {
                    var adjusted = advance + (int)MathF.Round(delta);
                    advance = adjusted < 0 ? (ushort)0 : (ushort)Math.Min(adjusted, ushort.MaxValue);
                }
            }
            else if (HasPhantomMetrics
                && TryGetPhantomAdvanceDeltas(glyphIndex, out var metricsGlyph, out var widthDelta, out _)
                && _hmTable.TryGetAdvance(metricsGlyph, out var metricsAdvance))
            {
                advance = ApplyAdvanceDelta(metricsAdvance, widthDelta);
            }

            return true;
        }

        /// <summary>
        /// Gets whether this typeface varies glyph metrics through the gvar phantom points:
        /// a varied TrueType instance. The phantom points are the metrics source for whichever
        /// of HVAR / VVAR the font does not ship.
        /// </summary>
        private bool HasPhantomMetrics => _activeCoords is not null && _gvarTable is not null && _glyfTable is not null;

        /// <summary>
        /// Resolves a glyph's varied advance deltas from its gvar phantom points, for fonts
        /// without HVAR / VVAR.
        /// </summary>
        /// <param name="glyphIndex">The glyph to resolve.</param>
        /// <param name="metricsGlyphIndex">
        /// The glyph whose hmtx / vmtx advance the deltas apply to. A composite glyph with a
        /// USE_MY_METRICS component takes that component's metrics.
        /// </param>
        /// <param name="advanceWidthDelta">The advance width delta, in font units.</param>
        /// <param name="advanceHeightDelta">The advance height delta, in font units.</param>
        private bool TryGetPhantomAdvanceDeltas(
            ushort glyphIndex,
            out ushort metricsGlyphIndex,
            out float advanceWidthDelta,
            out float advanceHeightDelta)
        {
            metricsGlyphIndex = glyphIndex;
            advanceWidthDelta = 0;
            advanceHeightDelta = 0;

            Span<float> x = stackalloc float[4];
            Span<float> y = stackalloc float[4];

            if (!_glyfTable!.TryGetPhantomDeltas(glyphIndex, _gvarTable!, _activeCoords, out var metricsGlyph, x, y))
            {
                return false;
            }

            metricsGlyphIndex = (ushort)metricsGlyph;

            // Phantom points: 0 = left side bearing, 1 = advance width, 2 = top origin,
            // 3 = advance height. An advance is the distance between its pair of points.
            advanceWidthDelta = x[1] - x[0];
            advanceHeightDelta = y[2] - y[3];

            return true;
        }

        /// <summary>
        /// Gets the x coordinate of a glyph's left phantom point: <c>xMin - lsb</c> from the glyf
        /// header and hmtx, plus its gvar delta at this instance when the font has no HVAR.
        /// TrueType rasterizers translate the outline so that this point lands on the origin,
        /// which is how an hmtx left side bearing that differs from xMin, or a varied one,
        /// positions the glyph. A composite with a USE_MY_METRICS component uses that component's
        /// left phantom point.
        /// </summary>
        private bool TryGetLeftPhantomX(ushort glyphIndex, ReadOnlySpan<float> activeCoords, out float leftPhantomX)
        {
            leftPhantomX = 0;

            if (_hmTable is null)
            {
                return false;
            }

            Span<float> x = stackalloc float[4];
            Span<float> y = stackalloc float[4];

            if (!_glyfTable!.TryGetPhantomDeltas(glyphIndex, _gvarTable, activeCoords, out var metricsGlyph, x, y)
                || !_glyfTable.TryGetGlyphBounds(metricsGlyph, out var xMin, out _, out _, out _)
                || !_hmTable.TryGetMetrics((ushort)metricsGlyph, out var metric))
            {
                return false;
            }

            // With HVAR the horizontal metrics come from HVAR, and FreeType drops the gvar deltas of
            // the horizontal phantom points so they are not applied twice.
            leftPhantomX = xMin - metric.LeftSideBearing + (_hvarTable is null ? x[0] : 0);

            return true;
        }

        private static ushort ApplyAdvanceDelta(ushort advance, float delta)
        {
            var adjusted = advance + (int)MathF.Round(delta);

            return adjusted < 0 ? (ushort)0 : (ushort)Math.Min(adjusted, ushort.MaxValue);
        }

        /// <summary>
        /// Attempts to retrieve horizontal advance widths for multiple glyphs in a single operation.
        /// </summary>
        /// <remarks>This method is significantly more efficient than calling <see cref="TryGetHorizontalGlyphAdvance"/>
        /// multiple times as it minimizes memory access overhead and exploits data locality. This is the preferred method
        /// for batch glyph metrics retrieval in text layout and rendering scenarios. Returns false if horizontal metrics
        /// are not available.</remarks>
        /// <param name="glyphIndices">Read-only span of glyph identifiers for which to retrieve advance widths.</param>
        /// <param name="advances">Output span to write the advance widths. Must be at least as long as <paramref name="glyphIndices"/>.</param>
        /// <returns>true if horizontal metrics are available and all advances were successfully retrieved; otherwise, false.</returns>
        public bool TryGetHorizontalGlyphAdvances(ReadOnlySpan<ushort> glyphIndices, Span<ushort> advances)
        {
            if (!_hasHorizontalMetrics || _hmTable is null)
            {
                return false;
            }

            // HVAR is applied in the same pass as the hmtx read. Without HVAR or scalers
            // (static fonts and default-instance typefaces) it reads plain hmtx, and a varied
            // instance without HVAR then takes its advances from the gvar phantom points.
            if (!_hmTable.TryGetAdvances(glyphIndices, advances, _hvarTable, _hvarRegionScalers))
            {
                return false;
            }

            if (_hvarTable is null && HasPhantomMetrics)
            {
                for (var i = 0; i < glyphIndices.Length; i++)
                {
                    if (TryGetPhantomAdvanceDeltas(glyphIndices[i], out var metricsGlyph, out var widthDelta, out _)
                        && _hmTable.TryGetAdvance(metricsGlyph, out var metricsAdvance))
                    {
                        advances[i] = ApplyAdvanceDelta(metricsAdvance, widthDelta);
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Attempts to retrieve the vertical advance height for the specified glyph.
        /// </summary>
        /// <remarks>Returns false if vertical metrics are not available (the font has no
        /// <c>vmtx</c> table — the common case for Latin fonts) or if the specified glyph
        /// is not present in the metrics table.</remarks>
        /// <param name="glyphIndex">The identifier of the glyph for which to obtain the vertical advance height.</param>
        /// <param name="advance">When this method returns, contains the vertical advance height of the glyph if found; otherwise, zero. This
        /// parameter is passed uninitialized.</param>
        /// <returns>true if the vertical advance height was successfully retrieved; otherwise, false.</returns>
        public bool TryGetVerticalGlyphAdvance(ushort glyphIndex, out ushort advance)
        {
            advance = default;

            if (!_hasVerticalMetrics || _vmTable is null)
            {
                return false;
            }

            if (!_vmTable.TryGetAdvance(glyphIndex, out advance))
            {
                return false;
            }

            // VVAR: variation-aware advance heights, mirroring the HVAR adjustment in
            // TryGetHorizontalGlyphAdvance. Without it a varied clone returns default-instance
            // heights from this advance-only path while TryGetGlyphMetrics applies VVAR — an
            // asymmetry that mis-positions vertical layout at varied instances. The null check
            // keeps static-font and default-instance callers on the zero-cost path.
            if (_vvarTable is not null && _activeCoords is not null)
            {
                if (_vvarTable.TryGetAdvanceHeightDelta(glyphIndex, _activeCoords, out var delta) && delta != 0f)
                {
                    var adjusted = advance + (int)MathF.Round(delta);
                    advance = adjusted < 0 ? (ushort)0 : (ushort)Math.Min(adjusted, ushort.MaxValue);
                }
            }
            else if (HasPhantomMetrics
                && TryGetPhantomAdvanceDeltas(glyphIndex, out var metricsGlyph, out _, out var heightDelta)
                && _vmTable.TryGetAdvance(metricsGlyph, out var metricsAdvance))
            {
                advance = ApplyAdvanceDelta(metricsAdvance, heightDelta);
            }

            return true;
        }

        /// <summary>
        /// Attempts to retrieve vertical advance heights for multiple glyphs in a single operation.
        /// </summary>
        /// <remarks>This method is significantly more efficient than calling <see cref="TryGetVerticalGlyphAdvance"/>
        /// multiple times as it minimizes memory access overhead and exploits data locality. This is the preferred method
        /// for batch vertical-layout scenarios (CJK, Mongolian). Returns false if vertical metrics
        /// are not available.</remarks>
        /// <param name="glyphIndices">Read-only span of glyph identifiers for which to retrieve advance heights.</param>
        /// <param name="advances">Output span to write the advance heights. Must be at least as long as <paramref name="glyphIndices"/>.</param>
        /// <returns>true if vertical metrics are available and all advances were successfully retrieved; otherwise, false.</returns>
        public bool TryGetVerticalGlyphAdvances(ReadOnlySpan<ushort> glyphIndices, Span<ushort> advances)
        {
            if (!_hasVerticalMetrics || _vmTable is null)
            {
                return false;
            }

            // VVAR is applied in the same pass as the vmtx read, with the region scalers
            // cached on the clone. Without VVAR or scalers (static fonts and
            // default-instance typefaces) it reads plain vmtx, and a varied instance without
            // VVAR then takes its advances from the gvar phantom points.
            if (!_vmTable.TryGetAdvances(glyphIndices, advances, _vvarTable, _vvarRegionScalers))
            {
                return false;
            }

            if (_vvarTable is null && HasPhantomMetrics)
            {
                for (var i = 0; i < glyphIndices.Length; i++)
                {
                    if (TryGetPhantomAdvanceDeltas(glyphIndices[i], out var metricsGlyph, out _, out var heightDelta)
                        && _vmTable.TryGetAdvance(metricsGlyph, out var metricsAdvance))
                    {
                        advances[i] = ApplyAdvanceDelta(metricsAdvance, heightDelta);
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Attempts to retrieve the metrics for the specified glyph.
        /// </summary>
        /// <remarks>This method returns metrics only if horizontal or vertical metrics are available for
        /// the specified glyph. If neither is available, the method returns false and the output parameter is set to
        /// its default value.</remarks>
        /// <param name="glyph">The identifier of the glyph for which to obtain metrics.</param>
        /// <param name="metrics">When this method returns, contains the metrics for the specified glyph if found; otherwise, contains the
        /// default value.</param>
        /// <returns>true if metrics for the specified glyph are available; otherwise, false.</returns>
        public bool TryGetGlyphMetrics(ushort glyph, out GlyphMetrics metrics)
        {
            metrics = default;

            HorizontalGlyphMetric hMetric = default;
            VerticalGlyphMetric vMetric = default;

            var hasHorizontal = false;
            var hasVertical = false;

            if (_hasHorizontalMetrics && _hmTable != null)
            {
                hasHorizontal = _hmTable.TryGetMetrics(glyph, out hMetric);
            }

            if (_hasVerticalMetrics && _vmTable != null)
            {
                hasVertical = _vmTable.TryGetMetrics(glyph, out vMetric);
            }

            // Ink box at this instance's variation point from whichever outline table the font has
            // (glyf: header box at the default instance, deformed outline otherwise; CFF / CFF2).
            // Unlike the batch fill, this reports per-glyph validity so an out-of-range glyph with
            // no metrics at all still returns false below.
            var hasBounds = TryGetGlyphInkBounds(glyph, out var box);

            if (!hasHorizontal && !hasVertical && !hasBounds)
            {
                return false;
            }

            var advanceWidth = hMetric.AdvanceWidth;
            var leftSideBearing = hMetric.LeftSideBearing;
            var advanceHeight = vMetric.AdvanceHeight;
            var topSideBearing = vMetric.TopSideBearing;

            // HVAR adjusts advance width (and optionally LSB) at the active variation
            // point. Without it, varied text laid out via these metrics overlaps.
            if (hasHorizontal && _hvarTable is not null && _hvarRegionScalers is not null)
            {
                if (_hvarTable.TryGetAdvanceDeltaWithScalers(glyph, _hvarRegionScalers, out var advDelta) && advDelta != 0f)
                {
                    var adjusted = advanceWidth + (int)MathF.Round(advDelta);
                    advanceWidth = adjusted < 0 ? (ushort)0 : (ushort)Math.Min(adjusted, ushort.MaxValue);
                }

                if (_hvarTable.TryGetLeftSideBearingDeltaWithScalers(glyph, _hvarRegionScalers, out var lsbDelta) && lsbDelta != 0f)
                {
                    var adjusted = leftSideBearing + (int)MathF.Round(lsbDelta);
                    leftSideBearing = (short)Math.Clamp(adjusted, short.MinValue, short.MaxValue);
                }
            }

            // VVAR mirrors HVAR for vertical metrics. Only fires for fonts that actually
            // ship a VVAR table (most horizontal-text fonts don't); _vvarTable stays null
            // otherwise and we keep the unvaried vmtx values.
            if (hasVertical && _vvarTable is not null && _vvarRegionScalers is not null)
            {
                if (_vvarTable.TryGetAdvanceHeightDeltaWithScalers(glyph, _vvarRegionScalers, out var advDelta) && advDelta != 0f)
                {
                    var adjusted = advanceHeight + (int)MathF.Round(advDelta);
                    advanceHeight = adjusted < 0 ? (ushort)0 : (ushort)Math.Min(adjusted, ushort.MaxValue);
                }

                if (_vvarTable.TryGetTopSideBearingDeltaWithScalers(glyph, _vvarRegionScalers, out var tsbDelta) && tsbDelta != 0f)
                {
                    var adjusted = topSideBearing + (int)MathF.Round(tsbDelta);
                    topSideBearing = (short)Math.Clamp(adjusted, short.MinValue, short.MaxValue);
                }
            }

            // Without HVAR / VVAR the gvar phantom points carry the varied advances.
            var phantomHorizontal = hasHorizontal && _hvarTable is null;
            var phantomVertical = hasVertical && _vvarTable is null;

            if ((phantomHorizontal || phantomVertical) && HasPhantomMetrics
                && TryGetPhantomAdvanceDeltas(glyph, out var metricsGlyph, out var widthDelta, out var heightDelta))
            {
                if (phantomHorizontal && _hmTable!.TryGetAdvance(metricsGlyph, out var metricsWidth))
                {
                    advanceWidth = ApplyAdvanceDelta(metricsWidth, widthDelta);
                }

                if (phantomVertical && _vmTable!.TryGetAdvance(metricsGlyph, out var metricsHeight))
                {
                    advanceHeight = ApplyAdvanceDelta(metricsHeight, heightDelta);
                }
            }

            metrics = new GlyphMetrics
            {
                // Bounding box (ink extent) from the outline table; side bearings fall back
                // to hmtx/vmtx (HVAR/VVAR-adjusted) when the glyph has no ink box.
                XBearing = hasBounds ? box.XMin : (hasHorizontal ? leftSideBearing : (short)0),
                YBearing = hasBounds ? box.YMax : (hasVertical ? topSideBearing : (short)0),
                Width = hasBounds ? (ushort)box.Width : (ushort)0,
                Height = hasBounds ? (ushort)box.Height : (ushort)0,
                // Advances come from the metrics tables, with HVAR/VVAR applied.
                AdvanceWidth = hasHorizontal ? advanceWidth : (ushort)0,
                AdvanceHeight = hasVertical ? advanceHeight : (ushort)0,
            };

            return true;
        }

        /// <summary>
        /// Attempts to retrieve glyph metrics for multiple glyphs in a single operation.
        /// </summary>
        /// <remarks>This method is significantly more efficient than calling <see cref="TryGetGlyphMetrics(ushort, out GlyphMetrics)"/>
        /// multiple times as it minimizes memory access overhead and exploits data locality. This is the preferred
        /// method for batch glyph metrics retrieval in text layout and rendering scenarios. Returns false if neither
        /// horizontal nor vertical metrics are available.</remarks>
        /// <param name="glyphIndices">Read-only span of glyph identifiers for which to retrieve metrics.</param>
        /// <param name="metrics">Output span to write the glyph metrics. Must be at least as long as <paramref name="glyphIndices"/>.</param>
        /// <returns>true if metrics are available and all were successfully retrieved; otherwise, false.</returns>
        public bool TryGetGlyphMetrics(ReadOnlySpan<ushort> glyphIndices, Span<GlyphMetrics> metrics)
        {
            if (metrics.Length < glyphIndices.Length)
            {
                throw new ArgumentException("Output span must be at least as long as input span", nameof(metrics));
            }

            if (!_hasHorizontalMetrics && !_hasVerticalMetrics)
            {
                return false;
            }

            // Size each temporary buffer to zero (a free, empty stackalloc) when its source
            // table is absent, so a font without hmtx / vmtx never pays for a buffer that is
            // never read. Only a present-but-large (> 256) source falls back to the heap.
            var hCount = _hasHorizontalMetrics && _hmTable != null ? glyphIndices.Length : 0;
            Span<HorizontalGlyphMetric> hMetrics = hCount <= 256
                ? stackalloc HorizontalGlyphMetric[hCount]
                : new HorizontalGlyphMetric[hCount];

            var vCount = _hasVerticalMetrics && _vmTable != null ? glyphIndices.Length : 0;
            Span<VerticalGlyphMetric> vMetrics = vCount <= 256
                ? stackalloc VerticalGlyphMetric[vCount]
                : new VerticalGlyphMetric[vCount];

            bool hasHorizontal = false;
            bool hasVertical = false;

            // hmtx + HVAR are fused inside HorizontalMetricsTable.TryGetMetrics, so
            // hMetrics[i] is written exactly once per glyph rather than
            // hmtx-writes-then-HVAR-overwrites. Without HVAR or scalers (static fonts and
            // default-instance typefaces) it reads plain hmtx.
            if (_hasHorizontalMetrics && _hmTable != null)
            {
                hasHorizontal = _hmTable.TryGetMetrics(glyphIndices, hMetrics, _hvarTable, _hvarRegionScalers);
            }

            // vmtx + VVAR fuse in the same fashion HVAR fuses with hmtx.
            if (_hasVerticalMetrics && _vmTable != null)
            {
                hasVertical = _vmTable.TryGetMetrics(glyphIndices, vMetrics, _vvarTable, _vvarRegionScalers);
            }

            if (!hasHorizontal && !hasVertical)
            {
                return false;
            }

            // Without HVAR / VVAR the gvar phantom points carry the varied advances.
            var phantomHorizontal = hasHorizontal && _hvarTable is null;
            var phantomVertical = hasVertical && _vvarTable is null;

            if ((phantomHorizontal || phantomVertical) && HasPhantomMetrics)
            {
                for (var i = 0; i < glyphIndices.Length; i++)
                {
                    if (!TryGetPhantomAdvanceDeltas(glyphIndices[i], out var metricsGlyph, out var widthDelta, out var heightDelta))
                    {
                        continue;
                    }

                    if (phantomHorizontal && _hmTable!.TryGetAdvance(metricsGlyph, out var metricsWidth))
                    {
                        hMetrics[i] = new HorizontalGlyphMetric(
                            ApplyAdvanceDelta(metricsWidth, widthDelta), hMetrics[i].LeftSideBearing);
                    }

                    if (phantomVertical && _vmTable!.TryGetAdvance(metricsGlyph, out var metricsHeight))
                    {
                        vMetrics[i] = new VerticalGlyphMetric(
                            ApplyAdvanceDelta(metricsHeight, heightDelta), vMetrics[i].TopSideBearing);
                    }
                }
            }

            // A varied glyf glyph whose outline cannot be built has no ink box; like the single-glyph
            // path, its bearings fall back to the (HVAR/VVAR-adjusted) side bearings.
            if (_glyfTable is not null && _gvarTable is not null && _activeCoords is not null)
            {
                for (int i = 0; i < glyphIndices.Length; i++)
                {
                    var hasBounds = TryGetGlyphInkBounds(glyphIndices[i], out var b);

                    metrics[i] = new GlyphMetrics
                    {
                        XBearing = hasBounds ? b.XMin : (hasHorizontal ? hMetrics[i].LeftSideBearing : (short)0),
                        YBearing = hasBounds ? b.YMax : (hasVertical ? vMetrics[i].TopSideBearing : (short)0),
                        Width = hasBounds ? (ushort)b.Width : (ushort)0,
                        Height = hasBounds ? (ushort)b.Height : (ushort)0,
                        AdvanceWidth = hasHorizontal ? hMetrics[i].AdvanceWidth : (ushort)0,
                        AdvanceHeight = hasVertical ? vMetrics[i].AdvanceHeight : (ushort)0,
                    };
                }

                return true;
            }

            // Read every glyph's ink box from whichever outline table the font has (glyf header box at
            // the default instance, CFF / CFF2 / hvgl) in one pass. A font with no outline table, or one
            // whose boxes cannot be read, falls back to hmtx/vmtx bearings with a zero box.
            if (_glyfTable != null || HasComputedGlyphBounds)
            {
                Span<GlyphBounds> bounds = glyphIndices.Length <= 256
                    ? stackalloc GlyphBounds[glyphIndices.Length]
                    : new GlyphBounds[glyphIndices.Length];

                if (TryFillInkBounds(glyphIndices, bounds))
                {
                    for (int i = 0; i < glyphIndices.Length; i++)
                    {
                        var b = bounds[i];

                        metrics[i] = new GlyphMetrics
                        {
                            XBearing = b.XMin,
                            YBearing = b.YMax,
                            Width = (ushort)b.Width,
                            Height = (ushort)b.Height,
                            AdvanceWidth = hasHorizontal ? hMetrics[i].AdvanceWidth : (ushort)0,
                            AdvanceHeight = hasVertical ? vMetrics[i].AdvanceHeight : (ushort)0,
                        };
                    }

                    return true;
                }
            }

            for (int i = 0; i < glyphIndices.Length; i++)
            {
                metrics[i] = new GlyphMetrics
                {
                    XBearing = hasHorizontal ? hMetrics[i].LeftSideBearing : (short)0,
                    YBearing = hasVertical ? vMetrics[i].TopSideBearing : (short)0,
                    Width = 0,
                    Height = 0,
                    AdvanceWidth = hasHorizontal ? hMetrics[i].AdvanceWidth : (ushort)0,
                    AdvanceHeight = hasVertical ? vMetrics[i].AdvanceHeight : (ushort)0,
                };
            }

            return true;
        }


        /// <summary>
        /// Reads ink bounding boxes for a batch of glyphs from the font's <c>glyf</c> table.
        /// </summary>
        /// <remarks>
        /// Hot path for glyph ink-bounds computation: the <c>glyf</c> and <c>loca</c> spans are
        /// fetched once for the whole batch. Each box is placed where <see cref="GetGlyphOutline"/>
        /// places the outline at the default instance, with its left phantom point on the origin;
        /// a simple glyph only adds an hmtx read for that, a composite also resolves its
        /// USE_MY_METRICS chain. Use this rather than
        /// <see cref="TryGetGlyphMetrics(ReadOnlySpan{ushort}, Span{GlyphMetrics})"/> when
        /// only bounds are needed and advances are already known (e.g. from shaping).
        /// </remarks>
        /// <param name="glyphIndices">Glyph identifiers to read.</param>
        /// <param name="bounds">Output; must be at least as long as <paramref name="glyphIndices"/>.
        /// Out-of-range, empty, or malformed glyphs are written as the default (zero) box.</param>
        /// <returns><c>true</c> if the font carries an outline table (<c>glyf</c>, CFF or CFF2);
        /// otherwise <c>false</c>.</returns>
        internal bool TryGetGlyphBounds(ReadOnlySpan<ushort> glyphIndices, Span<GlyphBounds> bounds)
        {
            if (bounds.Length < glyphIndices.Length)
            {
                throw new ArgumentException("Output span must be at least as long as input span", nameof(bounds));
            }

            return TryFillInkBounds(glyphIndices, bounds);
        }

        /// <summary>
        /// Whether a glyph cache entry should survive geometry eviction for the sake of its cached ink
        /// box. True for CFF / CFF2 (the box is an expensive charstring interpret) and for a non-default
        /// variable <c>glyf</c> instance (whose box comes from interpreting the gvar-deformed outline,
        /// not the static header); false for a static / default-instance <c>glyf</c> font, whose box is
        /// a cheap header read worth no retention.
        /// </summary>
        private bool RetainsGlyphBounds =>
            HasComputedGlyphBounds ||
            (_glyfTable is not null && _gvarTable is not null && _activeCoords is not null);

        /// <summary>
        /// Ink bounds for a color glyph in font units (y-up): the COLR v1 clip box — or the
        /// built paint-graph drawing's extent when the font omits one — or the union of the
        /// v0 layer outlines. Color ink routinely exceeds the base outline's box; a run that
        /// declares base bounds under-invalidates and clips color glyphs on partial redraws.
        /// </summary>
        internal bool TryGetColorGlyphInkBounds(ushort glyphIndex, out GlyphBounds box)
        {
            box = default;

            if (_colrTable is null)
            {
                return false;
            }

            // Colour glyphs are never simulated, so neither is the ink of their layers.
            if (FontSimulations != FontSimulations.None)
            {
                return UnsimulatedTypeface.TryGetColorGlyphInkBounds(glyphIndex, out box);
            }

            if (_colrTable.TryGetBaseGlyphV1Record(glyphIndex, out _))
            {
                ReadOnlySpan<float> coords = _activeCoords ?? ReadOnlySpan<float>.Empty;

                if (_colrTable.TryGetClipBox(glyphIndex, coords, out var clip))
                {
                    // Clip boxes are parsed in font space, y-up — a direct repackage.
                    box = new GlyphBounds(
                        ClampToShort(Math.Floor(clip.X)), ClampToShort(Math.Floor(clip.Y)),
                        ClampToShort(Math.Ceiling(clip.Right)), ClampToShort(Math.Ceiling(clip.Bottom)));
                    return true;
                }

                // No clip box: the built drawing knows its extent. Drawing space is y-down
                // around the glyph origin, so the box flips back into font space. The drawing
                // is cached, and a v1 glyph on a managed run gets built for drawing anyway, so
                // this pre-warms rather than duplicates work.
                if (GetGlyphDrawing(glyphIndex) is { } drawing)
                {
                    var b = drawing.Bounds;

                    box = new GlyphBounds(
                        ClampToShort(Math.Floor(b.X)), ClampToShort(Math.Floor(-b.Bottom)),
                        ClampToShort(Math.Ceiling(b.Right)), ClampToShort(Math.Ceiling(-b.Y)));
                    return true;
                }
            }

            if (_cpalTable is not null && _colrTable.TryGetBaseGlyphRecord(glyphIndex, out var record))
            {
                var hasInk = false;
                var minX = short.MaxValue;
                var minY = short.MaxValue;
                var maxX = short.MinValue;
                var maxY = short.MinValue;

                for (var layer = 0; layer < record.NumLayers; layer++)
                {
                    if (_colrTable.TryGetLayerRecord(record.FirstLayerIndex + layer, out var layerRecord) &&
                        TryGetGlyphInkBounds(layerRecord.GlyphIndex, out var layerBounds))
                    {
                        hasInk = true;
                        minX = Math.Min(minX, layerBounds.XMin);
                        minY = Math.Min(minY, layerBounds.YMin);
                        maxX = Math.Max(maxX, layerBounds.XMax);
                        maxY = Math.Max(maxY, layerBounds.YMax);
                    }
                }

                if (hasInk)
                {
                    box = new GlyphBounds(minX, minY, maxX, maxY);
                    return true;
                }
            }

            return false;

            static short ClampToShort(double value)
                => (short)Math.Clamp(value, short.MinValue, short.MaxValue);
        }

        /// <summary>
        /// The ink box of the glyph as the font draws it, without this face's simulations. The
        /// managed rasterizer fits and sizes the real outline first and simulates it afterwards,
        /// so its zones and mask boxes are measured on the unsimulated glyph.
        /// </summary>
        internal bool TryGetUnsimulatedGlyphInkBounds(ushort glyph, out GlyphBounds box)
            => (FontSimulations == FontSimulations.None ? this : UnsimulatedTypeface)
                .TryGetGlyphInkBounds(glyph, out box);

        /// <summary>
        /// The ink box of the glyph under <paramref name="simulations"/> rather than this face's
        /// own, as a simulated variant of this face reports it. Glyph masks carry their
        /// simulation in the key and a face shares its mask storage with its variants, so the
        /// mask placement follows the key.
        /// </summary>
        internal bool TryGetSimulatedGlyphInkBounds(ushort glyph, FontSimulations simulations, out GlyphBounds box)
        {
            if (simulations == FontSimulations)
            {
                return TryGetGlyphInkBounds(glyph, out box);
            }

            var unsimulated = FontSimulations == FontSimulations.None ? this : UnsimulatedTypeface;

            return (simulations == FontSimulations.None ? unsimulated : unsimulated.WithSimulations(simulations))
                .TryGetGlyphInkBounds(glyph, out box);
        }

        /// <summary>
        /// Reads a single glyph's control-point ink box at this instance's variation point and with its
        /// simulations applied, from whichever outline table the font carries, <b>without building
        /// geometry</b> (no render backend required). Unlike <see cref="TryFillInkBounds"/> (which
        /// reports table presence and zero-fills invalid glyphs), this returns <c>false</c> for an
        /// out-of-range or malformed glyph: the per-glyph contract the single
        /// <see cref="TryGetGlyphMetrics(ushort, out GlyphMetrics)"/> path and the COLR v1 paint-graph
        /// extents fallback need.
        /// </summary>
        internal bool TryGetGlyphInkBounds(ushort glyph, out GlyphBounds box)
        {
            bool found;

            if (_glyfTable is not null)
            {
                found = TryGetGlyfBounds(glyph, out box);
            }
            else if (HasComputedGlyphBounds)
            {
                // CFF / CFF2 / hvgl have no stored bbox; the unified cache memoises the computed box.
                found = TryGetComputedBounds(glyph, out box);
            }
            else
            {
                box = default;
                return false;
            }

            if (found)
            {
                box = SimulateBounds(glyph, box);
            }

            return found;
        }

        /// <summary>
        /// Fills <paramref name="bounds"/> with each glyph's control-point ink box at this instance's
        /// variation point, from whichever outline table the font carries: <c>glyf</c> (header box, or
        /// the gvar-deformed outline at a non-default instance), CFF or CFF2 (computed from the
        /// charstring). Returns <c>false</c> when the font has no outline table.
        /// </summary>
        private bool TryFillInkBounds(ReadOnlySpan<ushort> glyphIndices, Span<GlyphBounds> bounds)
        {
            if (_glyfTable is not null)
            {
                // A non-default variable instance must reflect gvar deformation, so resolve each glyph
                // through the per-glyph (cached) path. The static / default-instance fast path reads
                // headers in one tight pass.
                if (_gvarTable is not null && _activeCoords is not null)
                {
                    for (int i = 0; i < glyphIndices.Length; i++)
                    {
                        bounds[i] = TryGetGlyfBounds(glyphIndices[i], out var box) ? box : default;
                    }
                }
                else
                {
                    _glyfTable.GetGlyphBounds(glyphIndices, bounds, _hmTable);
                }
            }
            else if (HasComputedGlyphBounds)
            {
                for (int i = 0; i < glyphIndices.Length; i++)
                {
                    bounds[i] = TryGetComputedBounds(glyphIndices[i], out var box) ? box : default;
                }
            }
            else
            {
                return false;
            }

            SimulateBounds(glyphIndices, bounds);

            return true;
        }

        /// <summary>
        /// Returns the control-point ink box for a CFF / CFF2 glyph from the unified glyph cache. The
        /// box is set lazily, by this metrics path (interpreting the charstring) or by the geometry
        /// build (accumulated from the emitted points), whichever happens first, then kept, so repeated
        /// reads are an O(1) cache hit. Returns <c>false</c> for an out-of-range glyph.
        /// </summary>
        /// <remarks>
        /// The cache is per-<see cref="GlyphTypeface"/> instance, so a CFF2 variation clone caches the
        /// box at <em>its</em> variation point; the bounds are immutable for a given instance. Eviction
        /// of a glyph's geometry keeps its bounds (the entry is retained), so the metrics path stays
        /// cheap even under outline-cache pressure.
        /// </remarks>
        private bool TryGetComputedBounds(ushort glyph, out GlyphBounds box)
        {
            if (glyph >= GlyphCount)
            {
                box = default;
                return false;
            }

            var cache = _glyphCache ?? GetOrCreateGlyphCache();
            var entry = cache.GetEntry(glyph);

            if (!entry.HasBounds)
            {
                entry.SetBoundsOnce(ComputeGlyphBounds(glyph));
            }

            box = entry.Bounds;
            return true;
        }

        /// <summary>
        /// Whether glyph boxes come from drawing the outline (CFF / CFF2 charstrings, hvgl parts),
        /// as these formats store no box.
        /// </summary>
        private bool HasComputedGlyphBounds =>
            _cffTable is not null || _cff2Table is not null || _hvglTable is not null;

        /// <summary>Draws one CFF / CFF2 / hvgl outline into its control-point box (the cold path).</summary>
        private GlyphBounds ComputeGlyphBounds(ushort glyph)
        {
            if (_cffTable is not null)
            {
                return _cffTable.TryGetGlyphBounds(glyph, out var box) ? box : default;
            }

            if (_hvglTable is not null)
            {
                // A null _activeCoords is the default instance, at which every axis is 0.
                return _hvglTable.TryGetGlyphBounds(glyph, _activeCoords, out var hvglBox) ? hvglBox : default;
            }

            // CFF2 ink bounds vary with the variation point; the default instance evaluates the blends
            // at the origin (all-zero coords).
            Span<float> zeroCoords = stackalloc float[_fvarTable?.Axes.Length ?? 0];
            ReadOnlySpan<float> activeCoords = _activeCoords is not null ? _activeCoords : zeroCoords;

            return _cff2Table!.TryGetGlyphBounds(glyph, activeCoords, out var cff2Box) ? cff2Box : default;
        }

        /// <summary>
        /// Returns a <c>glyf</c> glyph's control-point ink box at this instance's variation point. At the
        /// default instance the stored header box is exact and read directly; at a non-default variable
        /// instance the gvar-deformed outline is interpreted into the box (no geometry built, no render
        /// backend) and cached in the unified glyph cache, since re-interpreting on every metrics read
        /// would be far costlier than the header read it replaces. Returns <c>false</c> for an
        /// out-of-range or malformed glyph.
        /// </summary>
        private bool TryGetGlyfBounds(ushort glyph, out GlyphBounds box)
        {
            if (_gvarTable is not null && _activeCoords is not null)
            {
                box = default;

                if (glyph >= GlyphCount)
                {
                    return false;
                }

                var cache = _glyphCache ?? GetOrCreateGlyphCache();
                var entry = cache.GetEntry(glyph);

                if (entry.HasBounds)
                {
                    box = entry.Bounds;
                    return true;
                }

                // A malformed glyph has no buildable outline, so it reports false and caches
                // nothing, keeping the TryGetGlyphInkBounds contract. A valid empty glyph yields the
                // zero box and is memoised like any other.
                if (!TryComputeGlyfGlyphBounds(glyph, out box))
                {
                    return false;
                }

                entry.SetBoundsOnce(box);
                return true;
            }

            // The header box is placed where GetGlyphOutline places the outline.
            return _glyfTable!.TryGetGlyphBounds(glyph, _hmTable, out box);
        }

        /// <summary>
        /// Interprets one gvar-deformed <c>glyf</c> outline into its control-point box via
        /// <see cref="BoundsGeometryContext"/>, the cold path behind <see cref="TryGetGlyfBounds"/> at a
        /// non-default variable instance. Returns <c>false</c> for a malformed glyph (no buildable
        /// outline); a valid empty glyph (whitespace) yields the zero box, matching the
        /// default-instance header path.
        /// </summary>
        private bool TryComputeGlyfGlyphBounds(ushort glyph, out GlyphBounds box)
        {
            // Measure the outline where GetGlyphOutline places it, with its left phantom point on
            // the origin.
            var transform = TryGetLeftPhantomX(glyph, _activeCoords, out var leftPhantomX) && leftPhantomX != 0
                ? Matrix.CreateTranslation(-leftPhantomX, 0)
                : Matrix.Identity;

            if (_glyfTable!.TryGetGlyphOutlineBounds(glyph, transform, _gvarTable, _activeCoords, out box))
            {
                return true;
            }

            // TryGetGlyphOutlineBounds also returns false for an empty glyph, which has the zero box.
            // Any other glyph that fails to build is malformed, even when its header box is readable.
            box = default;
            return _glyfTable.IsEmptyGlyph(glyph);
        }

        private Fonts.Rasterization.GlyphCacheBudget? _cacheBudget;

        // The budget this instance's own caches were made against, which drops them when it ends.
        private Fonts.Rasterization.GlyphCacheBudget? _cachesBudget;

        /// <summary>Unlinks the glyph caches of a typeface that draws no more and credits their bytes.</summary>
        private void ReleaseGlyphCaches()
        {
            Interlocked.Exchange(ref _glyphMaskCache, null)?.Release();
            Interlocked.Exchange(ref _colorMaskCache, null)?.Release();
            Interlocked.Exchange(ref _colorFallbackImages, null)?.Release();
            Interlocked.Exchange(ref _glyphMaskAtlas, null)?.Release();
            Interlocked.Exchange(ref _trueTypeHinters, null)?.Release();
            Interlocked.Exchange(ref _glyphCache, null)?.Release();
            _verticalGridFit = null;
        }

        /// <summary>
        /// The budget this typeface's glyph caches are charged to: the budget of the current
        /// application's glyph rasterization context when the first cache is created, unless set before, which
        /// tests do to measure one typeface alone. Variation instances and simulated variants use
        /// their source's. When that application ends its budget makes the typeface drop its caches,
        /// and the next cache binds to the application current then. A typeface used outside any
        /// application, by font tooling say, gets a budget of its own, released with it.
        /// </summary>
        internal Fonts.Rasterization.GlyphCacheBudget CacheBudget
        {
            get => _cacheBudget ?? _sourceTypeface?.CacheBudget ?? _simulationSource?.CacheBudget ??
                BindCacheBudget();
            set => _cacheBudget = value;
        }

        /// <summary>
        /// Binds the typeface to the budget of the current application's
        /// <see cref="GlyphRasterizationContext"/>, or to a budget of its own when there is no context.
        /// The binding holds until that budget ends: a typeface first touched before any context
        /// exists keeps its own budget, and its caches stay outside the application's limit, even
        /// after an application registers a context; only disposing the typeface releases it.
        /// </summary>
        private Fonts.Rasterization.GlyphCacheBudget BindCacheBudget()
        {
            var budget = GlyphRasterizationContext.Current?.Budget ?? GetOwnBudget();

            return Interlocked.CompareExchange(ref _cacheBudget, budget, null) ?? budget;
        }

        // The budget of a typeface used outside any application; the typeface disposes it.
        private Fonts.Rasterization.GlyphCacheBudget? _ownBudget;

        private Fonts.Rasterization.GlyphCacheBudget GetOwnBudget()
        {
            if (Volatile.Read(ref _ownBudget) is { } own)
            {
                return own;
            }

            var created = new Fonts.Rasterization.GlyphCacheBudget(Fonts.Rasterization.GlyphCacheBudget
                .DefaultsFor(TextRasterizationDefaults.CurrentPlatform()).Limit);

            if (Interlocked.CompareExchange(ref _ownBudget, created, null) is { } winner)
            {
                created.Dispose();

                return winner;
            }

            return created;
        }

        /// <summary>
        /// The budget a cache of this instance is made against, registering the instance with it so
        /// that it drops its caches when the budget ends.
        /// </summary>
        private Fonts.Rasterization.GlyphCacheBudget BudgetForNewCache()
        {
            var budget = CacheBudget;

            if (Interlocked.Exchange(ref _cachesBudget, budget) != budget)
            {
                budget.Bind(this);
            }

            return budget;
        }

        /// <summary>
        /// Removes the masks of <paramref name="typeface"/> from the atlases of several typefaces
        /// of the budget its caches were made against, the budget the contexts that placed them
        /// drew for; of the current application's when it made none.
        /// </summary>
        private static void RetireFromSharedAtlases(GlyphTypeface? typeface)
        {
            if (typeface is not null && Volatile.Read(ref typeface._maskOwnerId) is var owner and not 0 &&
                (typeface._cachesBudget ?? typeface._cacheBudget ??
                 GlyphRasterizationContext.Current?.Budget) is { } budget)
            {
                budget.RetireEverywhere(owner);
            }
        }

        /// <summary>
        /// Drops the caches this instance made against <paramref name="budget"/>, which ends with
        /// its application; the next draw makes them again against the budget current then.
        /// Payloads are unlinked, never disposed, so runs drawing from them keep what they hold.
        /// </summary>
        internal void DropGlyphCaches(Fonts.Rasterization.GlyphCacheBudget budget)
        {
            if (Interlocked.CompareExchange(ref _cachesBudget, null, budget) != budget)
            {
                return;
            }

            Interlocked.CompareExchange(ref _cacheBudget, null, budget);
            ReleaseGlyphCaches();
        }

        private GlyphCache GetOrCreateGlyphCache()
        {
            var created = new GlyphCache(retainBounds: RetainsGlyphBounds, budgetBytes: int.MaxValue,
                budget: BudgetForNewCache());

            // First publisher wins; later racers reuse it.
            return Interlocked.CompareExchange(ref _glyphCache, created, null) ?? created;
        }

        /// <summary>
        /// The rasterized-mask cache used by the managed text rasterization path — the sibling
        /// of the outline cache, keyed by (glyph, scale bucket, phase, mode, simulation). Created
        /// on first use; a variation clone caches masks at its own variation point like every
        /// other per-instance cache here. A simulated variant uses its unsimulated face's cache:
        /// the key carries the simulation, and everything before it is the unsimulated glyph's.
        /// </summary>
        internal Fonts.Rasterization.GlyphMaskCache MaskCache =>
            FontSimulations != FontSimulations.None
                ? UnsimulatedTypeface.MaskCache
                : _glyphMaskCache ?? GetOrCreateGlyphMaskCache();

        /// <summary>
        /// The storage of transformed glyph masks on GPU contexts: A8 atlas pages the backend
        /// draws batched runs from. Its budget is the mask cache's, so moving transformed masks
        /// from the cache into the atlas does not change how much this typeface may retain. A
        /// simulated variant uses its unsimulated face's atlas, as it does the mask cache.
        /// </summary>
        internal Fonts.Rasterization.GlyphMaskAtlas MaskAtlas =>
            FontSimulations != FontSimulations.None
                ? UnsimulatedTypeface.MaskAtlas
                : _glyphMaskAtlas ?? GetOrCreateGlyphMaskAtlas();

        /// <summary>
        /// The process-unique id that tells this typeface's glyph masks apart from those of other
        /// typefaces in an atlas they share. Assigned on first use and never reused, so a mask of
        /// a dropped typeface can never be read for another. A simulated variant uses its
        /// unsimulated face's id, as it does the mask cache; a variation instance has its own.
        /// </summary>
        internal int MaskOwnerId
        {
            get
            {
                if (FontSimulations != FontSimulations.None)
                {
                    return UnsimulatedTypeface.MaskOwnerId;
                }

                var id = Volatile.Read(ref _maskOwnerId);

                if (id != 0)
                {
                    return id;
                }

                var created = Interlocked.Increment(ref s_lastMaskOwnerId);

                return Interlocked.CompareExchange(ref _maskOwnerId, created, 0) is var raced && raced != 0
                    ? raced
                    : created;
            }
        }

        /// <summary>
        /// The vertical grid-fit zones for the mask pipeline, measured lazily once. A benign
        /// create race hands identical zones to whichever instance wins.
        /// </summary>
        internal Fonts.Rasterization.VerticalGridFit GridFit =>
            FontSimulations != FontSimulations.None
                ? UnsimulatedTypeface.GridFit
                : _verticalGridFit ??= Fonts.Rasterization.VerticalGridFit.Create(this);

        /// <summary>
        /// Font-wide standard stroke widths for the mask pipeline's width unification,
        /// measured lazily once. A benign create race hands identical values to whichever
        /// instance wins.
        /// </summary>
        internal Fonts.Rasterization.StemWidthTable StemWidths =>
            FontSimulations != FontSimulations.None
                ? UnsimulatedTypeface.StemWidths
                : _stemWidthTable ??= Fonts.Rasterization.StemWidthTable.Create(this);

        /// <summary>
        /// The font's grid-fitting policy table, <see cref="Fonts.Tables.GaspTable.Empty"/>
        /// when absent or malformed. Same benign create race as <see cref="StemWidths"/>.
        /// </summary>
        internal Fonts.Tables.GaspTable Gasp =>
            FontSimulations != FontSimulations.None
                ? UnsimulatedTypeface.Gasp
                : _gaspTable ??= Fonts.Tables.GaspTable.Load(this);

        /// <summary>
        /// The raw TrueType hinting programs (fpgm/prep/cvt),
        /// <see cref="Fonts.Rasterization.TrueType.TrueTypeProgramTables.Empty"/> for fonts
        /// without glyf outlines (the programs are meaningless for CFF) or without the tables.
        /// Same benign create race as <see cref="StemWidths"/>.
        /// </summary>
        internal Fonts.Rasterization.TrueType.TrueTypeProgramTables ProgramTables =>
            FontSimulations != FontSimulations.None
                ? UnsimulatedTypeface.ProgramTables
                : _programTables ??= _glyfTable is null
                    ? Fonts.Rasterization.TrueType.TrueTypeProgramTables.Empty
                    : Fonts.Rasterization.TrueType.TrueTypeProgramTables.Load(this);

        /// <summary>
        /// Whether the font carries TrueType hinting worth running: glyf outlines plus real
        /// program machinery (a font program or control values). A stray prep alone marks a
        /// modern unhinted export and keeps the auto-hinter.
        /// </summary>
        internal bool HasTrueTypeHinting => _glyfTable is not null && ProgramTables.HasHintingMachinery;

        /// <summary>
        /// Whether the font's hinting programs run at whole pixel sizes only: head.flags bit 3
        /// ("force ppem to integer values") on a font with bytecode hinting. Its programs are
        /// written for whole sizes, and FreeType (tt_size_reset) and DirectWrite hint and draw it
        /// at the rounded ppem, so its grid-fitted glyphs change shape only where the rounded
        /// size changes instead of restructuring between fractional sizes inside one ppem.
        /// </summary>
        internal bool HintsAtWholePixelsPerEm => _forcesIntegerPpem && HasTrueTypeHinting;

        /// <summary>
        /// The scale bucket a grid-fitted upright glyph mask for <paramref name="scaleQ"/> is
        /// hinted and rasterized at: the rounded ppem for a font that
        /// <see cref="HintsAtWholePixelsPerEm"/>, so every fractional size of one rounded ppem
        /// shares one mask, otherwise <paramref name="scaleQ"/> itself. Layout and glyph positions
        /// never use the result, only the glyph image does. Unhinted and transformed masks keep
        /// the exact size.
        /// </summary>
        internal ushort GetHintedScaleQ(ushort scaleQ)
            => HintsAtWholePixelsPerEm ? RoundToWholePixelsPerEm(scaleQ) : scaleQ;

        /// <summary>
        /// The scale bucket of the ppem <paramref name="scaleQ"/> rounds to, half up as FreeType
        /// rounds a 26.6 size to its integer ppem, and at least one pixel.
        /// </summary>
        internal static ushort RoundToWholePixelsPerEm(ushort scaleQ)
        {
            const int quantum = (int)Fonts.Rasterization.GlyphMaskKey.ScaleQuantum;

            var ppem = Math.Max(1, (scaleQ + quantum / 2) / quantum);

            return (ushort)Math.Min(ppem * quantum, ushort.MaxValue / quantum * quantum);
        }

        // Populated on the render thread like the other per-size caches.
        private Fonts.Rasterization.TrueType.TrueTypeHinterCache? _trueTypeHinters;

        /// <summary>The number of bytecode hinters kept, one per quantized size and render class.</summary>
        internal int TrueTypeHinterCount => _trueTypeHinters?.Count ?? 0;

        /// <summary>
        /// The bytecode hinter for the given quantized size and mask mode, null when the
        /// font is ineligible or its programs faulted at this size (memoised, so a broken
        /// prep costs one attempt). <paramref name="strong"/> asks for the hinter Strong text
        /// runs its complete program on, which tells the programs they run on the classic v35
        /// engine; Light grayscale and LCD text gets the v40 one.
        /// </summary>
        /// <remarks>
        /// A simulated variant hints through its unsimulated face: the simulation is applied
        /// to the fitted outline, and the side bearings the hinter reads for its phantom
        /// points must be those of the real glyph, not of the emboldened or slanted box.
        /// </remarks>
        internal Fonts.Rasterization.TrueType.TrueTypeGlyphHinter? GetTrueTypeHinter(
            ushort scaleQ, Fonts.Rasterization.GlyphMaskMode mode, bool strong = false)
        {
            if (FontSimulations != FontSimulations.None)
            {
                return UnsimulatedTypeface.GetTrueTypeHinter(scaleQ, mode, strong);
            }

            if (!HasTrueTypeHinting)
            {
                return null;
            }

            // A whole-ppem font's size state is the rounded size's: its scale, control values
            // and outline follow the ppem its programs see, so 15.375 px hints exactly as 15 px.
            if (_forcesIntegerPpem)
            {
                scaleQ = RoundToWholePixelsPerEm(scaleQ);
            }

            var hinters = _trueTypeHinters ?? GetOrCreateTrueTypeHinters();

            return hinters.Get(scaleQ, GetTrueTypeRenderClass(mode, strong), this);
        }

        /// <summary>
        /// The render class a mask build hints under: bi-level text runs the classic engine on
        /// both axes, Strong grayscale and LCD text runs it for y, and Light text runs v40.
        /// </summary>
        private static Fonts.Rasterization.TrueType.TrueTypeRenderClass GetTrueTypeRenderClass(
            Fonts.Rasterization.GlyphMaskMode mode, bool strong)
            => mode switch
            {
                Fonts.Rasterization.GlyphMaskMode.Aliased => Fonts.Rasterization.TrueType.TrueTypeRenderClass.Aliased,
                _ when strong => Fonts.Rasterization.TrueType.TrueTypeRenderClass.ClassicGrayscale,
                Fonts.Rasterization.GlyphMaskMode.Subpixel => Fonts.Rasterization.TrueType.TrueTypeRenderClass.Subpixel,
                _ => Fonts.Rasterization.TrueType.TrueTypeRenderClass.Grayscale,
            };

        private Fonts.Rasterization.TrueType.TrueTypeHinterCache GetOrCreateTrueTypeHinters()
        {
            var created = new Fonts.Rasterization.TrueType.TrueTypeHinterCache(BudgetForNewCache(), TrueTypeHinterBytes);

            return Interlocked.CompareExchange(ref _trueTypeHinters, created, null) ?? created;
        }

        private long _trueTypeHinterBytes;

        /// <summary>
        /// The memory one bytecode hinter of this typeface holds, as charged to the glyph cache
        /// budget: control values and storage twice (the pristine copy and the working copy a
        /// glyph program writes), the interpreter stack, pristine and working twilight points,
        /// and a fixed allowance for the call stack, loader and glyph zones. The tables are the
        /// same at every size, so the estimate is too.
        /// </summary>
        internal long TrueTypeHinterBytes
        {
            get
            {
                if (_trueTypeHinterBytes == 0)
                {
                    var maxp = Fonts.Tables.MaxpTable.Load(this);
                    const int bytesPerTwilightPoint = 6 * 4 + 1;

                    _trueTypeHinterBytes = 4096 +
                        4L * (2L * ProgramTables.ControlValueCount + 2L * maxp.MaxStorage + maxp.MaxStackElements) +
                        2L * bytesPerTwilightPoint * maxp.MaxTwilightPoints;
                }

                return _trueTypeHinterBytes;
            }
        }

        internal Fonts.Rasterization.TrueType.TrueTypeGlyphHinter? CreateTrueTypeHinter(
            ushort scaleQ, Fonts.Rasterization.TrueType.TrueTypeRenderClass renderClass)
        {
            var maxp = Fonts.Tables.MaxpTable.Load(this);

            // cvar adjusts the unscaled CVT per instance; the deltas depend only on the
            // active coordinates, so all of this instance's size states share them.
            int[]? cvtDeltas = null;

            if (_activeCoords is not null && _cvarTable is not null)
            {
                cvtDeltas = _cvarTable.TryComputeDeltas(_activeCoords, ProgramTables.ControlValues.Length / 2);
            }

            // The scale bucket is eighths of a pixel per em; 26.6 is exactly eight times it.
            var state = Fonts.Rasterization.TrueType.TrueTypeSizeState.Create(
                ProgramTables,
                Metrics.DesignEmHeight,
                scaleQ * 8,
                maxp.MaxStorage,
                maxp.MaxFunctionDefs,
                maxp.MaxInstructionDefs,
                maxp.MaxStackElements,
                maxp.MaxTwilightPoints,
                renderClass,
                isVariation: _activeCoords is not null,
                cvtDeltasFdot6: cvtDeltas);

            if (!state.IsValid)
            {
                return null;
            }

            // The phantom points start from hmtx, with HVAR's advance delta when the font has it;
            // without HVAR the hinter applies gvar's phantom deltas itself, as the reference does.
            return new Fonts.Rasterization.TrueType.TrueTypeGlyphHinter(
                state,
                _glyfTable!,
                _gvarTable,
                _activeCoords,
                TryGetHintingHorizontalMetrics,
                verticalAdvance: Metrics.DesignEmHeight,
                varyHorizontalPhantoms: _hvarTable is null,
                varyVerticalPhantoms: _vvarTable is null);
        }

        /// <summary>
        /// A glyph's hmtx left side bearing and advance width, the advance varied by HVAR when the
        /// font has it: the inputs the TrueType hinter builds its phantom points from.
        /// </summary>
        private bool TryGetHintingHorizontalMetrics(int glyphIndex, out int leftSideBearing, out int advanceWidth)
        {
            leftSideBearing = 0;
            advanceWidth = 0;

            if (_hmTable is null || !_hmTable.TryGetMetrics((ushort)glyphIndex, out var metric))
            {
                return false;
            }

            leftSideBearing = metric.LeftSideBearing;
            advanceWidth = metric.AdvanceWidth;

            if (_hvarTable is not null && _hvarRegionScalers is not null &&
                _hvarTable.TryGetAdvanceDeltaWithScalers(glyphIndex, _hvarRegionScalers, out var delta))
            {
                advanceWidth = ApplyAdvanceDelta(metric.AdvanceWidth, delta);
            }

            return true;
        }

        /// <summary>The TrueType outline table, when the font carries glyf outlines.</summary>
        internal Fonts.Tables.Glyf.GlyfTable? GlyfTable => _glyfTable;

        /// <summary>
        /// The variation inputs the outline walkers use: the gvar table and this instance's
        /// normalized coordinates, empty when unvaried.
        /// </summary>
        internal Fonts.Tables.Variation.GvarTable? GvarTable => _gvarTable;

        internal ReadOnlySpan<float> ActiveVariationCoordinates =>
            _gvarTable is not null && _activeCoords is not null ? _activeCoords : default;

        /// <summary>
        /// The colour masks of COLR v1 glyphs used by the managed text rasterization path: each
        /// glyph's paint graph rasterized into premultiplied BGRA per scale bucket and phase.
        /// Created on first use, per instance like <see cref="MaskCache"/>; a simulated variant
        /// uses its unsimulated face's, since colour glyphs are never simulated.
        /// </summary>
        internal Fonts.Rasterization.GlyphMaskCache<Fonts.Rasterization.ColorGlyphMaskKey> ColorMaskCache =>
            FontSimulations != FontSimulations.None
                ? UnsimulatedTypeface.ColorMaskCache
                : _colorMaskCache ?? GetOrCreateColorMaskCache();

        /// <summary>
        /// The backend images of this typeface's colour masks, for transformed draws that cannot
        /// write the surface directly. Created on first use; a simulated variant uses its
        /// unsimulated face's, as for <see cref="ColorMaskCache"/>.
        /// </summary>
        internal Fonts.Rasterization.ColorFallbackImageCache ColorFallbackImages =>
            FontSimulations != FontSimulations.None
                ? UnsimulatedTypeface.ColorFallbackImages
                : _colorFallbackImages ?? GetOrCreateColorFallbackImages();

        private Fonts.Rasterization.ColorFallbackImageCache GetOrCreateColorFallbackImages()
        {
            var created = new Fonts.Rasterization.ColorFallbackImageCache(BudgetForNewCache());

            return Interlocked.CompareExchange(ref _colorFallbackImages, created, null) ?? created;
        }

        private Fonts.Rasterization.GlyphMaskCache<Fonts.Rasterization.ColorGlyphMaskKey> GetOrCreateColorMaskCache()
        {
            var created = new Fonts.Rasterization.GlyphMaskCache<Fonts.Rasterization.ColorGlyphMaskKey>(BudgetForNewCache());

            return Interlocked.CompareExchange(ref _colorMaskCache, created, null) ?? created;
        }

        private Fonts.Rasterization.GlyphMaskCache GetOrCreateGlyphMaskCache()
        {
            var created = new Fonts.Rasterization.GlyphMaskCache(BudgetForNewCache());

            return Interlocked.CompareExchange(ref _glyphMaskCache, created, null) ?? created;
        }


        private Fonts.Rasterization.GlyphMaskAtlas GetOrCreateGlyphMaskAtlas()
        {
            var created = new Fonts.Rasterization.GlyphMaskAtlas(BudgetForNewCache(), perTypeface: true);

            return Interlocked.CompareExchange(ref _glyphMaskAtlas, created, null) ?? created;
        }

        /// <summary>
        /// The per-instance glyph payload cache, or <c>null</c> until the first glyph needs ink bounds
        /// or an outline. Exposed internally only so tests can assert cache lifecycle (e.g. that the
        /// cache survives disposal, since its payloads can outlive the typeface).
        /// </summary>
        internal GlyphCache? GlyphCache => _glyphCache;

        /// <summary>
        /// Gets the vector-outline technology this typeface's glyphs use.
        /// </summary>
        /// <remarks>
        /// <see cref="GetGlyphOutline(ushort)"/> produces geometry for <see cref="GlyphOutlineType.TrueType"/>,
        /// <see cref="GlyphOutlineType.Cff"/>, <see cref="GlyphOutlineType.Cff2"/> and
        /// <see cref="GlyphOutlineType.Hvgl"/> fonts; for
        /// <see cref="GlyphOutlineType.None"/> (bitmap-strike or SVG-only fonts) it returns <c>null</c>.
        /// Lets callers — e.g. a backend that drives a glyph run from outlines — decide up front whether
        /// outlines are available without probing individual glyphs.
        /// </remarks>
        public GlyphOutlineType OutlineType =>
            _glyfTable is not null ? GlyphOutlineType.TrueType
            : _cff2Table is not null ? GlyphOutlineType.Cff2
            : _cffTable is not null ? GlyphOutlineType.Cff
            : _hvglTable is not null ? GlyphOutlineType.Hvgl
            : GlyphOutlineType.None;

        /// <summary>
        /// Retrieves a color-glyph drawing for the specified glyph using the font's default drawing
        /// options, if the font provides one. Equivalent to passing <c>null</c> options to
        /// <see cref="GetGlyphDrawing(ushort, GlyphDrawingOptions?)"/>.
        /// </summary>
        /// <param name="glyphIndex">The identifier of the glyph to retrieve.</param>
        public IGlyphDrawing? GetGlyphDrawing(ushort glyphIndex) => GetGlyphDrawing(glyphIndex, null);

        /// <summary>
        /// Retrieves a color-glyph drawing for the specified glyph, if the font provides one.
        /// </summary>
        /// <remarks>
        /// Returns a COLR v1 paint-graph drawing when the font has a v1 record for the glyph,
        /// falls back to a COLR v0 layer drawing when only v0 data is available, and returns
        /// <c>null</c> for outline-only glyphs. Callers should fall back to
        /// <see cref="GetGlyphOutline"/> when this returns <c>null</c>. The drawing's layer outlines do
        /// not include <see cref="FontSimulations"/>.
        /// </remarks>
        /// <param name="glyphIndex">The identifier of the glyph to retrieve.</param>
        /// <param name="options">
        /// Optional drawing options; <c>null</c> is equivalent to <see cref="GlyphDrawingOptions.Default"/>.
        /// <see cref="GlyphDrawingOptions.PaletteIndex"/> selects the CPAL palette the drawing resolves
        /// its colours with; an index the font does not define falls back to the font's default
        /// palette (0). <see cref="GlyphDrawingOptions.PixelSize"/> is reserved for bitmap strikes and
        /// has no effect yet.
        /// </param>
        /// <returns>
        /// An <see cref="IGlyphDrawing"/> for the glyph, or <c>null</c> when no color
        /// drawing is available. Variable-font axis configuration is taken from the typeface
        /// instance itself; to render at a different variation point, obtain a separately
        /// configured <see cref="GlyphTypeface"/> from the font collection.
        /// </returns>
        public IGlyphDrawing? GetGlyphDrawing(ushort glyphIndex, GlyphDrawingOptions? options)
        {
            if (glyphIndex >= GlyphCount)
            {
                return null;
            }

            // Colour glyphs are drawn from their layers' design outlines; simulating a colour glyph
            // is up to the renderer that draws the drawing.
            if (FontSimulations != FontSimulations.None)
            {
                return UnsimulatedTypeface.GetGlyphDrawing(glyphIndex, options);
            }

            // Probe the colour-glyph kind up front so plain outline glyphs (the bulk of a text run)
            // never create a colour-cache entry. A v1 record wins over v0 layers for the same glyph;
            // COLR wins over bitmap strikes.
            if (_colrTable is null || _cpalTable is null ||
                !((_colrTable.HasV1Data && _colrTable.TryGetBaseGlyphV1Record(glyphIndex, out _)) ||
                  _colrTable.HasColorLayers(glyphIndex)))
            {
                // Bitmap strikes: when the font carries an image for the glyph and a decoder is
                // available, hand out a bitmap drawing (record-time path; the mask renderer
                // composes strikes server-side without ever coming here). PixelSize selects the
                // strike; without it the largest strike wins — best quality, callers downscale —
                // among the strikes that hold an image for the glyph.
                if (BitmapSource is { } bitmapSource && BitmapGlyphDecoder is { } bitmapDecoder)
                {
                    var strike = bitmapSource.SelectStrike(options?.PixelSize ?? int.MaxValue, glyphIndex);

                    if (bitmapSource.TryGetPlacement(strike, glyphIndex, bitmapDecoder, out var placement))
                    {
                        return new BitmapGlyphDrawing(this, placement, strike.PpemY);
                    }
                }

                return null;   // outline-only glyph, caller should use GetGlyphOutline()
            }

            // A foreground-substituting drawing (CPAL 0xFFFF entries follow the text color) is
            // built uncached: the drawing cache keys by (glyph, palette) only, and widening every
            // key for the rare foreground-tinted glyph costs more than a per-record parse.
            // A paint graph that cannot be built falls through to the cached drawing, which then
            // uses the glyph's v0 layers if it has any.
            if (options?.Foreground is { } fg &&
                _colrTable.HasV1Data && _colrTable.TryGetBaseGlyphV1Record(glyphIndex, out var v1Record) &&
                CreateColorGlyphV1Drawing(glyphIndex, v1Record, NormalizePaletteIndex(options), fg) is { } tinted)
            {
                return tinted;
            }

            // Normalize the palette before keying the cache, so every out-of-range request shares the
            // default palette's entry instead of minting one junk entry per bogus index.
            var palette = NormalizePaletteIndex(options);

            // Cache the drawing per instance and per (glyph, palette): building it parses the whole
            // paint graph (v1), which is wasteful to repeat per call. The drawing re-fetches its layer
            // outlines on every Draw, so it is recorded as a GlyphPayloadKind.ColorDrawing that pins
            // its layer entries (creating absent ones, which then arrive pre-pinned when built) and
            // keeps them warm by recency. The build delegate is cached to keep hits alloc-free.
            var cache = _glyphCache ?? GetOrCreateGlyphCache();
            var entry = cache.GetColorEntry(glyphIndex, palette);

            return (IGlyphDrawing?)cache.GetOrBuildDrawing(entry, _buildColorDrawing ??= BuildColorDrawingEntry);
        }

        /// <summary>
        /// The colour drawing of <paramref name="glyphIndex"/> (the one
        /// <see cref="GetGlyphDrawing(ushort, GlyphDrawingOptions?)"/> returns for
        /// <paramref name="options"/>) recorded once for replay, or <c>null</c> when the glyph has no
        /// colour drawing. Draws of the same glyph and palette share one recording; a foreground
        /// gets a recording of its own only when the paint resolves the CPAL foreground sentinel.
        /// <see cref="GlyphDrawingOptions.PixelSize"/> is not part of the key: the recording holds
        /// the drawing made without it.
        /// </summary>
        internal Fonts.ColorGlyphRecording? GetGlyphRecording(ushort glyphIndex, GlyphDrawingOptions? options)
        {
            if (glyphIndex >= GlyphCount)
            {
                return null;
            }

            // Colour glyphs are never simulated, so their recordings live with the unsimulated face.
            if (FontSimulations != FontSimulations.None)
            {
                return UnsimulatedTypeface.GetGlyphRecording(glyphIndex, options);
            }

            var palette = _cpalTable is null ? (ushort)0 : NormalizePaletteIndex(options);
            var cache = _glyphCache ?? GetOrCreateGlyphCache();
            var build = _buildColorRecording ??= BuildColorRecordingEntry;
            var recording = (Fonts.ColorGlyphRecording?)cache.GetOrBuildDrawing(
                cache.GetRecordingEntry(glyphIndex, palette, null), build);

            if (recording is null || !recording.UsesForeground || options?.Foreground is not { } foreground)
            {
                return recording;
            }

            return (Fonts.ColorGlyphRecording?)cache.GetOrBuildDrawing(
                cache.GetRecordingEntry(glyphIndex, palette, foreground), build);
        }

        /// <summary>
        /// Whether <see cref="GetGlyphDrawing(ushort, GlyphDrawingOptions?)"/> hands out a drawing for
        /// <paramref name="glyphIndex"/>, answered from the tables without building a drawing or
        /// decoding a strike image. A strike image counts while a decoder is registered, so an image
        /// that then fails to decode draws nothing.
        /// </summary>
        internal bool HasGlyphDrawing(ushort glyphIndex) => HasColrDrawing(glyphIndex) || IsBitmapGlyph(glyphIndex);

        /// <summary>
        /// Whether the colour drawing of <paramref name="glyphIndex"/> is a strike image: no COLR
        /// drawing, a strike that carries an image for the glyph and a registered decoder. Answered
        /// without decoding.
        /// </summary>
        internal bool IsBitmapGlyph(ushort glyphIndex)
            => glyphIndex < GlyphCount && !HasColrDrawing(glyphIndex) &&
               (BitmapSource?.HasGlyphImage(glyphIndex) ?? false) &&
               BitmapGlyphDecoder is not null;

        // The probe GetGlyphDrawing runs before it builds a COLR drawing; a v1 record wins over v0
        // layers, and COLR wins over strike images.
        private bool HasColrDrawing(ushort glyphIndex)
            => glyphIndex < GlyphCount && _colrTable is not null && _cpalTable is not null &&
               ((_colrTable.HasV1Data && _colrTable.TryGetBaseGlyphV1Record(glyphIndex, out _)) ||
                _colrTable.HasColorLayers(glyphIndex));

        /// <summary>
        /// The recording of bitmap glyph <paramref name="glyphIndex"/> (see <see cref="IsBitmapGlyph"/>)
        /// for <paramref name="pixelsPerEmQ"/> device pixels per em on the
        /// <see cref="Fonts.Rasterization.GlyphMaskKey.ScaleQuantum"/> grid, or <c>null</c> when no
        /// strike image decodes. It draws the image of the smallest strike at or above that size,
        /// filtered to it, in whole pixels of that size relative to the pen, so a draw that places the
        /// pen on a device pixel copies its texels. Draws at the same size share one recording.
        /// </summary>
        internal Fonts.ColorGlyphRecording? GetBitmapGlyphRecording(ushort glyphIndex, ushort pixelsPerEmQ)
        {
            if (glyphIndex >= GlyphCount || pixelsPerEmQ == 0)
            {
                return null;
            }

            if (FontSimulations != FontSimulations.None)
            {
                return UnsimulatedTypeface.GetBitmapGlyphRecording(glyphIndex, pixelsPerEmQ);
            }

            var cache = _glyphCache ?? GetOrCreateGlyphCache();

            return (Fonts.ColorGlyphRecording?)cache.GetOrBuildDrawing(
                cache.GetBitmapRecordingEntry(glyphIndex, pixelsPerEmQ),
                _buildBitmapRecording ??= BuildBitmapRecordingEntry);
        }

        private Func<GlyphCacheEntry, BuiltGeometry>? _buildBitmapRecording;

        /// <summary>
        /// Builds a bitmap glyph's recording payload: the strike image placed and sized the way the
        /// managed mask path composes it at the same size, scaled with
        /// <see cref="Fonts.Rasterization.BitmapGlyphScaler"/> unless the strike has that size. The
        /// recording holds the only copy of the scaled texels, so they are charged to the entry.
        /// </summary>
        private unsafe BuiltGeometry BuildBitmapRecordingEntry(GlyphCacheEntry entry)
        {
            var empty = new BuiltGeometry(null, 0, GlyphPayloadKind.ColorRecording, Array.Empty<ushort>(), default,
                hasBounds: false);

            if (BitmapSource is not { } source || BitmapGlyphDecoder is not { } decoder)
            {
                return empty;
            }

            var pixelsPerEm = entry.Key.PixelsPerEmQ / Fonts.Rasterization.GlyphMaskKey.ScaleQuantum;
            var strike = source.SelectStrike(pixelsPerEm, entry.Glyph);

            if (!source.TryGetPlacement(strike, entry.Glyph, decoder, out var placement))
            {
                return empty;
            }

            var image = placement.Bitmap;
            var strikeScale = pixelsPerEm / strike.PpemY;
            var width = Math.Max(1, (int)MathF.Round(image.Width * strikeScale));
            var height = Math.Max(1, (int)MathF.Round(image.Height * strikeScale));
            var left = (int)MathF.Round(placement.Left * strikeScale);
            var top = (int)MathF.Round(placement.Top * strikeScale);
            var texels = image.Bgra;

            if (width != image.Width || height != image.Height)
            {
                texels = new byte[width * height * 4];
                Fonts.Rasterization.BitmapGlyphScaler.Scale(image, width, height, texels);
            }

            Imaging.Bitmap bitmap;

            fixed (byte* pixels = texels)
            {
                // The Bitmap constructor copies, so the pinned array may go out of scope.
                bitmap = new Imaging.Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, (nint)pixels,
                    new PixelSize(width, height), new Vector(96, 96), width * 4);
            }

            Rendering.Composition.DrawingRecording recording;

            try
            {
                recording = Rendering.Composition.DrawingRecording.Create(context =>
                    context.DrawImage(bitmap, new Rect(0, 0, width, height), new Rect(left, top, width, height)));
            }
            finally
            {
                // The recording holds its own bitmap reference.
                bitmap.Dispose();
            }

            var stream = recording.Stream!;
            var cost = RecordingBaseCost + stream.OpcodeLength + stream.ResourceCount * RecordingResourceCost +
                       width * height * 4;

            return new BuiltGeometry(new Fonts.ColorGlyphRecording(recording, usesForeground: false), cost,
                GlyphPayloadKind.ColorRecording, Array.Empty<ushort>(), default, hasBounds: false);
        }

        private Func<GlyphCacheEntry, BuiltGeometry>? _buildColorRecording;

        // A recording's own bytes: its opcodes plus the brushes, outline and bitmap references it
        // holds. The layer outlines themselves stay charged on their own (pinned) entries.
        private const int RecordingBaseCost = 256;
        private const int RecordingResourceCost = 96;

        /// <summary>
        /// Builds the colour-recording payload: the glyph's colour drawing, recorded at the local
        /// origin exactly as a live draw emits it. Keys without a foreground record the drawing
        /// <see cref="GetGlyphDrawing(ushort, GlyphDrawingOptions?)"/> returns for the palette and
        /// note whether its paint uses the foreground sentinel; keys with one are only requested for
        /// such paints, and record a v1 drawing resolved with that foreground.
        /// </summary>
        private BuiltGeometry BuildColorRecordingEntry(GlyphCacheEntry entry)
        {
            var key = entry.Key;
            var glyphIndex = entry.Glyph;
            IGlyphDrawing? drawing = null;
            var dependencies = Array.Empty<ushort>();
            var usesForeground = false;

            if (key.HasForeground)
            {
                if (_colrTable is { HasV1Data: true } colr && _cpalTable is not null &&
                    colr.TryGetBaseGlyphV1Record(glyphIndex, out var record))
                {
                    var v1 = CreateColorGlyphV1Drawing(glyphIndex, record, entry.Palette,
                        Color.FromUInt32(key.Foreground));

                    if (v1 is not null)
                    {
                        drawing = v1;
                        dependencies = v1.Dependencies;
                        usesForeground = true;
                    }
                }
            }
            else
            {
                drawing = GetGlyphDrawing(glyphIndex,
                    entry.Palette == 0 ? null : new GlyphDrawingOptions { PaletteIndex = entry.Palette });

                switch (drawing)
                {
                    case ColorGlyphV1Drawing v1:
                        dependencies = v1.Dependencies;
                        usesForeground = v1.UsesForeground;
                        break;
                    case ColorGlyphDrawing:
                        dependencies = CollectColorLayerDependencies(glyphIndex);
                        break;
                }
            }

            if (drawing is null)
            {
                return new BuiltGeometry(null, 0, GlyphPayloadKind.ColorRecording, Array.Empty<ushort>(), default,
                    hasBounds: false);
            }

            Rendering.Composition.DrawingRecording recording;

            try
            {
                recording = Rendering.Composition.DrawingRecording.Create(context => drawing.Draw(context, default));
            }
            finally
            {
                // A bitmap drawing is made per request; the recording holds its own bitmap reference.
                (drawing as IDisposable)?.Dispose();
            }

            var stream = recording.Stream!;
            var cost = RecordingBaseCost + stream.OpcodeLength + stream.ResourceCount * RecordingResourceCost;

            return new BuiltGeometry(new Fonts.ColorGlyphRecording(recording, usesForeground), cost,
                GlyphPayloadKind.ColorRecording, dependencies, default, hasBounds: false);
        }

        private GlyphTypeface UnsimulatedTypeface
        {
            get
            {
                // A variant of a face created with simulations derives from that face, so it
                // reaches the unsimulated face through it and shares that face's caches.
                if (_simulationSource is { } source)
                {
                    return source.FontSimulations == FontSimulations.None ? source : source.UnsimulatedTypeface;
                }

                return _unsimulatedTypeface ??
                       Interlocked.CompareExchange(ref _unsimulatedTypeface,
                           new GlyphTypeface(this, FontSimulations.None), null) ??
                       _unsimulatedTypeface!;
            }
        }

        // CPAL resolution: a request for a palette the font does not define uses the font's default
        // palette (0), matching common rasterizer behaviour. PaletteCount is a uint16, so the
        // narrowing cast is safe after the range check.
        private ushort NormalizePaletteIndex(GlyphDrawingOptions? options)
        {
            var requested = options?.PaletteIndex ?? 0;

            return requested > 0 && requested < _cpalTable!.PaletteCount ? (ushort)requested : (ushort)0;
        }

        /// <summary>
        /// Builds the colour-drawing payload for an in-range colour glyph, the cold path behind
        /// <see cref="GetGlyphDrawing(ushort, GlyphDrawingOptions?)"/>'s cache. The payload is a COLR
        /// v1 paint-graph drawing or a v0 layer drawing, resolved with the entry's (normalized) CPAL
        /// palette; <see cref="BuiltGeometry.Dependencies"/> are the layer glyphs it re-fetches on
        /// every draw, and <see cref="BuiltGeometry.Cost"/> reflects the drawing's own (small) footprint;
        /// the layer outlines are charged on their own entries.
        /// </summary>
        private BuiltGeometry BuildColorDrawingEntry(GlyphCacheEntry entry)
        {
            var glyphIndex = entry.Glyph;
            IGlyphDrawing? drawing = null;
            var dependencies = Array.Empty<ushort>();

            // A v1 record whose paint graph cannot be built yields no v1 drawing; the glyph then uses
            // its v0 layers if it has any, and otherwise has no drawing at all, so callers fall back
            // to the outline instead of drawing nothing.
            if (_colrTable!.HasV1Data && _colrTable.TryGetBaseGlyphV1Record(glyphIndex, out var record))
            {
                if (CreateColorGlyphV1Drawing(glyphIndex, record, entry.Palette, null) is { } v1)
                {
                    drawing = v1;
                    dependencies = v1.Dependencies;
                }
            }

            if (drawing is null && _colrTable.TryGetBaseGlyphRecord(glyphIndex, out _))
            {
                drawing = new ColorGlyphDrawing(this, _colrTable, _cpalTable!, glyphIndex, entry.Palette);
                dependencies = CollectColorLayerDependencies(glyphIndex);
            }

            var cost = ColorDrawingBaseCost + (dependencies.Length * ColorDrawingDependencyCost);

            return new BuiltGeometry(drawing, cost, GlyphPayloadKind.ColorDrawing, dependencies,
                default, hasBounds: false);
        }

        /// <summary>
        /// Builds the COLR v1 drawing of <paramref name="glyphIndex"/> resolved with
        /// <paramref name="palette"/> and, when given, <paramref name="foreground"/> for the CPAL
        /// foreground sentinel; <c>null</c> when the paint graph cannot be built.
        /// </summary>
        private ColorGlyphV1Drawing? CreateColorGlyphV1Drawing(ushort glyphIndex, BaseGlyphV1Record record,
            int palette, Color? foreground)
        {
            var context = new ColrContext(this, _colrTable!, _cpalTable!, palette, foreground, new ColrForegroundUse());

            return TryGetBaseGlyphV1Paint(context, record, out var paint)
                ? new ColorGlyphV1Drawing(context, glyphIndex, paint)
                : null;
        }

        // The distinct layer glyph ids of a COLR v0 colour glyph.
        private ushort[] CollectColorLayerDependencies(ushort glyphIndex)
        {
            var layers = _colrTable!.GetLayers(glyphIndex);

            if (layers.Length == 0)
            {
                return Array.Empty<ushort>();
            }

            var dependencies = new List<ushort>(layers.Length);

            foreach (var layer in layers)
            {
                if (!dependencies.Contains(layer.GlyphIndex))
                {
                    dependencies.Add(layer.GlyphIndex);
                }
            }

            return dependencies.ToArray();
        }

        /// <summary>
        /// Gets how much wider and taller, in design units, simulated bold makes a glyph; zero
        /// without it.
        /// </summary>
        /// <remarks>
        /// The renderer's fake bold is size dependent: a stroke of 1/24 em up to 9 px that narrows
        /// to 1/32 em from 36 px. Size-independent glyph data uses the widest, so bounds and
        /// outlines contain the drawn glyph at every size.
        /// </remarks>
        private double EmboldenStrength => (FontSimulations & FontSimulations.Bold) != 0
            ? Metrics.DesignEmHeight / 24.0
            : 0;

        /// <summary>
        /// Gets the shear of simulated oblique, which leans a glyph towards the end of the line.
        /// </summary>
        private Matrix SimulationTransform => (FontSimulations & FontSimulations.Oblique) != 0
            ? new Matrix(1, 0, FontSimulationConstants.ObliqueSlant, 1, 0, 0)
            : Matrix.Identity;

        private void SimulateBounds(ReadOnlySpan<ushort> glyphIndices, Span<GlyphBounds> bounds)
        {
            if (FontSimulations == FontSimulations.None)
            {
                return;
            }

            for (var i = 0; i < glyphIndices.Length; i++)
            {
                bounds[i] = SimulateBounds(glyphIndices[i], bounds[i]);
            }
        }

        /// <summary>
        /// Derives a simulated glyph's ink bounds from its unsimulated <paramref name="bounds"/>.
        /// </summary>
        /// <remarks>
        /// The bounds are the exact curve extent of the simulated outline, rounded out to whole design
        /// units and computed once per glyph: bold grows the outline by half of
        /// <see cref="EmboldenStrength"/> per side, but a mitered corner reaches further, and a sheared
        /// box overstates the ink by up to <c>ObliqueSlant</c> times the glyph height. Transforming the box is the fallback when the outline cannot be built.
        /// </remarks>
        private GlyphBounds SimulateBounds(ushort glyphIndex, GlyphBounds bounds)
        {
            // An empty glyph has no ink to embolden or slant, and colour glyphs are never
            // simulated.
            if (FontSimulations == FontSimulations.None || (bounds.Width == 0 && bounds.Height == 0) ||
                IsColorGlyph(glyphIndex))
            {
                return bounds;
            }

            if (TryGetOutlineBounds(glyphIndex, out var outlineBounds))
            {
                return outlineBounds;
            }

            double xMin = bounds.XMin, yMin = bounds.YMin, xMax = bounds.XMax, yMax = bounds.YMax;

            var outset = EmboldenStrength / 2;

            xMin -= outset;
            yMin -= outset;
            xMax += outset;
            yMax += outset;

            if ((FontSimulations & FontSimulations.Oblique) != 0)
            {
                // The shear moves points right in proportion to their height, so the bottom-left
                // and top-right corners bound the result.
                xMin += FontSimulationConstants.ObliqueSlant * yMin;
                xMax += FontSimulationConstants.ObliqueSlant * yMax;
            }

            return ToGlyphBounds(xMin, yMin, xMax, yMax);
        }

        private bool TryGetOutlineBounds(ushort glyphIndex, out GlyphBounds bounds)
        {
            bounds = default;

            if (OutlineType == GlyphOutlineType.None || glyphIndex >= GlyphCount)
            {
                return false;
            }

            var cache = _simulatedBounds;

            if (cache is null)
            {
                Interlocked.CompareExchange(ref _simulatedBounds, new long[GlyphCount], null);

                cache = _simulatedBounds!;
            }

            // Zero marks a glyph not computed yet; an empty glyph never reaches this point.
            var packed = Volatile.Read(ref cache[glyphIndex]);

            if (packed == 0)
            {
                // The exact curve extent: after the oblique shear, the extrema of round contours lie
                // between the outline's points, and the control points overshoot them.
                var context = new CurveBoundsGeometryContext();

                if (!TryBuildOutline(glyphIndex, context) || context.IsEmpty)
                {
                    return false;
                }

                bounds = context.ToGlyphBounds();

                packed = (long)(ushort)bounds.XMin | (long)(ushort)bounds.YMin << 16 |
                         (long)(ushort)bounds.XMax << 32 | (long)(ushort)bounds.YMax << 48;

                Volatile.Write(ref cache[glyphIndex], packed);
            }

            bounds = new GlyphBounds((short)packed, (short)(packed >> 16), (short)(packed >> 32), (short)(packed >> 48));

            return true;
        }

        private static GlyphBounds ToGlyphBounds(double xMin, double yMin, double xMax, double yMax)
        {
            return new GlyphBounds(
                ClampToInt16(Math.Floor(xMin)),
                ClampToInt16(Math.Floor(yMin)),
                ClampToInt16(Math.Ceiling(xMax)),
                ClampToInt16(Math.Ceiling(yMax)));

            static short ClampToInt16(double value) => (short)Math.Clamp(value, short.MinValue, short.MaxValue);
        }

        /// <summary>
        /// Retrieves the vector outline geometry for the specified glyph, in font design-unit space.
        /// </summary>
        /// <remarks>
        /// Returns <c>null</c> when the glyph ID is out of range, the font has no buildable vector
        /// outline (<see cref="OutlineType"/> is <see cref="GlyphOutlineType.None"/> — a bitmap-strike
        /// or SVG font), or the glyph data cannot be parsed (malformed font, cyclic composite,
        /// depth limit exceeded). The outline is in font design units (Y-up): apply the
        /// <c>emSize / DesignEmHeight</c> scale, the Y-flip, and the glyph position yourself — via
        /// <c>IGeometryImpl.WithTransform</c> or a drawing-context transform. Variable-font axis
        /// configuration and <see cref="FontSimulations"/> are taken from the typeface instance
        /// itself. The outline has no size, so simulated bold uses the renderer's strongest (small
        /// size) emboldening, and the outline contains the drawn glyph at every size.
        /// <para>
        /// As in TrueType rasterizers, the outline is placed with the glyph's left phantom point at
        /// x = 0. That point sits at <c>xMin - lsb</c> from the <c>glyf</c> header and <c>hmtx</c>,
        /// plus its <c>gvar</c> delta at a varied instance when the font has no <c>HVAR</c>; a
        /// composite with a USE_MY_METRICS component uses that component's point. For most glyphs
        /// the left side bearing equals xMin and the outline keeps its stored coordinates.
        /// </para>
        /// </remarks>
        /// <param name="glyphIndex">The identifier of the glyph to retrieve.</param>
        /// <returns>
        /// An immutable <see cref="IGeometryImpl"/> outline — safe to cache and share, and drawable
        /// via the <c>DrawGeometry</c> overload that takes an <see cref="IGeometryImpl"/> — or
        /// <c>null</c> when no outline is available. Returned as the lightweight platform geometry
        /// rather than a <see cref="Geometry"/> (<see cref="AvaloniaObject"/>) so it can be cached
        /// and used on the hot path; do not mutate it.
        /// </returns>
        public IGeometryImpl? GetGlyphOutline(ushort glyphIndex)
        {
            if (glyphIndex >= GlyphCount)
            {
                return null;
            }

            if (_glyfTable is null && !HasComputedGlyphBounds)
            {
                return null;
            }

            // The built outline is immutable, so memo it per glyph in the unified cache. The geometry is
            // the heavy, evictable part (the budget caps it via CLOCK eviction); building it lazily also
            // fills the entry's cheap ink box for the metrics path. Per instance, so a variation clone
            // caches at its own variation point. The build delegate is cached to keep hits alloc-free.
            var cache = _glyphCache ?? GetOrCreateGlyphCache();
            var entry = cache.GetEntry(glyphIndex);

            return (IGeometryImpl?)cache.GetOrBuildGeometry(entry, _buildGlyphGeometry ??= BuildGlyphGeometryEntry);
        }

        // Estimated bytes an outline payload retains, used as the cache eviction weight: a fixed share
        // for the managed platform geometry wrapper and the native path header, plus a per-segment
        // share for the native path's verb and points (a cubic stores three two-float points). An
        // estimate, not a measurement of native memory.
        private const int OutlineBaseCost = 96;
        private const int OutlineSegmentCost = 32;

        // A colour drawing retains only its (small) parsed paint graph / layer list; the heavy layer
        // outlines are charged on their own cache entries, so this stays modest.
        private const int ColorDrawingBaseCost = 256;
        private const int ColorDrawingDependencyCost = 16;

        /// <summary>
        /// Builds the outline geometry for an in-range glyph — the cold path behind
        /// <see cref="GetGlyphOutline"/>'s cache. The geometry is <c>null</c> for a malformed or
        /// outline-less glyph (still memoised so it is not rebuilt); <see cref="BuiltGeometry.Cost"/> is
        /// estimated from the segment count, and for CFF / CFF2 the ink box is the control-point box of
        /// the points the build emitted.
        /// </summary>
        private BuiltGeometry BuildGlyphGeometryEntry(GlyphCacheEntry entry)
        {
            var glyphIndex = entry.Glyph;
            var outline = BuildGlyphOutline(glyphIndex, out var segmentCount, out var controlBounds);
            var cost = OutlineBaseCost + (segmentCount * OutlineSegmentCost);

            var kind = GlyphPayloadKind.Outline;
            var dependencies = Array.Empty<ushort>();

            // A glyf composite is flattened into one geometry, but its components are independently
            // cacheable glyphs (e.g. 'A' inside 'Á'). Recording them lets the cache keep a component at
            // least as recently used as the composites that reference it. CFF / CFF2 have no separate
            // components, so this only fires for glyf.
            if (outline is not null && _glyfTable is not null &&
                _glyfTable.TryGetCompositeComponents(glyphIndex, out var components))
            {
                kind = GlyphPayloadKind.CompositeOutline;
                dependencies = components;
            }

            // Where the metrics path computes the ink box by interpretation (CFF / CFF2 always; a
            // non-default variable glyf instance, whose static header box is stale), the build's
            // control-point box is that ink box, so a later metrics read is a cache hit with no
            // separate interpret pass. Static / default-instance glyf bounds come from the header
            // (cheaper than this), so leave them unset here. A simulated face's outline is emboldened
            // or sheared, so its box is not the unsimulated one those paths cache.
            var bounds = default(GlyphBounds);
            var hasBounds = false;
            if (outline is not null && RetainsGlyphBounds && FontSimulations == FontSimulations.None)
            {
                bounds = controlBounds;
                hasBounds = true;
            }

            return new BuiltGeometry(outline, cost, kind, dependencies, bounds, hasBounds);
        }

        /// <summary>
        /// Builds the immutable outline geometry for an in-range glyph and reports the number of path
        /// segments emitted (the cost proxy) and the control-point box of the emitted points. Returns
        /// <c>null</c> for a malformed glyph.
        /// </summary>
        private IGeometryImpl? BuildGlyphOutline(ushort glyphIndex, out int segmentCount, out GlyphBounds controlBounds)
        {
            segmentCount = 0;
            controlBounds = default;

            // Resolved per build (a cache miss) rather than captured statically: the locator scope can
            // change in-process (e.g. headless test sessions), and a static initializer would latch the
            // first scope's interface, or poison the type if none is registered at first touch.
            var renderInterface = AvaloniaLocator.Current.GetRequiredService<IPlatformRenderInterface>();
            using var builder = renderInterface.CreateStreamGeometryBuilder();

            // Count emitted segments to estimate the payload's retained size and accumulate the
            // control-point box, without a second pass.
            var counting = new SegmentCountingGeometryContext(builder);

            // Build the outline in font design-unit space; callers apply the scale / position. The
            // resulting geometry is immutable, so it can be cached and shared.
            if (TryBuildOutline(glyphIndex, counting))
            {
                segmentCount = counting.SegmentCount;
                controlBounds = counting.GetControlBounds();
                return builder.ToGeometry();
            }

            return null;
        }

        /// <summary>
        /// Emits a glyph's outline, with this face's simulations applied, in font design-unit space.
        /// A colour glyph's outline is never simulated, like the glyph itself.
        /// </summary>
        private bool TryBuildOutline(ushort glyphIndex, IGeometryContext context)
            => FontSimulations != FontSimulations.None && IsColorGlyph(glyphIndex)
                ? TryBuildGlyphContours(glyphIndex, Matrix.Identity, context)
                : TryBuildGlyphContours(glyphIndex, SimulationTransform, context, EmboldenStrength);

        /// <summary>
        /// Builds the glyph's outline contours into an arbitrary geometry sink from whichever
        /// outline table the font carries — <c>glyf</c> (with gvar deformation at this instance's
        /// variation point), CFF or CFF2 — applying <paramref name="transform"/> to every emitted
        /// point. No render backend is involved: the sink receives raw contour commands, which is
        /// what the managed rasterization path consumes (a font-unit → device transform baked into
        /// the walk yields device-space contours directly). A positive
        /// <paramref name="emboldenStrength"/> (design units) emboldens the outline before the
        /// transform applies. Returns <c>false</c> for an out-of-range glyph, an outline-less font,
        /// or a malformed glyph the walker rejects.
        /// </summary>
        internal bool TryBuildGlyphContours(ushort glyphIndex, Matrix transform, IGeometryContext sink,
            double emboldenStrength = 0)
        {
            if (glyphIndex >= GlyphCount)
            {
                return false;
            }

            // glyf (TrueType), CFF and CFF2 (PostScript) are mutually exclusive outline formats.
            if (_glyfTable is not null)
            {
                // The active variation coords are precomputed once at clone time and stored
                // on the typeface — see _activeCoords. Static fonts and default-instance
                // lookups (where _activeCoords is null) pass an empty span and skip the
                // gvar deformation path entirely.
                ReadOnlySpan<float> glyfCoords = _gvarTable is not null && _activeCoords is not null
                    ? _activeCoords
                    : default;

                // Rasterizers place a TrueType outline so its left phantom point lands on the origin.
                if (TryGetLeftPhantomX(glyphIndex, glyfCoords, out var leftPhantomX) && leftPhantomX != 0)
                {
                    transform = Matrix.CreateTranslation(-leftPhantomX, 0) * transform;
                }

                return _glyfTable.TryBuildGlyphGeometry(glyphIndex, transform, sink, _gvarTable, glyfCoords,
                    emboldenStrength);
            }

            if (!HasComputedGlyphBounds)
            {
                return false;
            }

            // Charstrings and hvgl parts emit curves rather than points, so a bold outline is collected whole and
            // emboldened before the transform applies, the way glyf points are.
            var emboldening = emboldenStrength > 0 ? new EmboldeningGeometryContext() : null;
            IGeometryContext target = (IGeometryContext?)emboldening ?? sink;
            var targetTransform = emboldening is null ? transform : Matrix.Identity;

            bool built;
            if (_cff2Table is not null)
            {
                // CFF2 blends are intrinsic to the charstring and must be evaluated even for the
                // default instance. A null _activeCoords (source / default-instance clone) means the
                // origin — all-zero normalized coords — at which the blends yield the default master.
                Span<float> zeroCoords = stackalloc float[_fvarTable?.Axes.Length ?? 0];
                ReadOnlySpan<float> activeCoords = _activeCoords is not null ? _activeCoords : zeroCoords;

                built = _cff2Table.TryBuildGlyphGeometry(glyphIndex, targetTransform, target, activeCoords);
            }
            else if (_hvglTable is not null)
            {
                built = _hvglTable.TryBuildGlyphGeometry(glyphIndex, targetTransform, target, _activeCoords);
            }
            else
            {
                built = _cffTable!.TryBuildGlyphGeometry(glyphIndex, targetTransform, target);
            }

            if (built && emboldening is not null)
            {
                emboldening.Emit(sink, transform, emboldenStrength);
            }

            return built;
        }

        /// <summary>
        /// Derives this font's <see cref="NormalizedVariationPosition"/> from user-space
        /// settings (e.g. <c>wght = 700</c>), normalizing through the font's <c>fvar</c>
        /// and <c>avar</c> tables. Internal: normalized coordinates are font-relative, so
        /// the public API speaks user space (<see cref="FontVariationSettings"/>) and this
        /// conversion happens per font at application time.
        /// </summary>
        /// <param name="settings">
        /// Axis values in the same space the font designer exposed
        /// (<see cref="FontVariationAxis.MinimumValue"/> .. <see cref="FontVariationAxis.MaximumValue"/>).
        /// Axes the font does not declare are silently ignored; axes present in the font
        /// but absent from the settings use their default value (overridable by
        /// <paramref name="instanceIndex"/>). Pass <c>null</c> when relying entirely on a
        /// named instance.
        /// </param>
        /// <param name="instanceIndex">
        /// Optional zero-based index into <see cref="NamedInstances"/>. When provided, the
        /// instance's coordinates are used as the baseline; values in
        /// <paramref name="settings"/> override them per axis. Useful as a shorthand for
        /// "start from this preset and tweak one axis".
        /// </param>
        /// <returns>
        /// The font's normalized position. Returns
        /// <c>default(NormalizedVariationPosition)</c> when the font has no <c>fvar</c>
        /// table (static fonts) or when every axis resolves to its default value.
        /// </returns>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="instanceIndex"/> is non-null and outside the bounds of
        /// <see cref="NamedInstances"/>.
        /// </exception>
        internal NormalizedVariationPosition CreateNormalizedPosition(
            FontVariationSettings? settings,
            int? instanceIndex = null)
        {
            if (_fvarTable is null)
            {
                // Static font — no axes to normalize.
                return default;
            }

            NormalizedVariationPosition basePosition = default;

            if (instanceIndex is int idx)
            {
                if ((uint)idx >= (uint)_fvarTable.Instances.Length)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(instanceIndex),
                        idx,
                        $"Instance index must be in the range [0, {_fvarTable.Instances.Length}).");
                }

                basePosition = NormalizeUserValues(_fvarTable.Instances[idx].Coordinates);
            }

            return CreateNormalizedPosition(settings, basePosition);
        }

        /// <summary>
        /// Derives this font's <see cref="NormalizedVariationPosition"/> by starting from
        /// <paramref name="basePosition"/> and overriding it per axis with the user-space
        /// <paramref name="settings"/>.
        /// </summary>
        /// <remarks>
        /// This is the CSS order of font matching: the position chosen from weight, width and
        /// style comes first, and <c>font-variation-settings</c> overrides only the axes it names.
        /// </remarks>
        /// <param name="settings">
        /// User-space axis values; axes the font does not declare are ignored. <c>null</c> or
        /// empty keeps <paramref name="basePosition"/> unchanged.
        /// </param>
        /// <param name="basePosition">
        /// A normalized position of this font, for example the <see cref="VariationPosition"/>
        /// of a clone picked during font matching.
        /// </param>
        /// <returns>
        /// The combined normalized position; <c>default(NormalizedVariationPosition)</c> for
        /// static fonts and when every axis resolves to its default value.
        /// </returns>
        internal NormalizedVariationPosition CreateNormalizedPosition(
            FontVariationSettings? settings,
            NormalizedVariationPosition basePosition)
        {
            if (_fvarTable is null)
            {
                return default;
            }

            if (settings is null || settings.IsEmpty)
            {
                return basePosition;
            }

            var axes = _fvarTable.Axes;
            var variations = settings.Variations;

            // Skip axes that resolve to the default so the result equals
            // default(NormalizedVariationPosition) when the caller asked for the default-instance
            // point — important for cache identity at the GlyphTypeface layer
            // (WithVariation(default) returns the source).
            Dictionary<OpenTypeTag, float>? normalized = null;

            for (var i = 0; i < axes.Length; i++)
            {
                var axis = axes[i];
                var normalizedValue = basePosition.GetCoordinateOrDefault(axis.Tag);

                // The last setting for an axis wins, matching CSS declaration order.
                for (var j = variations.Length - 1; j >= 0; j--)
                {
                    if (variations[j].Tag == axis.Tag)
                    {
                        normalizedValue = NormalizeAxisValue(i, (float)variations[j].Value);
                        break;
                    }
                }

                if (normalizedValue != 0f)
                {
                    normalized ??= new Dictionary<OpenTypeTag, float>(axes.Length);
                    normalized[axis.Tag] = normalizedValue;
                }
            }

            return normalized is null ? default : NormalizedVariationPosition.FromCoordinates(normalized);
        }

        /// <summary>
        /// Normalizes a full set of user-space axis values, such as a named instance's
        /// coordinates. Axes missing from <paramref name="userValues"/> take their default.
        /// </summary>
        private NormalizedVariationPosition NormalizeUserValues(IReadOnlyDictionary<OpenTypeTag, float> userValues)
        {
            var axes = _fvarTable!.Axes;

            Dictionary<OpenTypeTag, float>? normalized = null;

            for (var i = 0; i < axes.Length; i++)
            {
                if (!userValues.TryGetValue(axes[i].Tag, out var userValue))
                {
                    continue;
                }

                var normalizedValue = NormalizeAxisValue(i, userValue);

                if (normalizedValue != 0f)
                {
                    normalized ??= new Dictionary<OpenTypeTag, float>(axes.Length);
                    normalized[axes[i].Tag] = normalizedValue;
                }
            }

            return normalized is null ? default : NormalizedVariationPosition.FromCoordinates(normalized);
        }

        /// <summary>
        /// Converts a user-space value of the axis at <paramref name="axisIndex"/> to its
        /// normalized, avar-corrected, F2Dot14-quantized coordinate.
        /// </summary>
        private float NormalizeAxisValue(int axisIndex, float userValue)
        {
            var axis = _fvarTable!.Axes[axisIndex];

            // Clamp to the axis range. fvar treats values outside [min, max] as a
            // best-effort clamp rather than an error — matches CSS and DirectWrite.
            if (userValue < axis.MinimumValue)
            {
                userValue = axis.MinimumValue;
            }
            else if (userValue > axis.MaximumValue)
            {
                userValue = axis.MaximumValue;
            }

            // Linear fvar normalization into [-1, 1] anchored at the default value.
            // The two halves of the axis (below and above default) are normalized
            // independently — this is what makes the design "default" land at 0
            // regardless of where min and max sit. The division runs in 16.16 fixed
            // point and truncates, as CoreText's does: fvar values are 16.16, and on a
            // steep avar segment the truncation decides which grid step the result
            // rounds to.
            float normalizedValue;
            if (userValue == axis.DefaultValue)
            {
                normalizedValue = 0f;
            }
            else
            {
                var range = userValue < axis.DefaultValue
                    ? axis.DefaultValue - axis.MinimumValue
                    : axis.MaximumValue - axis.DefaultValue;

                normalizedValue = range > 0f
                    ? FixedDivide(userValue - axis.DefaultValue, range)
                    : 0f;
            }

            // avar segment-map correction. Identity on axes the table doesn't cover.
            if (_avarTable is not null)
            {
                normalizedValue = _avarTable.Remap(axisIndex, normalizedValue);
            }

            // Quantize to the F2Dot14 grid (1/16384) the font binary itself uses for
            // normalized coordinates — gvar, avar and the item variation stores cannot
            // represent a finer position, so this loses nothing. It also bounds the
            // per-source variation-clone cache under animation: a swept axis lands on
            // at most 32769 distinct positions instead of one per float progress value.
            return MathF.Round(normalizedValue * 16384f) / 16384f;

            // numerator / denominator in 16.16 fixed point, truncated toward zero.
            static float FixedDivide(float numerator, float denominator)
            {
                var a = (long)Math.Round(numerator * 65536.0);
                var b = (long)Math.Round(denominator * 65536.0);

                return b == 0 ? 0f : (float)(a * 65536 / b / 65536.0);
            }
        }

        /// <summary>
        /// Returns a <see cref="GlyphTypeface"/> configured for the given user-space
        /// variation settings — the public front door for variable-font configuration.
        /// </summary>
        /// <param name="settings">
        /// The desired axis values in user space (e.g. <c>wght = 700</c>), as declared by
        /// the font's <c>fvar</c> table. Values are clamped to each axis range and axes
        /// the font does not declare are ignored. <c>null</c> or
        /// <see cref="FontVariationSettings.Empty"/> means no explicit overrides — the
        /// receiver's own position (for example the platform-derived weight of a styled
        /// match) stays in effect.
        /// </param>
        /// <param name="instanceIndex">
        /// Optional index of a named instance (see <see cref="NamedInstances"/>) to use
        /// as the base position; explicit <paramref name="settings"/> values override the
        /// instance's value per axis. A named instance defines every axis, so it replaces
        /// the receiver's position outright.
        /// </param>
        /// <returns>
        /// <c>this</c> for static fonts and for requests matching the receiver's own
        /// position; otherwise a cached or freshly-cloned typeface. Settings are
        /// normalized per font before caching, so two settings that resolve to the same
        /// position (for example two values clamped to the same axis maximum) share one
        /// clone.
        /// </returns>
        /// <remarks>
        /// <para>
        /// Composition follows CSS: explicit settings beat the receiver's current
        /// position per mentioned axis, including a mention that puts an axis back at
        /// its default, while unmentioned axes keep the receiver's position. That is
        /// what keeps a platform-styled match (Bold, <c>wght 700</c>) bold when the
        /// user only sets <c>wdth</c>.
        /// </para>
        /// <para>
        /// A clone is owned by the default-instance typeface it was created from, whichever
        /// typeface <see cref="WithVariations"/> was called on. Disposing that typeface
        /// disposes every clone, and calling <see cref="Dispose()"/> on a clone has no effect.
        /// Keep the default-instance typeface alive for as long as any clone is in use.
        /// </para>
        /// </remarks>
        /// <exception cref="ObjectDisposedException">
        /// The default-instance typeface this typeface belongs to has been disposed.
        /// </exception>
        public GlyphTypeface WithVariations(FontVariationSettings? settings, int? instanceIndex = null)
            => instanceIndex is null
                ? WithVariationOverrides(settings)
                : WithVariation(CreateNormalizedPosition(settings, instanceIndex));

        /// <summary>
        /// Returns a <see cref="GlyphTypeface"/> at this typeface's own
        /// <see cref="VariationPosition"/> with the axes named by <paramref name="settings"/>
        /// replaced, so the axes the settings leave out keep the values font matching chose.
        /// This is <see cref="WithVariations"/> without a named instance.
        /// </summary>
        internal GlyphTypeface WithVariationOverrides(FontVariationSettings? settings)
            => WithVariation(CreateNormalizedPosition(settings, _variationPosition));

        /// <summary>
        /// Returns a <see cref="GlyphTypeface"/> bound to the same underlying font face
        /// but at the specified variation point.
        /// </summary>
        /// <param name="variation">
        /// Normalized variation coordinates, typically produced by
        /// <see cref="CreateNormalizedPosition(FontVariationSettings, int?)"/>. Pass
        /// <c>default(NormalizedVariationPosition)</c> to request the default-instance
        /// typeface.
        /// </param>
        /// <returns>
        /// <para>
        /// <c>this</c> if <paramref name="variation"/> matches the receiver's
        /// <see cref="VariationPosition"/>, or if the font has no <c>fvar</c> table
        /// (a static font — variation requests are silently ignored, matching CSS
        /// behavior).
        /// </para>
        /// <para>
        /// Otherwise a cached or freshly-cloned <see cref="GlyphTypeface"/> bound to
        /// the requested variation point. Repeated calls with equal settings return
        /// the same instance.
        /// </para>
        /// </returns>
        /// <remarks>
        /// <para>
        /// Variation tracking lives on the <see cref="GlyphTypeface"/> layer. The render
        /// backend receives the varied <see cref="GlyphTypeface"/> through
        /// <see cref="IPlatformRenderInterface.CreateTypeface"/> and can read
        /// <see cref="VariationPosition"/> from it; the shaping layer
        /// (<see cref="ITextShaperTypeface"/>) participates via its own
        /// <c>WithVariation</c> override. When a backend ignores the position, the varied
        /// <see cref="GlyphTypeface"/> still tracks it and the outline-API consumers that
        /// read <see cref="VariationPosition"/> become variation-correct independently of
        /// native rendering.
        /// </para>
        /// <para>
        /// Per-variation typefaces are cached on the source. The cache key is the
        /// <see cref="NormalizedVariationPosition"/>, which already carries its own
        /// structural equality + cached hash. The cache is unbounded — LRU eviction
        /// is a possible follow-up if profiling shows the cache growing without bound
        /// (e.g. animating a weight axis across many distinct values without ever
        /// settling).
        /// </para>
        /// </remarks>
        internal GlyphTypeface WithVariation(NormalizedVariationPosition variation)
        {
            // A disposed source has emptied its cache, so a clone created now would sit on
            // released resources and never be disposed. Clones are disposed with their
            // source, so this check covers them too.
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(GlyphTypeface));
            }

            // Static font — no axes to vary on; silently ignore non-default requests.
            if (_fvarTable is null)
            {
                return this;
            }

            // A simulated variant keeps its simulations at the new position: the result is the
            // variant of the face at that position, which hangs off that face rather than this.
            if (_simulationSource is { } simulationSource)
            {
                return simulationSource.WithVariation(variation).WithSimulations(FontSimulations);
            }

            // Delegate to the source's cache so all variations of the same underlying
            // font share resources and a single ownership chain.
            var source = _sourceTypeface ?? this;

            // The default position always resolves to the source. This makes
            // clone.WithVariation(default) return the original default-instance
            // typeface and clone.WithVariation(clone.VariationPosition) return the
            // clone itself (via the cache hit below).
            if (variation.IsDefault)
            {
                return source;
            }

            // Allocate the cache lazily. We tolerate the rare race where two threads
            // both initialize and one allocation loses — the loser's empty dict is
            // discarded and the winner's dict serves both threads.
            if (source._variationCache is null)
            {
                Interlocked.CompareExchange(
                    ref source._variationCache,
                    new ConcurrentDictionary<NormalizedVariationPosition, GlyphTypeface>(),
                    null);
            }

            return source._variationCache!.GetOrAdd(
                variation,
                static (v, src) => src.CreateVariation(v),
                source);
        }

        /// <summary>
        /// Builds a variation clone for the cache miss path. Always called on the
        /// source typeface (<see cref="WithVariation"/> redirects via <see cref="_sourceTypeface"/>).
        /// </summary>
        private GlyphTypeface CreateVariation(NormalizedVariationPosition variation)
        {
            return new GlyphTypeface(this, variation);
        }

        /// <summary>
        /// Returns this face drawn with <paramref name="simulations"/>, at this face's
        /// variation position.
        /// </summary>
        /// <remarks>
        /// Variants resolve from the face that is not itself a variant, so requesting
        /// Bold | Oblique from a Bold variant yields the Bold | Oblique variant of the same base
        /// rather than a variant of a variant. Simulations baked into a face at construction
        /// cannot be removed, so they are always part of the result. Variants are cached on
        /// their base face and own nothing; disposing the base disposes them.
        /// </remarks>
        internal GlyphTypeface WithSimulations(FontSimulations simulations)
        {
            if (simulations == FontSimulations)
            {
                return this;
            }

            var baseFace = _simulationSource ?? this;

            simulations |= baseFace.FontSimulations;

            if (simulations == baseFace.FontSimulations)
            {
                return baseFace;
            }

            var variants = baseFace._simulatedVariants;

            if (variants is null)
            {
                Interlocked.CompareExchange(ref baseFace._simulatedVariants, new GlyphTypeface?[3], null);

                variants = baseFace._simulatedVariants!;
            }

            var index = (int)simulations - 1;

            if (Volatile.Read(ref variants[index]) is { } existing)
            {
                return existing;
            }

            // A variant owns nothing, so a racer that loses the slot drops its instance safely.
            var created = new GlyphTypeface(baseFace, simulations);

            return Interlocked.CompareExchange(ref variants[index], created, null) ?? created;
        }

        /// <summary>
        /// Gets the default-instance face that owns the resources this face shares with its
        /// variation clones and simulated variants. Disposing it releases all of them.
        /// </summary>
        internal GlyphTypeface RootTypeface
        {
            get
            {
                var face = _simulationSource ?? this;

                return face._sourceTypeface ?? face;
            }
        }

        public void Dispose()
        {
            // A variation clone stays in its source's cache and is handed out again for the
            // same position, so only the source may dispose it.
            if (_sourceTypeface is not null)
            {
                return;
            }

            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private IReadOnlyList<OpenTypeTag> LoadSupportedFeatures()
        {
            var gPosFeatures = FeatureListTable.LoadGPos(this);
            var gSubFeatures = FeatureListTable.LoadGSub(this);

            var count = (gPosFeatures?.Features.Count ?? 0) + (gSubFeatures?.Features.Count ?? 0);

            if (count == 0)
            {
                return [];
            }

            var supportedFeatures = new List<OpenTypeTag>(count);

            if (gPosFeatures != null)
            {
                foreach (var gPosFeature in gPosFeatures.Features)
                {
                    if (supportedFeatures.Contains(gPosFeature))
                    {
                        continue;
                    }

                    supportedFeatures.Add(gPosFeature);
                }
            }

            if (gSubFeatures != null)
            {
                foreach (var gSubFeature in gSubFeatures.Features)
                {
                    if (supportedFeatures.Contains(gSubFeature))
                    {
                        continue;
                    }

                    supportedFeatures.Add(gSubFeature);
                }
            }

            return supportedFeatures;
        }

        /// <summary>
        /// Reads the designed style, weight and stretch of a face from its OS/2, head, post and name
        /// tables, the same way a glyph typeface over the face derives them.
        /// </summary>
        /// <returns><see langword="false"/> if the face has neither an OS/2 nor a head table.</returns>
        internal static bool TryGetDesignedProperties(IFontMemory fontMemory, out FontStyle style,
            out FontWeight weight, out FontStretch stretch)
        {
            var hasOs2Table = OS2Table.TryLoad(fontMemory, out var os2Table);

            HeadTable.TryLoad(fontMemory, out var headTable);

            if (!hasOs2Table && headTable is null)
            {
                style = FontStyle.Normal;
                weight = FontWeight.Normal;
                stretch = FontStretch.Normal;

                return false;
            }

            var postTable = PostTable.Load(fontMemory);

            style = GetFontStyle(hasOs2Table ? os2Table : null, headTable, postTable, NameTable.Load(fontMemory));
            weight = GetFontWeight(hasOs2Table ? os2Table : null, headTable);
            stretch = GetFontStretch(hasOs2Table ? os2Table : null);

            return true;
        }

        private static FontStyle GetFontStyle(OS2Table? oS2Table, HeadTable? headTable, PostTable postTable,
            NameTable? nameTable)
        {
            bool isItalic = false;
            bool isOblique = false;

            if (oS2Table.HasValue)
            {
                isItalic = (oS2Table.Value.Selection & OS2Table.FontSelectionFlags.ITALIC) != 0;
                isOblique = (oS2Table.Value.Selection & OS2Table.FontSelectionFlags.OBLIQUE) != 0;
            }

            if (!isItalic && headTable != null)
            {
                isItalic = headTable.MacStyle.HasFlag(MacStyleFlags.Italic);
            }

            var italicAngle = postTable.ItalicAngle;

            if (isOblique)
            {
                return FontStyle.Oblique;
            }

            if (Math.Abs(italicAngle) > 0.01f && !isItalic)
            {
                return FontStyle.Oblique;
            }

            if (isItalic)
            {
                return FontStyle.Italic;
            }

            // Some shipped faces mark no slant in their tables at all and say it only in their
            // subfamily name (macOS's HelveticaNeue-MediumItalic sets just fsSelection's REGULAR
            // bit), which is what CoreText goes by for them.
            return GetFontStyleFromSubfamilyName(nameTable);
        }

        private static FontStyle GetFontStyleFromSubfamilyName(NameTable? nameTable)
        {
            if (nameTable is null)
            {
                return FontStyle.Normal;
            }

            var culture = (ushort)CultureInfo.InvariantCulture.LCID;
            var subfamily = nameTable.GetNameById(culture, KnownNameIds.TypographicSubfamilyName);

            if (string.IsNullOrEmpty(subfamily))
            {
                subfamily = nameTable.GetNameById(culture, KnownNameIds.FontSubfamilyName);
            }

            if (string.IsNullOrEmpty(subfamily))
            {
                return FontStyle.Normal;
            }

            if (subfamily.IndexOf("Italic", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return FontStyle.Italic;
            }

            return subfamily.IndexOf("Oblique", StringComparison.OrdinalIgnoreCase) >= 0
                ? FontStyle.Oblique
                : FontStyle.Normal;
        }

        private static FontWeight GetFontWeight(OS2Table? os2Table, HeadTable? headTable)
        {
            if (os2Table.HasValue && os2Table.Value.WeightClass >= 1 && os2Table.Value.WeightClass <= 1000)
            {
                return (FontWeight)os2Table.Value.WeightClass;
            }

            if (headTable != null && headTable.MacStyle.HasFlag(MacStyleFlags.Bold))
            {
                return FontWeight.Bold;
            }

            if (os2Table.HasValue && os2Table.Value.Panose.FamilyKind == PanoseFamilyKind.LatinText)
            {
                return os2Table.Value.Panose.Weight switch
                {
                    PanoseWeight.VeryLight => FontWeight.Thin,
                    PanoseWeight.Light => FontWeight.Light,
                    PanoseWeight.Thin => FontWeight.ExtraLight,
                    PanoseWeight.Book => FontWeight.Normal,
                    PanoseWeight.Medium => FontWeight.Medium,
                    PanoseWeight.Demi => FontWeight.SemiBold,
                    PanoseWeight.Bold => FontWeight.Bold,
                    PanoseWeight.Heavy => FontWeight.ExtraBold,
                    PanoseWeight.Black => FontWeight.Black,
                    PanoseWeight.ExtraBlack => FontWeight.ExtraBlack,
                    _ => FontWeight.Normal
                };
            }

            return FontWeight.Normal;
        }

        private static FontStretch GetFontStretch(OS2Table? os2Table)
        {
            if (os2Table.HasValue && os2Table.Value.WidthClass >= 1 && os2Table.Value.WidthClass <= 9)
            {
                return (FontStretch)os2Table.Value.WidthClass;
            }

            if (os2Table.HasValue && os2Table.Value.Panose.FamilyKind == PanoseFamilyKind.LatinText)
            {
                return os2Table.Value.Panose.Proportion switch
                {
                    PanoseProportion.VeryCondensed => FontStretch.UltraCondensed,
                    PanoseProportion.Condensed => FontStretch.Condensed,
                    PanoseProportion.Modern or PanoseProportion.EvenWidth or PanoseProportion.OldStyle => FontStretch.Normal,
                    PanoseProportion.Extended => FontStretch.Expanded,
                    PanoseProportion.VeryExtended => FontStretch.UltraExpanded,
                    PanoseProportion.Monospaced => FontStretch.Normal,
                    _ => FontStretch.Normal
                };
            }

            return FontStretch.Normal;
        }

        private void Dispose(bool disposing)
        {
            IPlatformTypeface? platformTypeface;

            lock (_platformTypefaceLock)
            {
                if (_isDisposed)
                {
                    return;
                }

                _isDisposed = true;

                platformTypeface = _platformTypeface;
            }

            if (!disposing)
            {
                return;
            }

            // Dispose all cached variation clones before tearing down the platform
            // typeface — clones may hold shaper handles bound to it. The cache lives
            // only on the source; for a variation clone _variationCache is null so this
            // loop is a no-op.
            var cache = _variationCache;
            if (cache is not null)
            {
                foreach (var entry in cache)
                {
                    entry.Value.Dispose(true);
                }
                cache.Clear();
            }

            var variants = _simulatedVariants;
            if (variants is not null)
            {
                for (var i = 0; i < variants.Length; i++)
                {
                    Interlocked.Exchange(ref variants[i], null)?.Dispose();
                }
            }

            // A simulated variant shares every resource with its source and releases none.
            if (_simulationSource is not null)
            {
                return;
            }

            // The glyph atlases of GPU contexts outlive the typeface, and masks of a disposed owner
            // can never be drawn again. A face created with simulations owns its masks through
            // its unsimulated view.
            RetireFromSharedAtlases(this);
            RetireFromSharedAtlases(_unsimulatedTypeface);

            // The typeface's own glyph caches give their bytes back to the glyph cache budget
            // now, not when the GC collects them. Payloads are unlinked, never disposed: runs
            // still drawing from this face hold independent copies or keep what they hold.
            ReleaseGlyphCaches();
            _unsimulatedTypeface?.ReleaseGlyphCaches();
            Interlocked.Exchange(ref _ownBudget, null)?.Dispose();

            // Cascade: the glyph typeface releases its shaper typeface unless it shares its source's,
            // its (possibly lazily created) platform typeface, and its font memory. The shaper typeface
            // goes first because its table blobs may pin the font memory.
            if (_ownsTextShaperTypeface)
            {
                _textShaperTypeface?.Dispose();
            }

            // A variation clone that shares the source's platform typeface leaves it to the
            // source, which releases it exactly once.
            if (_ownsPlatformTypeface)
            {
                platformTypeface?.Dispose();
            }

            // Variation clones share the source's font memory and tables. The hvgl renderer pins
            // the font memory, so it closes before the memory goes.
            if (_sourceTypeface is null)
            {
                _hvglTable?.Dispose();
                _cbdtTable?.ReleaseDecoded();
                _sbixTable?.ReleaseDecoded();
            }

            if (_sourceTypeface is null && !ReferenceEquals(_fontMemory, platformTypeface))
            {
                _fontMemory.Dispose();
            }
        }

        /// <summary>
        /// Attempts to retrieve and resolve the paint definition for a base glyph using COLR v1 data.
        /// </summary>
        /// <remarks>This method returns false if the COLR or CPAL tables are unavailable, if the glyph
        /// does not have COLR v1 data, or if the paint data cannot be parsed or resolved.</remarks>
        /// <param name="context">The color rendering context used to interpret the paint data.</param>
        /// <param name="record">The base glyph record containing the paint offset information.</param>
        /// <param name="paint">When this method returns, contains the resolved paint definition if successful; otherwise, null. This
        /// parameter is passed uninitialized.</param>
        /// <returns>true if the paint definition was successfully retrieved and resolved; otherwise, false.</returns>
        internal bool TryGetBaseGlyphV1Paint(ColrContext context, BaseGlyphV1Record record, [NotNullWhen(true)] out Paint? paint)
        {
            paint = null;

            var absolutePaintOffset = _colrTable!.GetAbsolutePaintOffset(record.PaintOffset);

            // One decycler per glyph: its edge budget covers this glyph's whole paint graph.
            var decycler = new PaintDecycler();
            try
            {
                if (!PaintParser.TryParse(_colrTable.ColrData.Span, absolutePaintOffset, in context, in decycler, out var parsedPaint))
                {
                    return false;
                }

                paint = PaintResolver.ResolvePaint(parsedPaint, in context);

                return true;
            }
            catch (DecyclerException)
            {
                // A cyclic, over-deep or over-budget paint graph degrades to "no color drawing"
                // rather than escaping the public GetGlyphDrawing API.
                return false;
            }
        }
    }

    /// <summary>
    /// Represents a color glyph drawing with multiple colored layers (COLR v0).
    /// </summary>
    internal sealed class ColorGlyphDrawing : IGlyphDrawing
    {
        private readonly GlyphTypeface _glyphTypeface;
        private readonly ColrTable _colrTable;
        private readonly CpalTable _cpalTable;
        private readonly ushort _glyphIndex;
        private readonly int _paletteIndex;
        private readonly Rect _bounds;

        public ColorGlyphDrawing(GlyphTypeface glyphTypeface, ColrTable colrTable, CpalTable cpalTable, ushort glyphIndex, int paletteIndex = 0)
        {
            _glyphTypeface = glyphTypeface;
            _colrTable = colrTable;
            _cpalTable = cpalTable;
            _glyphIndex = glyphIndex;
            _paletteIndex = paletteIndex;
            _bounds = ComputeBounds();
        }

        public GlyphDrawingType Type => GlyphDrawingType.ColorLayers;

        /// <summary>
        /// The union of the layers' control-point ink boxes, flipped to drawing space (Y-down),
        /// computed once at parse time from the outline tables' bounds path, so no geometry is built
        /// and no render backend is required just to size the glyph.
        /// </summary>
        public Rect Bounds => _bounds;

        private Rect ComputeBounds()
        {
            Rect? combined = null;

            foreach (var layerRecord in _colrTable.GetLayers(_glyphIndex))
            {
                if (_glyphTypeface.TryGetGlyphInkBounds(layerRecord.GlyphIndex, out var box))
                {
                    var layerBounds = new Rect(box.XMin, box.YMin, box.Width, box.Height);
                    combined = combined?.Union(layerBounds) ?? layerBounds;
                }
            }

            return combined?.TransformToAABB(Matrix.CreateScale(1, -1)) ?? default;
        }

        /// <summary>
        /// Draws the color glyph at the specified origin using the provided drawing context.
        /// </summary>
        /// <remarks>This method renders a multi-layered color glyph by drawing each layer with its
        /// associated color. The colors are determined by the current palette and may fall back to black if a color is
        /// not found.</remarks>
        /// <param name="context">The drawing context to use for rendering the glyph. Must not be null.</param>
        /// <param name="origin">The point, in device-independent pixels, that specifies the origin at which to draw the glyph.</param>
        public void Draw(DrawingContext context, Point origin)
        {
            var layerRecords = _colrTable.GetLayers(_glyphIndex);

            if (layerRecords.Length == 0)
            {
                return;
            }

            // One pushed transform maps font space (Y-up design units) to drawing space at the origin,
            // so every cached design-space outline is drawn as-is, no per-layer transformed clone.
            using (context.PushTransform(Matrix.CreateScale(1, -1) * Matrix.CreateTranslation(origin.X, origin.Y)))
            {
                foreach (var layerRecord in layerRecords)
                {
                    // Get the color for this layer from the CPAL table
                    if (!_cpalTable.TryGetColor(_paletteIndex, layerRecord.PaletteIndex, out var color))
                    {
                        color = Colors.Black; // Fallback
                    }

                    var geometry = _glyphTypeface.GetGlyphOutline(layerRecord.GlyphIndex);

                    if (geometry != null)
                    {
                        context.DrawGeometry(new ImmutableSolidColorBrush(color), null, geometry);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Represents a COLR v1 color glyph drawing with paint-based rendering.
    /// </summary>
    internal sealed class ColorGlyphV1Drawing : IGlyphDrawing
    {
        private readonly ColrContext _context;
        private readonly ushort _glyphIndex;

        private readonly Rect _bounds;
        private readonly Paint _paint;
        private readonly ushort[] _dependencies;

        public ColorGlyphV1Drawing(ColrContext context, ushort glyphIndex, Paint paint)
        {
            _context = context;
            _glyphIndex = glyphIndex;

            // The base glyph's ClipBox clips everything the glyph paints, so it wraps the root paint
            // and is pushed on every draw.
            var hasClipBox = _context.ColrTable.TryGetClipBox(_glyphIndex, _context.ActiveCoords, out var clipRect);
            _paint = hasClipBox ? new ResolvedClipBox(clipRect, paint) : paint;

            // Traverse the paint graph once (no render backend) to collect the referenced layer
            // glyphs, the drawing's cache dependencies, and, as a by-product, the conservative
            // painted extent. COLR v1 paint graphs are in font space (Y-up), so any extent is
            // flipped to drawing space (Y-down) to match Draw's transform. The traverser walks
            // the already-resolved (acyclic) paint tree, so no decycler is needed here.
            var analysis = new ColorGlyphV1BoundsPainter(_context);

            PaintTraverser.Traverse(_paint, analysis);

            _dependencies = analysis.Dependencies;

            if (hasClipBox)
            {
                _bounds = clipRect.TransformToAABB(Matrix.CreateScale(1, -1));
            }
            else if (analysis.HasBounds)
            {
                // No ClipList (the common case): fall back to the union of the painted outlines'
                // control-point extents. Stays empty when the font carries no buildable outline
                // for the painted glyphs, rather than guessing.
                _bounds = analysis.Bounds.TransformToAABB(Matrix.CreateScale(1, -1));
            }

            // Paint resolution, which ran before this drawing was made, marks the context's
            // foreground use.
            UsesForeground = _context.ForegroundUse?.Used ?? false;
        }

        public GlyphDrawingType Type => GlyphDrawingType.ColorPaintGraph;

        public Rect Bounds => _bounds;

        /// <summary>
        /// Whether the paint resolves the CPAL foreground sentinel, so the drawing depends on the
        /// text colour it was built with.
        /// </summary>
        public bool UsesForeground { get; }

        /// <summary>The layer glyph ids this drawing re-fetches on every <see cref="Draw"/>; the cache
        /// pins their outlines while this drawing is cached.</summary>
        public ushort[] Dependencies => _dependencies;

        public void Draw(DrawingContext context, Point origin)
        {
            // No decycler here: the paint tree was already resolved (and made acyclic) at parse
            // time, so the traverser just walks it. The painter is disposed via `using` so that a
            // throw mid-paint unwinds any transform/clip/layer it pushed onto the caller's context
            // instead of leaking it into subsequent drawing.
            using (context.PushTransform(Matrix.CreateScale(1, -1) * Matrix.CreateTranslation(origin)))
            using (var painter = new ColorGlyphV1Painter(context, _context))
            {
                PaintTraverser.Traverse(_paint, painter);
            }
        }
    }
}
