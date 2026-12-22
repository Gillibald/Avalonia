#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;
using Avalonia.UnitTests;
using Xunit;

namespace Avalonia.Skia.UnitTests.Media
{
    // Dumps what a glyph rasterizer reads from a glyph typeface: tables, variation position, simulations.
    public class RasterInputProbe
    {
        private static readonly string[] s_tables = { "head", "maxp", "loca", "glyf", "CFF ", "CFF2", "fvar", "gvar", "avar", "cvar", "HVAR", "fpgm", "prep", "cvt ", "gasp", "COLR", "CPAL", "CBDT", "CBLC", "sbix", "hmtx" };
        private static readonly FontWeight[] s_weights = { FontWeight.Light, FontWeight.Normal, FontWeight.SemiBold, FontWeight.Bold, FontWeight.Black };
        private static readonly int[] s_codepoints = { 'A', 0x3B1, 0x416, 0x5D0, 0x627, 0x915, 0xE01, 0x3042, 0x4E00, 0xAC00, 0x1F600, 0x2192, 0x221E, 0x1200, 0x10A0, 0x531 };

        private static string Describe(GlyphTypeface? g)
        {
            if (g is null) return "none";
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var tag in s_tables)
                if (g.FontMemory.TryGetTable(OpenTypeTag.Parse(tag), out var table))
                {
                    hash.AppendData(System.Text.Encoding.ASCII.GetBytes(tag + table.Length));
                    // both ends and samples in between, enough to tell font files apart
                    var span = table.Span;
                    for (var i = 0; i < 8; i++)
                    {
                        var start = (int)((long)Math.Max(0, span.Length - 64) * i / 7);
                        hash.AppendData(span.Slice(start, Math.Min(64, span.Length - start)));
                    }
                }
            var position = string.Join(",", g.VariationPosition.Coordinates.Select(c => c.Axis + "=" + c.NormalizedValue.ToString("F3", CultureInfo.InvariantCulture)));
            return $"{Convert.ToHexString(hash.GetHashAndReset())[..12]}\t{position}\t{g.FontSimulations}\t{g.Weight} {g.Style} {g.Stretch}\t{g.FamilyName}";
        }

        private static void Run(string arm, TestServices services, IReadOnlyList<string> families)
        {
            using (UnitTestApplication.Start(services))
            {
                // Results must not depend on the order of the requests, so a second run can reverse it.
                var requests = new List<Func<string>>();
                foreach (var family in families.OrderBy(x => x, StringComparer.Ordinal))
                    foreach (var style in new[] { FontStyle.Normal, FontStyle.Italic })
                        foreach (var weight in s_weights)
                        {
                            requests.Add(() =>
                            {
                                FontManager.Current.SystemFonts.TryGetGlyphTypeface(family, style, weight, FontStretch.Normal, out var g);
                                return $"{family}/{weight}/{style}\t{Describe(g)}";
                            });
                        }
                foreach (var cp in s_codepoints)
                    foreach (var culture in new[] { "en-US", "ja-JP", "zh-TW", "ko-KR" })
                        foreach (var weight in new[] { FontWeight.Normal, FontWeight.Bold })
                        {
                            requests.Add(() =>
                            {
                            GlyphTypeface? g = null;
                            if (FontManager.Current.TryMatchCharacter(cp, FontStyle.Normal, weight, FontStretch.Normal, null, new CultureInfo(culture), out var tf)) FontManager.Current.TryGetGlyphTypeface(tf, out g);
                            return $"U+{cp:X}/{culture}/{weight}\t{Describe(g)}";
                            });
                        }

                var lines = new string[requests.Count];
                var reverse = Environment.GetEnvironmentVariable("PROBE_ORDER") == "reverse";
                for (var i = 0; i < lines.Length; i++)
                {
                    var index = reverse ? lines.Length - 1 - i : i;
                    lines[index] = requests[index]();
                }
                File.WriteAllLines(Environment.GetEnvironmentVariable("PROBE_OUT")! + "." + arm + ".tsv", lines);
            }
        }

        internal sealed class Native : IFontManagerImpl, ISystemFontProvider
        {
            private readonly IFontManagerImpl _i = new FontManagerImpl();
            private readonly ISystemFontProvider _p;
            public Native(ISystemFontProvider p) => _p = p;
            public string GetDefaultFontFamilyName() => _i.GetDefaultFontFamilyName();
            public string[] GetInstalledFontFamilyNames(bool c = false) => _i.GetInstalledFontFamilyNames(c);
            public bool TryMatchCharacter(int cp, FontStyle s, FontWeight w, FontStretch st, string? f, CultureInfo? c, [NotNullWhen(true)] out IPlatformTypeface? t) => throw new InvalidOperationException();
            public bool TryCreateGlyphTypeface(string f, FontStyle s, FontWeight w, FontStretch st, [NotNullWhen(true)] out IPlatformTypeface? t) => throw new InvalidOperationException();
            public bool TryCreateGlyphTypeface(Stream s, FontSimulations f, [NotNullWhen(true)] out IPlatformTypeface? t) => _i.TryCreateGlyphTypeface(s, f, out t);
            public bool TryGetFamilyTypefaces(string f, [NotNullWhen(true)] out IReadOnlyList<Typeface>? t) => throw new InvalidOperationException();
            public bool TryGetDefaultFontFace([NotNullWhen(true)] out SystemFontFace? face) => _p.TryGetDefaultFontFace(out face);
            public IReadOnlyList<string> GetFontFamilyNames() => _p.GetFontFamilyNames();
            public bool TryMatchFamily(string f, FontStyle s, FontWeight w, FontStretch st, [NotNullWhen(true)] out SystemFontFace? m) => _p.TryMatchFamily(f, s, w, st, out m);
            public bool TryMatchCharacter(int cp, FontStyle s, FontWeight w, FontStretch st, string? f, CultureInfo? c, [NotNullWhen(true)] out SystemFontFace? m) => _p.TryMatchCharacter(cp, s, w, st, f, c, out m);
            public bool TryGetFamilyFaces(string f, [NotNullWhen(true)] out IReadOnlyList<SystemFontFace>? x) => _p.TryGetFamilyFaces(f, out x);
            public void Dispose() => _p.Dispose();
        }

        private static void RunStack(string arm, IFontManagerImpl impl) => Run(arm, TestServices.MockPlatformRenderInterface.With(renderInterface: new PlatformRenderInterface(), fontManagerImpl: impl), new FontManagerImpl().GetInstalledFontFamilyNames());

        [Fact]
        public void Skia() => RunStack("stack-skia", new FontManagerImpl());

        [Fact]
        public void NativeProvider() => RunStack("stack-native", new Native(OperatingSystem.IsWindows() ? new DirectWriteFontProvider() :
            OperatingSystem.IsMacOS() ? new CoreTextFontProvider() : new FontconfigFontProvider()));
    }
}
