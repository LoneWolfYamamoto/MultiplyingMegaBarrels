// Languages of the menu window.
//
// English is the source language: every text in the code is written in English, and other languages are looked up by
// their language code. Built in: English ("en") and Japanese ("ja", the texts written next to the English ones in the
// code). The language buttons at the top of the window are built from Lang.All (English first). The choice is kept in
// ModMenuSettings.json ("Language", default "en"). A code that is not known at load (for example its file could not be read) is
// shown in English, with one warning line in the log, and stays in ModMenuSettings.json until another language is picked.
//
// More languages without changing the code: put a file
//     <game folder>\nativePC\plugins\CSharp\ModMenuSettings\lang\<code>.json
// where <code> is a language code such as "de", "fr" or "pt-br" (2 to 8 letters or digits, then optional "-" parts).
// The file is one flat JSON object (UTF-8) that maps each English text, exactly as it is written in the code, to its
// translation:
//     {
//       "_name": "Deutsch",
//       "Enabled": "Aktiviert",
//       "Other mods": "Andere Mods"
//     }
//   - "_name" (optional) is the name shown on the language button (otherwise the code). Other keys that start with "_"
//     are ignored and can be used as comments.
//   - A text that is missing or empty is shown in the built-in translation of that language if there is one (ja),
//     otherwise in English.
//   - {0}, {1}, ... are values filled in when the text is shown; keep them in the translation.
//   - Slider formats such as "%.3g m" must keep exactly the same %-codes; a translation that does not is not used (the
//     built-in one, or English, is shown instead).
//   - If "Language" has no translation, the label above the language buttons is "Language:" alone.
//   - A long text written in quoted parts joined with + is one key: the parts joined, with no break between them.
//     Texts with {0} are looked up with the {0} still in them, as written in the code. The names of mods this menu does
//     not know are shown as they are and are never translated.
//   - "##" cannot be used in a translation (ImGui reads it as an id marker); it is shortened to "#".
//   - A file named ja.json adds to and replaces the built-in Japanese texts; a file named en.json is ignored.
//   - Files in the lang folder of the old separate menu (CSharp\ModMenu\lang) are read too; one in ModMenuSettings\lang wins.
//   - The files are read once, when the menu starts. A file that cannot be read is ignored, with one warning line in
//     SharpPluginLoader's log (and in the menu's own log when WriteLog is on).
// The mods that draw a settings screen themselves know English and Japanese only: with any other language they are shown in English.
// Note: the window uses the font that SharpPluginLoader loads for ImGui. That font may lack the glyphs of some scripts
// (they are then drawn as '?'); this menu does not load fonts of its own.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EmbeddedModMenu
{
    // one language of the window
    internal sealed class LangInfo
    {
        public readonly string Code;                      // lower case, e.g. "en", "ja", "pt-br"
        public readonly string Native;                    // the name on its button, in the language itself
        public readonly Dictionary<string, string> Table; // English text -> translation, from a lang file (null = none)

        public LangInfo(string code, string native, Dictionary<string, string> table)
        {
            Code = code;
            Native = native;
            Table = table;
        }
    }

    internal static class Lang
    {
        public static readonly LangInfo English = new("en", "English", null);

        // the one list of languages: drives the buttons (in this order, English first) and the lookup by code
        private static volatile LangInfo[] _all = BuiltIn();
        private static LangInfo[] BuiltIn() => new[] { English, new LangInfo("ja", "日本語", null) };
        public static LangInfo[] All => _all;

        // set by the render thread (the buttons) and when the menu starts; read wherever text is drawn
        public static volatile LangInfo Current = English;
        public static string Code => (Current ?? English).Code;

        public static LangInfo Find(string code)
        {
            code = code?.Trim();
            if (string.IsNullOrEmpty(code)) return null;
            foreach (var l in _all)
                if (string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase)) return l;
            return null;
        }

        private static readonly Regex CodeRx = new("^[a-z0-9]{2,8}(-[a-z0-9]{1,8}){0,2}$", RegexOptions.CultureInvariant);
        private const long MaxFileBytes = 2 * 1024 * 1024;
        private const int MaxTextLength = 4000;

        // back to the built-in languages (the menu starts again in this copy)
        public static void Reset() { _all = BuiltIn(); Current = English; }

        // reads <dir>\*.json once at start. Never throws; every problem is one line through log (a warning), a file read well one line through info.
        public static void LoadFiles(string dir, Action<string> info, Action<string> log)
        {
            string[] files;
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                files = Directory.GetFiles(dir, "*.json");
            }
            catch (Exception e) { log($"lang folder could not be listed ({e.GetType().Name}); only the built-in languages are used"); return; }

            var list = _all.ToList();
            foreach (var path in files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                string file = "lang\\" + Path.GetFileName(path);
                try
                {
                    string code = Path.GetFileNameWithoutExtension(path).Trim().ToLowerInvariant();
                    if (!CodeRx.IsMatch(code)) { log($"{file}: ignored (the file name must be a language code such as de or pt-br)"); continue; }
                    if (code == "en") { log($"{file}: ignored (English is built in and is the source language)"); continue; }
                    if (new FileInfo(path).Length > MaxFileBytes) { log($"{file}: ignored (larger than 2 MB)"); continue; }
                    var options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
                    using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8), options);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) { log($"{file}: ignored (it must be one JSON object of \"English text\": \"translation\")"); continue; }
                    var table = new Dictionary<string, string>(StringComparer.Ordinal);
                    string name = null;
                    int skipped = 0;
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        if (p.Value.ValueKind != JsonValueKind.String) { skipped++; continue; }
                        string v = Clean(p.Value.GetString());
                        if (p.Name == "_name") { if (!string.IsNullOrWhiteSpace(v)) name = v.Trim(); continue; }
                        if (p.Name.StartsWith("_", StringComparison.Ordinal)) continue;
                        if (string.IsNullOrWhiteSpace(v)) { skipped++; continue; }
                        table[p.Name] = v;
                    }
                    int at = list.FindIndex(l => l.Code == code);
                    if (at >= 0)
                    {
                        // a file for a built-in language (ja): its texts come first, the built-in ones fill the gaps
                        var old = list[at];
                        list[at] = new LangInfo(code, name ?? old.Native, table);
                    }
                    else list.Add(new LangInfo(code, name ?? code, table));
                    info($"{file}: {table.Count} texts read for '{code}'{(skipped > 0 ? $", {skipped} entries ignored (not text or empty)" : "")}");
                }
                catch (Exception e)
                {
                    string why = e is JsonException ? "not valid JSON" : e.GetType().Name;
                    log($"{file}: ignored, could not be read ({why})");
                }
            }
            // English first, then the built-in Japanese, then the other files by code
            var ordered = list.Take(2).Concat(list.Skip(2).OrderBy(l => l.Code, StringComparer.Ordinal)).ToArray();
            _all = ordered;
        }

        private static string Clean(string s)
        {
            if (s == null) return null;
            if (s.Length > MaxTextLength) s = s.Substring(0, MaxTextLength);
            var sb = new StringBuilder(s.Length);
            foreach (var ch in s)
                if (ch == '\n' || !char.IsControl(ch)) sb.Append(ch);
            s = sb.ToString();
            while (s.Contains("##")) s = s.Replace("##", "#");
            return s;
        }

        // the %-codes of a printf text, in order ("%%" is not a code); null when a '%' is not part of a code
        private static readonly Regex SpecRx = new(@"%%|%[-+ #0]*\d*(?:\.\d+)?[a-zA-Z]", RegexOptions.CultureInvariant);

        private static List<string> Specs(string s)
        {
            var list = new List<string>();
            foreach (Match m in SpecRx.Matches(s)) if (m.Value != "%%") list.Add(m.Value);
            return SpecRx.Replace(s, "").Contains('%') ? null : list;
        }

        // a translated slider format may be used only when it has the same %-codes as the English one (ImGui reads them)
        public static bool SamePrintf(string translated, string english)
        {
            var a = Specs(translated);
            var b = Specs(english);
            return a != null && b != null && a.SequenceEqual(b, StringComparer.Ordinal);
        }
    }

    // a text shown in the window: English, plus built-in translations by language code
    internal sealed class Txt
    {
        public readonly string En;
        private readonly (string Code, string Text)[] _builtIn;
        private readonly bool _printf;     // a printf format for ImGui (slider text): translations must keep the %-codes
        private readonly bool _raw;        // never translated (plugin names)
        private readonly object[] _args;   // values for {0}, {1}, ...

        public Txt(string en, bool printf, params (string Code, string Text)[] builtIn)
        {
            En = en ?? "";
            _printf = printf;
            _builtIn = builtIn ?? Array.Empty<(string, string)>();
        }

        private Txt(Txt t, object[] args)
        {
            En = t.En; _printf = t._printf; _raw = t._raw; _builtIn = t._builtIn; _args = args;
        }

        private Txt(string s)
        {
            En = s ?? ""; _raw = true; _builtIn = Array.Empty<(string, string)>();
        }

        public static Txt Raw(string s) => new(s);

        // the same text with values for its {0}, {1}, ...
        public Txt With(params object[] args) => new(this, args);

        // the text in the current language
        public string S => _args == null ? Pick() : F(_args);

        // the English text with its values (for the log)
        public string English => _args == null ? En : Format(En, _args) ?? En;

        // the text in the current language with these values for {0}, {1}, ...; a translation whose {n} do not fit is
        // skipped like an unusable one
        public string F(params object[] args)
        {
            var c = Lang.Current;
            string s;
            if ((s = FromFile(c)) != null && Format(s, args) is { } a) return a;
            if ((s = BuiltIn(c)) != null && Format(s, args) is { } b) return b;
            return Format(En, args) ?? En;
        }

        public override string ToString() => S;

        // in this order: the lang file's text, the built-in text of that language, English. A text is skipped when it is
        // empty or, for a slider format, when its %-codes differ from the English ones.
        private string Pick()
        {
            var c = Lang.Current;
            return FromFile(c) ?? BuiltIn(c) ?? En;
        }

        private bool Usable(string s) => !string.IsNullOrEmpty(s) && (!_printf || Lang.SamePrintf(s, En));

        private string FromFile(LangInfo c)
        {
            if (_raw || c == null || c.Code == "en" || c.Table == null) return null;
            return c.Table.TryGetValue(En, out var t) && Usable(t) ? t : null;
        }

        private string BuiltIn(LangInfo c)
        {
            if (_raw || c == null || c.Code == "en") return null;
            foreach (var (code, text) in _builtIn)
                if (code == c.Code) return Usable(text) ? text : null;
            return null;
        }

        private static string Format(string s, object[] args)
        {
            try { return string.Format(CultureInfo.InvariantCulture, s, args); }
            catch { return null; }
        }
    }
}
