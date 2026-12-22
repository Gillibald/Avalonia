#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Android.App;
using Android.OS;
using Avalonia;
using Avalonia.Harfbuzz;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;
using Avalonia.Skia;
namespace RasterInputProbe
{
    [Activity(Name = "dev.avalonia.rasterinput.MainActivity", Label = "RasterInput", MainLauncher = true, Exported = true)]
    public class MainActivity : Activity
    {
        protected override void OnCreate(Bundle? state)
        {
            base.OnCreate(state);
            var dir = FilesDir!.AbsolutePath;
            Task.Run(() =>
            {
                try
                {
                    var skia = new FontManagerImpl();
                    var type = typeof(Avalonia.Android.AvaloniaView).Assembly.GetType("Avalonia.Android.Platform.Fonts.AndroidFontProvider", true)!;
                    var android = (ISystemFontProvider)Activator.CreateInstance(type, nonPublic: true)!;
                    var families = skia.GetInstalledFontFamilyNames().Concat(android.GetFontFamilyNames()).Distinct().ToArray();
                    Probe.Run(Path.Combine(dir, "raster.stack-skia.tsv"), skia, families);
                    Probe.Run(Path.Combine(dir, "raster.stack-native.tsv"), new Probe.Native(android), families);
                    File.WriteAllText(Path.Combine(dir, "done"), "ok");
                }
                catch (Exception e) { File.WriteAllText(Path.Combine(dir, "done"), e.ToString()); }
            });
        }
    }
    internal static class Probe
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


        public static void Run(string path, IFontManagerImpl impl, IReadOnlyList<string> families)
        {
            using (AvaloniaLocator.EnterScope())
            {
                AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(new PlatformRenderInterface())
                    .Bind<IAssetLoader>().ToConstant(new StandardAssetLoader()).Bind<IFontManagerImpl>().ToConstant(impl).Bind<ITextShaperImpl>().ToConstant(new HarfBuzzTextShaper());
                AvaloniaLocator.CurrentMutable.Bind<FontManager>().ToConstant(new FontManager(impl));
                using var w = new StreamWriter(path);
                foreach (var family in families.OrderBy(x => x, StringComparer.Ordinal))
                    foreach (var style in new[] { FontStyle.Normal, FontStyle.Italic })
                        foreach (var weight in s_weights)
                        {
                            FontManager.Current.SystemFonts.TryGetGlyphTypeface(family, style, weight, FontStretch.Normal, out var g);
                            w.WriteLine($"{family}/{weight}/{style}\t{Describe(g)}");
                        }
                foreach (var cp in s_codepoints)
                    foreach (var culture in new[] { "en-US", "ja-JP", "zh-TW", "ko-KR" })
                        foreach (var weight in new[] { FontWeight.Normal, FontWeight.Bold })
                        {
                            GlyphTypeface? g = null;
                            if (FontManager.Current.TryMatchCharacter(cp, FontStyle.Normal, weight, FontStretch.Normal, null, new CultureInfo(culture), out var tf)) FontManager.Current.TryGetGlyphTypeface(tf, out g);
                            w.WriteLine($"U+{cp:X}/{culture}/{weight}\t{Describe(g)}");
                        }
            }
        }
        public sealed class Native : IFontManagerImpl, ISystemFontProvider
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

    }
}
