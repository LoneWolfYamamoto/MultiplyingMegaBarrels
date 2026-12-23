// The one settings file of the menu, shared by every mod that has the menu built in:
//     <game folder>\nativePC\plugins\CSharp\ModMenuSettings\ModMenuSettings.json
// The folder belongs to no mod, so it does not matter which mod leads or is removed. SharpPluginLoader only looks for *.dll files
// under CSharp; a folder without one does nothing there.
//
//   - On the very first start the values of the old separate menu (CSharp\ModMenu\ModMenu.json) are taken over, if that file is
//     there, all but its language: the menu starts in English for everybody. The old file is only read.
//   - It is written to a second file first, which then replaces the old one in one step: a crash cannot leave half a file.
//   - It is read again right before every write. Lines this version does not know, and MenuKey / WriteLog typed by hand
//     meanwhile, are kept. When the file cannot be read, it is never written: correct it or delete it.
//   - Read and written as plain JSON nodes, without types of this assembly: .NET keeps such types for good, which would keep a
//     reloaded mod in memory.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EmbeddedModMenu
{
    internal sealed class MenuSettings
    {
        // The key that opens and closes the window (a SharpPluginLoader Key name).
        public string MenuKey = "F5";
        // Only the on/off rows changed in the menu: row id -> on.
        public Dictionary<string, bool> Switches = new();
        // Only the slider values changed in the menu: row id -> value.
        public Dictionary<string, float> Speeds = new();
        // The plugin name of the mod shown in the right pane ("" = the first one).
        public string Selected = "";
        // The language of the window: "en", "ja", or the code of a lang\<code>.json file. Anything else: "en".
        public string Language = "en";
        // Own log file (ModMenuSettings\logs\). false (the default) = no log file or folder is created; real problems still go to
        // SharpPluginLoader's log as one-line warnings.
        public bool WriteLog = false;

        // true when the file is there but cannot be read: nothing is saved then
        public volatile bool Unreadable;

        // true when there was no file yet
        public bool IsNew;

        private const string FileName = "ModMenuSettings.json";
        private static readonly JsonDocumentOptions ReadOptions = new() { AllowTrailingCommas = true };

        // the CSharp folder, the same way SharpPluginLoader finds it (from the game folder, its working directory)
        private static string _root;
        public static string FindFolder()
        {
            if (_root != null) return _root;
            string path = Path.GetFullPath(Path.Combine("nativePC", "plugins", "CSharp"));
            if (!Directory.Exists(path) && Path.GetDirectoryName(Environment.ProcessPath) is { } exe)
                path = Path.Combine(exe, "nativePC", "plugins", "CSharp");
            return _root = path;
        }

        public static string Folder => Path.Combine(FindFolder(), "ModMenuSettings");
        public static string OldFolder => Path.Combine(FindFolder(), "ModMenu");
        private static string FilePath => Path.Combine(Folder, FileName);

        // Never throws. info: one line about what was read; warn: a problem.
        public static MenuSettings Load(Action<string> info, Action<string> warn)
        {
            var s = new MenuSettings();
            try
            {
                if (File.Exists(FilePath)) { s.Take(Read(FilePath)); return s; }
            }
            catch (Exception e)
            {
                s = new MenuSettings { Unreadable = true };
                warn($"could not read {FileName}, using defaults. Nothing is saved until the file is corrected or deleted: {Why(e)}");
                return s;
            }
            s.IsNew = true;
            string old = Path.Combine(OldFolder, "ModMenu.json");
            try
            {
                if (File.Exists(old))
                {
                    s.Take(Read(old));
                    s.Language = "en";
                    info($"first start: {s.Switches.Count} switches and {s.Speeds.Count} values taken over from ModMenu\\ModMenu.json");
                }
            }
            catch (Exception e)
            {
                s = new MenuSettings { IsNew = true };
                warn($"could not read the old ModMenu\\ModMenu.json, it is left alone and defaults are used: {Why(e)}");
            }
            return s;
        }

        // Throws when the file could not be written (the old one is still there then). When the file there cannot be read, sets
        // Unreadable and writes nothing.
        public void Save()
        {
            if (Unreadable) return;
            Directory.CreateDirectory(Folder);
            JsonObject o;
            if (File.Exists(FilePath))
            {
                try { o = Read(FilePath); }
                catch (IOException) { throw; }                    // in use by another program: tried again later
                catch (UnauthorizedAccessException) { throw; }
                catch (Exception) { Unreadable = true; throw; }
            }
            else o = new JsonObject();
            if (!o.ContainsKey("MenuKey")) o["MenuKey"] = MenuKey;
            o["Language"] = Language;
            o["Selected"] = Selected;
            var sw = new JsonObject();
            foreach (var (k, v) in Switches) sw[k] = v;
            o["Switches"] = sw;
            var sp = new JsonObject();
            foreach (var (k, v) in Speeds) if (float.IsFinite(v)) sp[k] = v;
            o["Speeds"] = sp;
            if (!o.ContainsKey("WriteLog")) o["WriteLog"] = WriteLog;

            string temp = FilePath + ".new";
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                    o.WriteTo(w);
                fs.Flush(true);
            }
            File.Move(temp, FilePath, true);
        }

        private static JsonObject Read(string path)
        {
            string text = null;
            for (int i = 0; text == null; i++)
            {
                try { text = File.ReadAllText(path, Encoding.UTF8); }
                catch (IOException) when (i < 5) { System.Threading.Thread.Sleep(20); }   // in use for a moment (a virus scanner)
            }
            var o = JsonNode.Parse(text, null, ReadOptions) as JsonObject
                    ?? throw new JsonException("not a JSON object");
            _ = o.Count;   // a name that is there twice throws here
            return o;
        }

        // a value of another type than expected is left at its default
        private void Take(JsonObject o)
        {
            MenuKey = Text(o, "MenuKey", MenuKey);
            Selected = Text(o, "Selected", Selected);
            Language = Text(o, "Language", Language);
            if (Kind(o["WriteLog"]) is JsonValueKind.True) WriteLog = true;
            if (o["Switches"] is JsonObject sw)
                foreach (var (k, v) in sw)
                    if (Kind(v) is JsonValueKind.True or JsonValueKind.False) Switches[k] = Kind(v) == JsonValueKind.True;
            if (o["Speeds"] is JsonObject sp)
                foreach (var (k, v) in sp)
                    if (Kind(v) is JsonValueKind.Number) Speeds[k] = (float)v.GetValue<double>();
        }

        private static JsonValueKind Kind(JsonNode n) => n?.GetValueKind() ?? JsonValueKind.Null;

        private static string Text(JsonObject o, string name, string otherwise) =>
            Kind(o[name]) == JsonValueKind.String ? o[name].GetValue<string>() : otherwise;

        private static string Why(Exception e) => e is JsonException ? "not valid JSON" : $"{e.GetType().Name}: {e.Message}";
    }
}
