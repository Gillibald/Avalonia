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
                    var skia = new SkiaFontProvider();
                    var type = typeof(Avalonia.Android.AvaloniaView).Assembly.GetType("Avalonia.Android.Platform.Fonts.AndroidFontProvider", true)!;
                    var android = (ISystemFontProvider)Activator.CreateInstance(type, nonPublic: true)!;
                    var families = skia.GetFontFamilyNames().Concat(android.GetFontFamilyNames()).Distinct().ToArray();
                    foreach (var name in new[] { "forward", "reverse", "loaded" })
                    {
                        Probe.Fallback(Path.Combine(dir, $"fallback.{name}.skia.tsv"), new SkiaFontProvider(), name, families);
                        Probe.Fallback(Path.Combine(dir, $"fallback.{name}.native.tsv"), (ISystemFontProvider)Activator.CreateInstance(type, nonPublic: true)!, name, families);
                    }
                    foreach (var mode in new[] { TextRasterizationMode.Backend, TextRasterizationMode.Managed })
                    {
                        Probe.Render(Path.Combine(dir, $"render.{mode}.skia.png"), new SkiaFontProvider(), mode);
                        Probe.Render(Path.Combine(dir, $"render.{mode}.native.png"), (ISystemFontProvider)Activator.CreateInstance(type, nonPublic: true)!, mode);
                    }
                    var console = Console.Out;
                    using (var log = new StreamWriter(Path.Combine(dir, "stream.tsv"))) { Console.SetOut(log); StreamRead.Main(new[] { "/system/fonts/Roboto-Regular.ttf", "/system/fonts/NotoSansCJK-Regular.ttc", "/system/fonts/NotoSansCJK-Regular.ttc|2", "/system/fonts/NotoColorEmoji.ttf", "/system/fonts/NotoSerif-Regular.ttf" }); Console.SetOut(console); }
                    Probe.Run(Path.Combine(dir, "raster.stack-skia.tsv"), skia, families);
                    Probe.Run(Path.Combine(dir, "raster.stack-native.tsv"), android, families);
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
        private static readonly int[] s_codepoints = { 'A', 0x3B1, 0x416, 0x5D0, 0x627, 0x915, 0xE01, 0x3042, 0x4E00, 0xAC00, 0x1F600, 0x2192, 0x221E, 0x1200, 0x10A0, 0x531, 0x1780 };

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


        private static void Scope(ISystemFontProvider provider, Action action)
        {
            using (AvaloniaLocator.EnterScope())
            {
                AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(new PlatformRenderInterface())
                    .Bind<IAssetLoader>().ToConstant(new StandardAssetLoader()).Bind<ITextShaperImpl>().ToConstant(new HarfBuzzTextShaper());
                var fontManager = new FontManager();
                fontManager.AddFontCollection(new SystemFontCollection(FontManager.SystemFontsKey, provider));
                AvaloniaLocator.CurrentMutable.Bind<FontManager>().ToConstant(fontManager);
                action();
            }
        }

        public static void Render(string path, ISystemFontProvider provider, TextRasterizationMode mode) => Scope(provider, () =>
        {
            AvaloniaLocator.CurrentMutable.Bind<GlyphRasterizationOptions>().ToConstant(new GlyphRasterizationOptions { TextRasterizationMode = mode });
            var context = new GlyphRasterizationContext();
            AvaloniaLocator.CurrentMutable.Bind<GlyphRasterizationContext>().ToConstant(context);
            var lines = new (string Text, FontWeight Weight, FontStyle Style, string Family)[]
            {
                ("Default Hamburg 123", FontWeight.Normal, FontStyle.Normal, "$Default"), ("Default Hamburg 123", FontWeight.Bold, FontStyle.Normal, "$Default"),
                ("Default Hamburg 123", FontWeight.Black, FontStyle.Italic, "$Default"), ("serif Hamburg", FontWeight.Bold, FontStyle.Italic, "serif"),
                ("condensed Hamburg", FontWeight.Normal, FontStyle.Normal, "sans-serif-condensed"), ("monospace 123", FontWeight.Normal, FontStyle.Normal, "monospace"),
                ("Unknown family", FontWeight.Normal, FontStyle.Normal, "No Such Font"),
                ("\u0391\u03B2\u03B3 \u0416\u0438\u0432 \u05E9\u05DC\u05D5\u05DD", FontWeight.Normal, FontStyle.Normal, "$Default"),
                ("\u0627\u0644\u0639\u0631\u0628\u064A\u0629 \u0939\u093F\u0928\u094D\u0926\u0940", FontWeight.Normal, FontStyle.Normal, "$Default"),
                ("\u0BA4\u0BAE\u0BBF\u0BB4\u0BCD \u0E44\u0E17\u0E22 \u1780\u17B6", FontWeight.Bold, FontStyle.Normal, "$Default"),
                ("\u4E2D\u6587 \u65E5\u672C\u8A9E \uD55C\uAD6D\uC5B4", FontWeight.Normal, FontStyle.Normal, "$Default"), ("\u4E2D\u6587 \uD55C\uAD6D\uC5B4", FontWeight.Bold, FontStyle.Normal, "$Default"),
                ("Hxg \U0001F600 \U0001F468\u200D\U0001F469\u200D\U0001F467 \U0001F1E9\U0001F1EA Hxg", FontWeight.Normal, FontStyle.Normal, "$Default")
            };
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(460, 40 * lines.Length + 10));
            using (var drawing = bitmap.CreateDrawingContext())
            {
                drawing.FillRectangle(Brushes.White, new Rect(0, 0, 460, 40 * lines.Length + 10));
                for (var i = 0; i < lines.Length; i++)
                    new Avalonia.Media.TextFormatting.TextLayout(lines[i].Text, new Typeface(lines[i].Family, lines[i].Style, lines[i].Weight), 26, Brushes.Black).Draw(drawing, new Point(8, 6 + i * 40));
            }
            using var file = File.Create(path);
            bitmap.Save(file, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        });

        // The face text layout uses, whether it has the glyph, the reported family, and what a lookup of that family gives.
        public static void Fallback(string path, ISystemFontProvider provider, string order, IReadOnlyList<string> families) => Scope(provider, () =>
        {
            if (order == "loaded")
                foreach (var family in families)
                    foreach (var weight in new[] { FontWeight.Normal, FontWeight.Bold })
                        FontManager.Current.SystemFonts.TryGetGlyphTypeface(family, FontStyle.Normal, weight, FontStretch.Normal, out _);
            var requests = (from cp in s_codepoints from culture in new[] { "en-US", "ja-JP", "zh-TW", "ko-KR" } from weight in new[] { FontWeight.Normal, FontWeight.Bold } select (cp, culture, weight)).ToList();
            if (order == "reverse") requests.Reverse();
            var lines = new List<string>();
            foreach (var (cp, culture, weight) in requests)
            {
                var found = FontManager.Current.TryMatchCharacter(cp, FontStyle.Normal, weight, FontStretch.Normal, null, new CultureInfo(culture), Avalonia.Media.TextFormatting.Unicode.Script.Unknown, FontFallbackScriptHints.HasEmojiPresentation(new Avalonia.Media.TextFormatting.Unicode.Codepoint((uint)cp)), out var tf, out var face);
                GlyphTypeface? again = null;
                if (found) FontManager.Current.TryGetGlyphTypeface(tf, out again);
                lines.Add($"U+{cp:X}/{culture}/{weight}\t{Describe(face)}\thas={face?.CharacterToGlyphMap.ContainsGlyph(cp)}\t{(found ? tf.FontFamily.ToString() : "")}\tagain={(again is null ? "none" : ReferenceEquals(again, face) ? "same" : again.FamilyName)}");
            }
            File.WriteAllLines(path, lines.OrderBy(x => x, StringComparer.Ordinal));
        });

        public static void Run(string path, ISystemFontProvider provider, IReadOnlyList<string> families)
        {
            using (AvaloniaLocator.EnterScope())
            {
                AvaloniaLocator.CurrentMutable.Bind<IPlatformRenderInterface>().ToConstant(new PlatformRenderInterface())
                    .Bind<IAssetLoader>().ToConstant(new StandardAssetLoader()).Bind<ITextShaperImpl>().ToConstant(new HarfBuzzTextShaper());
                var fontManager = new FontManager();
                fontManager.AddFontCollection(new SystemFontCollection(FontManager.SystemFontsKey, provider));
                AvaloniaLocator.CurrentMutable.Bind<FontManager>().ToConstant(fontManager);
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
    }
}
