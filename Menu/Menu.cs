// The menu itself: the window and the work behind it. It runs only in the copy that leads (EmbeddedMenu.cs).
//
// An in-game window (F5 by default, MenuKey in ModMenuSettings.json) that switches the loaded SharpPluginLoader plugins on and off
// while the game runs, and changes the settings of the supported mods (speeds, ranges, kinds to pick up, ...). The left
// pane lists every loaded plugin with its state; the right pane shows the selected one. How the rows look: Ui.cs.
//   - Supported mods (Entries.cs): their own live settings are found by reflection on the instance that
//     IPlugin.GetInstance(name) returns (each plugin lives in its own load context, so types cannot be shared). The ones
//     that draw a settings screen of their own have only the on/off row here, with that screen under it. It makes no difference
//     whether the mod has this menu built in.
//   - A mod that has this menu built in but no entry here (it is newer than this menu version): a row for the bool "Enabled" of
//     its own settings, found by reflection, and its own settings screen. Its events are never stopped.
//   - Any other plugin is listed as an unknown mod with one switch that stops or restores the events SharpPluginLoader
//     sends to it (its own hooks, if any, keep running, and the events that say a monster is gone or a quest is over still
//     arrive, see EventsOf). The events are given back when this menu stops.
//     If such a plugin has its own settings screen (its class implements IPlugin.OnImGuiRender itself), that screen is
//     drawn in the right pane under "This mod's own screen" (OwnScreens.cs says when and how safely). It is not called
//     while the mod's events are switched off here. Nothing else of the plugin is called, and the menu keeps nothing
//     that is set on that screen.
// The menu never unloads or reloads a plugin and never touches a DLL or another plugin's json file.
//
// Threads: the window is drawn in OnImGuiFreeRender (render thread). It only queues the wanted values; they are applied
// in OnUpdate (game thread), which is also where the plugins' state is read back for display.
//
// The settings file (MenuSettings.cs) keeps the menu key, the selected mod, the language and only the values that were changed in
// this menu (rows whose plugin saves the value itself, or which must start from the plugin's own json, are not kept). On start the
// menu waits about 3 s, records each row's value as found, then applies the saved values.
//
// Languages: see Lang.cs (English and Japanese built in; more through lang\<code>.json files). The menu starts in English. The one
// choice at the top also counts for the settings screens of the mods (GiveLanguage in Bindings.cs).
// Own log (WriteLog in ModMenuSettings.json, off by default; nothing is created on disk while it is off):
// ModMenuSettings\logs\ModMenu_<date>.log (what was found, set and saved; no personal data). Real problems (a file that cannot be
// read or saved, an unknown key or language, an error in a callback) also go to SharpPluginLoader's log as one-line warnings,
// whatever WriteLog says.
#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using ImGuiNET;
using SharpPluginLoader.Core;
using SharpPluginLoader.Core.IO;

namespace EmbeddedModMenu
{
    internal sealed partial class Menu
    {
        private MenuSettings _config;
        private Key _key = Key.F5;
        private int _vk = 0x74;
        private volatile bool _show;
        private volatile string _selected = "";   // plugin name shown in the right pane (set by the render thread)
        private volatile Entry[] _entries = Array.Empty<Entry>();
        private readonly Dictionary<Row, float> _pending = new();
        private readonly object _pendingLock = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double Now => _clock.Elapsed.TotalSeconds;

        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

        // a text in English and Japanese (more languages come from lang files, see Lang.cs)
        private static Txt T(string en, string ja) => new(en, false, ("ja", ja));
        // the same for a printf format given to ImGui (slider text): translations must keep its %-codes
        private static Txt TF(string en, string ja) => new(en, true, ("ja", ja));

        // ---------- own log (ModMenuSettings\logs\ModMenu_<date>.log, only with WriteLog) ----------
        // Write() does nothing while the file is not open.
        private StreamWriter _w;
        private readonly object _logLock = new();

        private void OpenLog()
        {
            try
            {
                var dir = Path.Combine(MenuSettings.Folder, "logs");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"ModMenu_{DateTime.Now:yyyy-MM-dd}.log");
                var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                _w = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch (Exception e)
            {
                _w = null;
                try { Log.Warn($"[ModMenu] could not open its own log file ({e.GetType().Name})"); } catch { }
            }
        }

        private void Write(string s)
        {
            lock (_logLock) { try { _w?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}"); } catch { } }
        }

        private readonly HashSet<string> _onceKeys = new();
        private void WriteOnce(string key, string s)
        {
            lock (_logLock) { if (!_onceKeys.Add(key)) return; }
            Write(s);
        }

        // a real problem: the own log (when WriteLog is on) and one line in SharpPluginLoader's log
        private void Warn(string s)
        {
            Write(s);
            try { Log.Warn("[ModMenu] " + s); } catch { }
        }

        private void WarnOnce(string key, string s)
        {
            lock (_logLock) { if (!_onceKeys.Add(key)) return; }
            Warn(s);
        }

        private static string Msg(Exception e)
        {
            while (e is TargetInvocationException t && t.InnerException != null) e = t.InnerException;
            return $"{e.GetType().Name}: {e.Message}";
        }

        // ---------- start / stop (game thread; stop also from the mod's unload) ----------
        private volatile bool _stopped;

        public void Start(string where, string copies)
        {
            var early = new List<string>();      // before it is known whether there is a log
            _config = MenuSettings.Load(early.Add, Warn);
            if (string.IsNullOrWhiteSpace(_config.MenuKey)) _config.MenuKey = "F5";
            // the own log only when WriteLog is on: otherwise no file or folder is created
            if (_config.WriteLog) OpenLog();
            foreach (var s in early) Write(s);
            // only a named key: TryParse also accepts any number ("100000"), and Input reads the game's key table at that index
            if (!Enum.TryParse(_config.MenuKey, true, out _key) || !Enum.IsDefined(typeof(Key), _key)
                || int.TryParse(_config.MenuKey.Trim(), out _) || (int)_key < 0 || (int)_key > 255)
            {
                Warn($"unknown MenuKey '{_config.MenuKey}', using F5");
                _key = Key.F5;
            }
            _vk = VkOf(_key);

            // languages: the optional lang files first (also those of the old separate menu), then the saved choice (unknown = English)
            Lang.Reset();
            try
            {
                Lang.LoadFiles(Path.Combine(MenuSettings.OldFolder, "lang"), Write, Warn);
                Lang.LoadFiles(Path.Combine(MenuSettings.Folder, "lang"), Write, Warn);
            }
            catch (Exception e) { Warn($"lang files not read: {Msg(e)}"); }
            var rawLang = _config.Language;
            var lang = Lang.Find(rawLang);
            if (lang == null)
            {
                // shown in English, but the saved code stays in the settings file (its lang file may only have failed this time)
                if (!string.IsNullOrWhiteSpace(rawLang)) Warn($"unknown Language '{rawLang}', shown in English (the setting is kept in ModMenuSettings.json)");
                else _config.Language = "en";
                lang = Lang.English;
            }
            else _config.Language = lang.Code;
            Lang.Current = lang;
            _langSeen = lang.Code;

            _entries = BuildKnown().ToArray();   // in the order of the list
            _selected = _config.Selected ?? "";
            if (_config.IsNew) Save();   // makes the file on the first start
            var msg = $"menu {EmbeddedMenu.MenuVersion} runs {where} (copies: {copies}): menu key {_key} (vk 0x{_vk:X2}), " +
                      $"saved switches {_config.Switches.Count}, saved values {_config.Speeds.Count}, " +
                      $"selected '{_selected}', language {Lang.Code} (available: {string.Join(", ", Lang.All.Select(l => l.Code))})";
            Write(msg);
            Log.Info("[ModMenu] " + msg);
        }

        // saves what is not saved yet and gives the events of the unknown mods back; nothing of this object is used afterwards
        public void Stop(string why)
        {
            if (_stopped) return;
            // no more calls into other plugins from the render thread
            _show = false;
            if (_dirty) Save();
            _stopped = true;
            // the event rows of unknown plugins would stay muted without this menu: give their events back
            foreach (var en in _entries)
            {
                var r = en.Rows.Count > 0 ? en.Rows[0] : null;
                if (r?.B == null || r.Original == null || r.Id == null || !r.Id.EndsWith(".events", StringComparison.Ordinal)) continue;
                try { r.B.Set(r.Original.Value); } catch { }
            }
            Write("menu stopped: " + why);
            lock (_logLock) { try { _w?.Dispose(); } catch { } _w = null; }
        }

        // ---------- key ----------
        private static int VkOf(Key k)
        {
            int sc = (int)k;
            if (sc >= 59 && sc <= 68) return 0x70 + (sc - 59);   // F1-F10
            if (sc == 87) return 0x7A;                           // F11
            if (sc == 88) return 0x7B;                           // F12
            switch (k)
            {
                case Key.NumPad0: return 0x60; case Key.NumPad1: return 0x61; case Key.NumPad2: return 0x62;
                case Key.NumPad3: return 0x63; case Key.NumPad4: return 0x64; case Key.NumPad5: return 0x65;
                case Key.NumPad6: return 0x66; case Key.NumPad7: return 0x67; case Key.NumPad8: return 0x68;
                case Key.NumPad9: return 0x69; case Key.Pause: return 0x13;
            }
            try
            {
                uint code = (uint)(sc & 0x7F) | ((sc & 0x80) != 0 ? 0xE000u : 0u);
                return (int)MapVirtualKeyW(code, 3); // MAPVK_VSC_TO_VK_EX
            }
            catch { return 0; }
        }

        private static bool GameInFront()
        {
            var w = GetForegroundWindow();
            if (w == IntPtr.Zero) return false;
            GetWindowThreadProcessId(w, out var pid);
            return pid == (uint)Environment.ProcessId;
        }

        private bool _asyncWasDown, _waitRelease, _firstPressLogged;
        private double _lastToggle = -10;

        private void PollKey(double now)
        {
            bool splPressed = false, splDown = false, splError = false;
            try { splPressed = Input.IsPressed(_key); splDown = Input.IsDown(_key); }
            catch (Exception e) { splError = true; WarnOnce("input", $"SharpPluginLoader Input could not read {_key}: {Msg(e)}"); }
            bool asyncDown = false, asyncTapped = false;
            if (_vk != 0)
            {
                try { short st = GetAsyncKeyState(_vk); asyncDown = (st & 0x8000) != 0; asyncTapped = (st & 0x0001) != 0; } catch { }
            }
            bool front = false;
            if (asyncDown && !_asyncWasDown) { try { front = GameInFront(); } catch { } }
            bool asyncEdge = asyncDown && !_asyncWasDown && front;
            _asyncWasDown = asyncDown;

            // Whether the game's key table has a real entry for this key is not verified. When Windows can be asked too, a press
            // seen only by SharpPluginLoader counts only if Windows also has the key down (or pressed since the last call), and
            // the release wait listens to Windows only, so an unrelated game key can neither toggle the window nor hold it.
            bool splConfirmed = splPressed;
            if (splPressed && _vk != 0)
            {
                bool winSaw = asyncDown || asyncTapped;
                splConfirmed = winSaw;
                if (!winSaw) WriteOnce("splunconfirmed", $"SharpPluginLoader reported {_key} pressed while Windows did not see it down; ignored (logged once)");
            }

            if (_waitRelease)
            {
                // one press toggles once: wait until the key is up again
                bool held = _vk != 0 ? asyncDown : splDown;
                if (!held && now - _lastToggle > 0.15) _waitRelease = false;
                return;
            }
            if (!splConfirmed && !asyncEdge) return;
            _show = !_show;
            _waitRelease = true;
            _lastToggle = now;
            if (!_firstPressLogged)
            {
                _firstPressLogged = true;
                string by = splConfirmed && asyncEdge ? "both (SharpPluginLoader Input.IsPressed and GetAsyncKeyState)"
                          : splConfirmed ? (_vk != 0 ? "SharpPluginLoader Input.IsPressed (Windows also saw the key)" : "SharpPluginLoader Input.IsPressed")
                          : "GetAsyncKeyState (fallback)";
                var m = $"first {_key} press detected by {by}; Input.IsPressed={splPressed}, Input.IsDown={splDown}{(splError ? " (Input failed)" : "")}, " +
                        $"GetAsyncKeyState(0x{_vk:X2}) down={asyncDown}, rising edge with the game in front={asyncEdge}";
                Write(m);
                try { Log.Info("[ModMenu] " + m); } catch { }
            }
            Write(_show ? "window opened" : "window closed");
        }

        // ---------- game thread ----------
        private double _start = -1, _wait, _nextFind, _nextScanAll, _nextRefresh;
        private int _finds;
        private const int FindTries = 6;      // at 3, 5, 7, 9, 11, 13 s; after that RowState.Missing (still checked every 2 s)
        private bool _dirty;
        private double _nextSave;
        private string _langSeen;             // the language code last applied (game thread)
        private volatile bool _langPicked;    // a language button was clicked, also the one that was on already
        private double _lastChange;

        // an exception goes to the copy's seat, which logs it once and gives up when it keeps happening
        public void Update()
        {
            if (_config == null || _stopped) return;
            double now = Now;
            PollKey(now);
            if (_start < 0)
            {
                _start = now;
                _wait = AlreadyRunning() ? 0.3 : 3;
                _nextFind = now + _wait;
            }
            if (now < _start + _wait) return;
            if (now >= _nextFind)
            {
                _nextFind = now + 2;
                if (_finds < FindTries) _finds++;
                FindAll(_finds >= FindTries);
            }
            if (now >= _nextScanAll)
            {
                _nextScanAll = now + 5;
                AddUnknownPlugins();
            }
            ApplyPending(now);
            if (now >= _nextRefresh || _show)
            {
                _nextRefresh = now + 0.5;
                Refresh(now);
            }
            // the selection is changed on the render thread; only the game thread writes it into the config
            var sel = _selected;
            if (sel != null && sel != _config.Selected)
            {
                _config.Selected = sel;
                _dirty = true;
                _lastChange = now;
            }
            // the language is changed on the render thread too; the same way into the config
            // (only a change made with the buttons: a saved code whose file did not load is kept while English is shown)
            var lang = Lang.Code;
            if (_langPicked || lang != _langSeen)
            {
                _langPicked = false;
                foreach (var en in _entries) en.LangGiven = GiveLanguage(en);
            }
            if (lang != _langSeen)
            {
                _langSeen = lang;
                _config.Language = lang;
                _dirty = true;
                _lastChange = now;
                Write($"language set to {lang}");
            }
            if (_dirty && now - _lastChange > 0.3 && now >= _nextSave) Save();
        }

        // whether another copy ran the menu before this one in this game start (the plugins are up already then, no long wait)
        private const string RanKey = EmbeddedMenu.TableKey + ".Ran";
        private static bool AlreadyRunning()
        {
            bool ran = AppDomain.CurrentDomain.GetData(RanKey) is true;
            if (!ran) AppDomain.CurrentDomain.SetData(RanKey, true);
            return ran;
        }

        // the loaded instance of a mod, by its exact IPlugin.Name. A mod marked OwnScreen may show another name than its folder,
        // so it is also looked for by the name of its DLL. Asked of the loader on every call (it takes the loader's own lock).
        private static IPlugin InstanceOf(Entry en)
        {
            try
            {
                var p = IPlugin.GetInstance(en.PluginName);
                if (p == null && en.OwnScreen) p = AllPlugins().FirstOrDefault(x => DllNameOf(x) == en.PluginName);
                return p;
            }
            catch { return null; }
        }

        private static string DllNameOf(IPlugin p)
        {
            try { return p?.GetType().Assembly.GetName().Name; } catch { return null; }
        }

        private void FindAll(bool giveUp)
        {
            foreach (var en in _entries)
            {
                try { FindOne(en, giveUp); }
                catch (Exception e) { WriteOnce("find:" + en.PluginName, $"{en.PluginName}: find error {Msg(e)}"); }
            }
        }

        private void FindOne(Entry en, bool giveUp)
        {
            IPlugin inst = InstanceOf(en);
            if (inst == null)
            {
                if (en.Inst != null) Write($"{en.PluginName}: no longer loaded");
                en.Inst = null;
                foreach (var r in en.Rows) { r.B = null; r.Ok = false; r.LiveNote = null; r.LiveLocked = false; r.State = giveUp ? RowState.Missing : RowState.Searching; }
                en.Searching = !giveUp;
                return;
            }
            if (!ReferenceEquals(inst, en.Inst))
            {
                if (en.Inst != null) Write($"{en.PluginName}: a new instance (the plugin was loaded again); finding its settings again");
                en.Inst = inst;
                en.LangGiven = false;
                foreach (var r in en.Rows)
                {
                    r.B = null; r.Ok = false; r.Original = null; r.LiveNote = null; r.LiveLocked = false;
                    if (r.AskDefault != null) r.Default = NewInstall(inst, "_config", r.AskDefault);
                }
                if (en.OldTitle != null) NameByVersion(en, inst);
            }
            // the screens have no language buttons, so a mod that was just found gets the menu's language, whatever its own json says
            if (!en.LangGiven) en.LangGiven = GiveLanguage(en);
            foreach (var r in en.Rows)
            {
                if (r.B != null && !BindAgain(r)) continue;
                try
                {
                    var b = r.Bind(inst);
                    r.B = b;
                    float v = b.Get();
                    r.Original = v;
                    r.Seen = v;
                    r.Display = v;
                    UpdateLive(r, b);
                    r.State = RowState.Found;
                    r.Ok = true;
                    Write($"{r.Id}: found, value at start {Fmt(r, v)}{(b.Locked || r.LiveLocked ? " (locked)" : "")}");
                    ApplySaved(r);
                }
                catch (NotReadyException e)
                {
                    r.B = null;   // a binding whose Get was not ready is tried again on the next search
                    r.Ok = false;
                    r.State = giveUp ? RowState.Missing : RowState.Searching;
                    if (giveUp) WriteOnce("notready:" + r.Id, $"{r.Id}: not ready ({e.Message})");
                }
                catch (Exception e)
                {
                    // also when Bind worked but the first Get or the saved value failed: bound again at the next search (every 2 s)
                    r.B = null;
                    r.Ok = false;
                    r.State = RowState.Missing;
                    WriteOnce("missing:" + r.Id, $"{r.Id}: not found ({Msg(e)})");
                }
            }
            en.Searching = en.Rows.Any(r => !r.Ok && r.State == RowState.Searching);
        }

        // a mod whose older versions do less and have no settings screen: the title and the line that fit the loaded version
        private void NameByVersion(Entry en, IPlugin inst)
        {
            en.NewTitle ??= en.Title;
            en.NewDesc ??= en.Desc;
            bool old = !HasOwnGui(inst.GetType());
            if (en.Title == (old ? en.OldTitle : en.NewTitle)) return;
            en.Title = old ? en.OldTitle : en.NewTitle;
            en.Desc = old ? en.OldDesc : en.NewDesc;
            _entries = InOrder(_entries).ToArray();
        }

        // a row that was locked because a startup check of its mod had not passed yet, and now it has: bound again
        private bool BindAgain(Row r)
        {
            try { if (r.B.Again?.Invoke() != true) return false; }
            catch { return false; }
            Write($"{r.Id}: its mod is ready now; bound again");
            return true;
        }

        private static string Fmt(Row r, float v) => r.IsSlider ? v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : (v > 0.5f ? "on" : "off");

        // whether nothing can be changed in the row now (game thread): the lock known at bind, or the live one
        private static bool IsLocked(Row r, Binding b)
        {
            if (b.Locked) return true;
            if (b.LockedNow == null) return false;
            try { return b.LockedNow(); } catch { return true; }
        }

        // re-reads B.LockedNow and B.NoteNow (game thread) into the row; the first time a note appears, one log line
        private void UpdateLive(Row r, Binding b)
        {
            bool locked = IsLocked(r, b);
            if (locked && !r.LiveLocked && b.LockedNow != null && !b.Locked) WriteOnce("livelock:" + r.Id, $"{r.Id}: locked now (the mod stopped this part)");
            r.LiveLocked = locked && !b.Locked;
            try { r.LiveStopped = b.StoppedNow?.Invoke() == true; } catch { }
            if (b.NoteNow == null) { r.LiveNote = null; return; }
            Txt n;
            try { n = b.NoteNow(); }
            catch (Exception e) { WriteOnce("note:" + r.Id, $"{r.Id}: could not read its state for the note: {Msg(e)}"); return; }
            if (n != null) { var en = n.English; WriteOnce("livenote:" + r.Id + ":" + en, $"{r.Id}: note shown: {en}"); }
            r.LiveNote = n;
        }

        // whether this row's value is kept in ModMenuSettings.json
        private static bool Stores(Row r) => r.StoreOverride && r.B?.SavesItself != true;

        private void ApplySaved(Row r)
        {
            if (!Stores(r)) return;
            float want;
            if (r.IsSlider)
            {
                if (!_config.Speeds.TryGetValue(r.Id, out want) || float.IsNaN(want)) return;
                // a value typed into ModMenuSettings.json by hand may be outside the slider's range
                float inRange = Math.Clamp(want, r.Min, r.Max);
                if (inRange != want) Write($"{r.Id}: saved value {Fmt(r, want)} is outside {Fmt(r, r.Min)} to {Fmt(r, r.Max)}; {Fmt(r, inRange)} is used");
                want = inRange;
            }
            else { if (!_config.Switches.TryGetValue(r.Id, out var on)) return; want = on ? 1f : 0f; }
            if (IsLocked(r, r.B) || (r.B.Allowed != null && !r.B.Allowed(want)))
            {
                Write($"{r.Id}: saved value {Fmt(r, want)} cannot be applied now (kept in ModMenuSettings.json)");
                return;
            }
            if (Math.Abs(r.B.Get() - want) < 0.0001f) return;
            try
            {
                r.B.Set(want);
                r.Seen = r.B.Get();
                r.Display = r.Seen;
                Write($"{r.Id}: saved value applied: {Fmt(r, want)}");
            }
            catch (Exception e) { Write($"{r.Id}: saved value could not be applied: {Msg(e)}"); }
        }

        private static readonly Txt UnknownDesc = T("This menu has no settings for this mod.", "このメニューには、この MOD の設定がありません。");
        private static readonly Txt UnknownHelp =
            T("Off means the loader tells the mod nothing any more. What it changed in the game by itself may stay.",
              "切ると、MOD に合図が届かなくなります。MOD が自分でゲームを変えた所は、残ることがあります。");

        private void AddUnknownPlugins()
        {
            IPlugin[] all;
            try { all = AllPlugins(); } catch (Exception e) { WarnOnce("allplugins", $"could not list plugins: {Msg(e)}"); return; }
            // a plugin listed as unknown that was loaded again, now with this menu built in: listed anew below, without the events switch
            foreach (var en in _entries.Where(x => x.Generic).ToArray())
            {
                if (InstanceOf(en) is not { } now || !EmbeddedMenu.IsHost(now)) continue;
                _entries = _entries.Where(x => x != en).ToArray();
                Write($"'{en.PluginName}' now has this menu built in");
            }
            var known = new HashSet<string>(_entries.Select(x => x.PluginName));
            var ownScreens = new HashSet<string>(_entries.Where(x => x.OwnScreen).Select(x => x.PluginName));
            List<Entry> added = null;
            foreach (var p in all)
            {
                string name;
                try { name = p?.Name; } catch { continue; }
                if (string.IsNullOrEmpty(name) || name == "ModMenu" || known.Contains(name)) continue;
                if (DllNameOf(p) is { } dll && ownScreens.Contains(dll)) continue;   // has its entry already, under its DLL's name
                known.Add(name);
                added ??= new List<Entry>();
                if (EmbeddedMenu.IsHost(p))
                {
                    added.Add(Hosted(p, name));
                    Write($"'{name}' has this menu built in but no entry here: listed with its own Enabled setting");
                    continue;
                }
                var en = E(name, Txt.Raw(name), UnknownDesc, null, WithHelp(UnknownHelp, Switch(name + ".events", EventsOf)));
                en.Generic = true;
                added.Add(en);
                Write($"unknown plugin '{name}' added as an event on/off row");
            }
            if (added != null)
            {
                _entries = InOrder(_entries.Concat(added)).ToArray();
                foreach (var en in added) { try { FindOne(en, true); } catch { } }
            }
        }

        private void ApplyPending(double now)
        {
            KeyValuePair<Row, float>[] items;
            lock (_pendingLock)
            {
                if (_pending.Count == 0) return;
                items = _pending.ToArray();
                _pending.Clear();
            }
            foreach (var (r, want) in items)
            {
                try
                {
                    if (!r.Ok || r.B == null) continue;
                    // a plugin whose dll was replaced while the game runs is a new instance: never call into the old one
                    var owner = r.Owner;
                    if (owner != null)
                    {
                        IPlugin cur = InstanceOf(owner);
                        if (!ReferenceEquals(cur, owner.Inst))
                        {
                            Write($"{r.Id}: {Fmt(r, want)} not applied: the plugin was unloaded or loaded again; finding it again");
                            try { FindOne(owner, _finds >= FindTries); }
                            catch (Exception e) { WriteOnce("find:" + owner.PluginName, $"{owner.PluginName}: find error {Msg(e)}"); }
                            continue;
                        }
                    }
                    if (IsLocked(r, r.B) || (r.B.Allowed != null && !r.B.Allowed(want))) { Write($"{r.Id}: {Fmt(r, want)} refused"); continue; }
                    r.B.Set(want);
                    r.Seen = r.B.Get();
                    r.Display = r.Seen;
                    Write($"{r.Id}: set to {Fmt(r, want)} in the menu (now {Fmt(r, r.Seen)})");
                    Remember(r, want, now);
                }
                catch (Exception e)
                {
                    Write($"{r.Id}: could not set {Fmt(r, want)}: {Msg(e)}");
                }
            }
        }

        // Keeps the last choice made in the menu, also when it equals the value found at start: a mod may write its own json
        // during the session (its toggle key, its own screen), so that json need not hold the value found at start any more.
        private void Remember(Row r, float want, double now)
        {
            if (!Stores(r)) return;
            if (r.IsSlider) _config.Speeds[r.Id] = want;
            else _config.Switches[r.Id] = want > 0.5f;
            _dirty = true;
            _lastChange = now;
        }

        private void Refresh(double now)
        {
            foreach (var en in _entries)
            {
                foreach (var r in en.Rows)
                {
                    var b = r.B;
                    if (!r.Ok || b == null) continue;
                    float v;
                    try { v = b.Get(); }
                    catch (Exception e) { WriteOnce("get:" + r.Id, $"{r.Id}: could not read: {Msg(e)}"); continue; }
                    UpdateLive(r, b);
                    if (Math.Abs(v - r.Seen) > 0.0001f)
                    {
                        // changed outside the menu (the plugin's own key, the plugin itself): the latest change wins
                        Write($"{r.Id}: changed outside the menu: {Fmt(r, r.Seen)} -> {Fmt(r, v)}");
                        if (Stores(r))
                        {
                            bool had = r.IsSlider ? _config.Speeds.Remove(r.Id) : _config.Switches.Remove(r.Id);
                            if (had) { _dirty = true; _lastChange = now; }
                        }
                        r.Seen = v;
                    }
                    r.Display = v;
                }
            }
        }

        private void Save()
        {
            _dirty = false;
            if (_config.Unreadable || _stopped) return;
            try { _config.Save(); }
            catch (Exception e)
            {
                if (_config.Unreadable) { Warn("ModMenuSettings.json was changed and cannot be read any more: nothing is saved until it is corrected or deleted and the game is restarted"); return; }
                // in use by another program: tried again
                _dirty = true;
                _nextSave = Now + 5;
                WarnOnce("save:" + e.GetType().Name, $"could not save ModMenuSettings.json, trying again: {Msg(e)}");
            }
        }

        // ---------- render thread ----------
        private static readonly Txt TxtOn = T("On", "入");
        private static readonly Txt TxtOff = T("Off", "切");
        private static readonly Txt TxtSearching = T("Searching...", "探しています");
        private static readonly Txt TxtMissing = T("Not found", "見つかりません");
        private static readonly Txt TxtOther = T("Other mods", "ほかの MOD");
        private static readonly Txt TxtLanguage = T("Language", "言語");
        private static readonly Txt TxtCloses = T("{0} closes this window", "{0} でこの画面を閉じます");
        private static readonly Txt TxtHint =
            T("Changes work at once and are remembered, unless a (?) says otherwise. Ctrl + click a slider to type a number.",
              "変えた所はすぐ効き、(?) に断りがなければ、次からも残ります。Ctrl を押しながらつまみをクリックすると、数を打てます。");
        private static readonly Txt TxtUnreadable =
            T("The menu's settings file cannot be read, so changes are not remembered. Correct or delete ModMenuSettings.json and restart the game.",
              "このメニューの設定ファイルが読めないので、変えた所は残りません。ModMenuSettings.json を直すか消して、ゲームを起動し直してください。");
        private static readonly Txt TxtNoMods = T("No mods found yet", "MOD がまだ見つかっていません");
        private static readonly Txt TxtEnabled = T("Enabled", "入れる");
        private static readonly Txt TxtAdvanced = T("Advanced", "くわしい設定");
        private static readonly Txt TxtDefault = T("default {0}", "初めは {0}");
        private static readonly Txt TxtReset = T("Reset to default", "初めの設定に戻す");
        private static readonly Txt TxtResetSure = T("Click again to reset", "もう一度押すと戻ります");
        private static readonly Txt TxtAll = T("All", "全部");
        private static readonly Txt TxtNone = T("None", "なし");

        private float ValueFor(Row r)
        {
            lock (_pendingLock) { if (_pending.TryGetValue(r, out var v)) return v; }
            return r.Display;
        }

        private void Queue(Row r, float v)
        {
            lock (_pendingLock) { _pending[r] = v; }
        }

        private enum Mark { On, Off, Searching, Missing }

        // the state shown in the left pane: only the on/off row counts
        private Mark MarkOf(Entry en)
        {
            var m = en.Rows[0];
            var b = m.B;   // the game thread may clear it at any time: read it once
            if (!m.Ok || b == null) return m.State == RowState.Searching ? Mark.Searching : Mark.Missing;
            if (m.LiveLocked || m.LiveStopped) return Mark.Off;   // the mod stopped itself, whatever its Enabled says
            return ValueFor(m) > 0.5f ? Mark.On : Mark.Off;
        }

        // the status line under a row that cannot be used yet (grey while searching, red when not found)
        private static void StatusLine(Row r)
        {
            if (r.State == RowState.Searching) Ui.Note(TxtSearching.S);
            else Ui.Text(Ui.Red, TxtMissing.S);
        }

        // The top line: the language buttons, one per entry of Lang.All (English first), and the key on the right. "Language" is always
        // shown in English too, so any reader can find it. Only the volatile Lang.Current is set here; the game thread saves it and hands
        // it to the mods. Button ids do not depend on the language ("###lang_<code>").
        private void DrawTop()
        {
            var cur = Lang.Current ?? Lang.English;
            string own = TxtLanguage.S;   // English when the language has no text for it: then shown once
            string label = cur.Code == "en" || own == TxtLanguage.En ? "Language:" : $"Language / {own}:";
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(label);
            foreach (var l in Lang.All)
            {
                string text = string.IsNullOrEmpty(l.Native) ? l.Code : l.Native;
                Ui.SameLineIfFits(Ui.BoxWidth(text));   // otherwise on the next line
                if (ImGui.RadioButton(text + "###lang_" + l.Code, ReferenceEquals(l, cur))) { Lang.Current = l; _langPicked = true; }
            }
            string key = TxtCloses.F(_key);
            float w = ImGui.CalcTextSize(key + " (?)").X + 8f, right = ImGui.GetWindowContentRegionMax().X;
            float from = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X + ImGui.GetStyle().ItemSpacing.X * 2f;
            if (right - w >= from) ImGui.SameLine(right - w);
            ImGui.PushStyleColor(ImGuiCol.Text, Ui.Grey);
            try { ImGui.TextUnformatted(key); }
            finally { ImGui.PopStyleColor(); }
            Ui.Help(TxtHint.S);
        }

        // the marks are drawn, not typed: the loader's font may not have the circle characters
        private static void DrawMark(ImDrawListPtr dl, Mark k, Vector2 c, float r)
        {
            switch (k)
            {
                case Mark.On:
                    dl.AddCircleFilled(c, r, ImGui.GetColorU32(Ui.Green));
                    break;
                case Mark.Off:
                    dl.AddCircle(c, r, ImGui.GetColorU32(Ui.Grey), 0, 1.5f);
                    break;
                default:
                    uint col = ImGui.GetColorU32(k == Mark.Missing ? Ui.Red : Ui.Grey);
                    float a = r * 0.8f;
                    dl.AddLine(new Vector2(c.X - a, c.Y - a), new Vector2(c.X + a, c.Y + a), col, 2f);
                    dl.AddLine(new Vector2(c.X - a, c.Y + a), new Vector2(c.X + a, c.Y - a), col, 2f);
                    break;
            }
        }

        // the saved selection if that mod is in the list (it may be found or added a few seconds later), otherwise the
        // first supported mod
        private Entry Resolve(Entry[] entries)
        {
            var s = _selected;
            if (!string.IsNullOrEmpty(s)) foreach (var e in entries) if (e.PluginName == s) return e;
            return entries.FirstOrDefault(e => !e.Generic) ?? entries.FirstOrDefault();
        }

        // only what is loaded now is listed
        private static bool Listed(Entry en) => en.Inst != null;

        // the windows around the right pane, to put ImGui's stacks back after another mod's screen (see OwnScreens.cs)
        private IntPtr _rootWin, _menuWin;

        // an exception goes to the copy's seat (see Update); ImGui's window is closed first
        public void Draw()
        {
            if (!_show || _stopped) return;
            bool begun = false, done = false;
            try
            {
                GuiStack.Init(Write);
                _rootWin = GuiStack.Window;
                // the id after "###" is the one of the old separate menu: its window position and size are kept
                const string title = "Mod Menu###ModMenu";
                ImGui.SetNextWindowSize(new Vector2(900, 640), ImGuiCond.FirstUseEver);
                ImGui.SetNextWindowSizeConstraints(new Vector2(560, 340), new Vector2(float.MaxValue, float.MaxValue));
                bool open = true;
                bool visible = ImGui.Begin(title, ref open);
                begun = true;
                _menuWin = GuiStack.Window;
                if (visible)
                {
                    DrawTop();
                    if (_config.Unreadable) Ui.Text(Ui.Red, TxtUnreadable.S);
                    var entries = _entries.Where(Listed).ToArray();
                    DrawPanes(entries, Resolve(entries));
                }
                if (!open) { _show = false; Write("window closed with the X"); }
                done = true;
            }
            finally
            {
                if (begun) { try { if (done ? GuiStack.At(_menuWin) : GuiStack.BackTo(_menuWin, _rootWin)) ImGui.End(); } catch { } }
            }
        }

        private void DrawPanes(Entry[] entries, Entry selected)
        {
            var style = ImGui.GetStyle();
            float lineH = ImGui.GetTextLineHeight();
            float markW = lineH + 4f;
            float stateW = Math.Max(ImGui.CalcTextSize(TxtOn.S).X, ImGui.CalcTextSize(TxtOff.S).X) + 10f;
            float widest = 0f;
            foreach (var en in entries) { try { if (!en.Generic) widest = Math.Max(widest, ImGui.CalcTextSize(en.Title?.S ?? "").X); } catch { } }
            float avail = ImGui.GetContentRegionAvail().X;
            float want = markW + widest + stateW + style.WindowPadding.X * 2 + style.ScrollbarSize;
            float left = Math.Min(Math.Max(want, 220f), Math.Max(170f, avail * 0.42f));

            // left: this author's mods with their state, then the others in a folded part
            ImGui.BeginChild("##modlist", new Vector2(left, 0), ImGuiChildFlags.Border);
            try
            {
                DrawList(entries.Where(e => !e.Generic), selected, lineH, markW, stateW);
                var generic = entries.Where(e => e.Generic).ToArray();
                if (generic.Length > 0)
                {
                    ImGui.Spacing();
                    // open when the mod shown at the start is in there
                    if (selected?.Generic == true) ImGui.SetNextItemOpen(true, ImGuiCond.Once);
                    if (Ui.Fold("others", $"{TxtOther.S} ({generic.Length})")) DrawList(generic, selected, lineH, markW, stateW);
                }
            }
            catch (Exception e) { WarnOnce("list:" + e.GetType().Name, $"list error: {Msg(e)}"); }
            finally { ImGui.EndChild(); }

            ImGui.SameLine();

            // right: only the selected mod
            ImGui.BeginChild("##moddetail", new Vector2(0, 0), ImGuiChildFlags.Border);
            IntPtr pane = GuiStack.Window;
            try
            {
                if (selected == null) Ui.Note(TxtNoMods.S);
                else
                {
                    ImGui.PushID(selected.PluginName);
                    try { DrawEntry(selected); }
                    catch (Exception e) { WarnOnce("draw:" + selected.PluginName, $"draw error {selected.PluginName}: {Msg(e)}"); }
                    finally { if (GuiStack.At(pane)) ImGui.PopID(); }
                }
            }
            finally { if (GuiStack.At(pane)) ImGui.EndChild(); }
        }

        private void DrawList(IEnumerable<Entry> list, Entry selected, float lineH, float markW, float stateW)
        {
            var dl = ImGui.GetWindowDrawList();
            uint white = ImGui.GetColorU32(ImGuiCol.Text), grey = ImGui.GetColorU32(Ui.Grey), green = ImGui.GetColorU32(Ui.Green);
            foreach (var en in list)
            {
                ImGui.PushID(en.PluginName);
                try
                {
                    var k = MarkOf(en);
                    var p = ImGui.GetCursorScreenPos();
                    float right = p.X + ImGui.GetContentRegionAvail().X;
                    // the texts are drawn by hand after the mark; "##sel" is only the id (a plugin name may contain '#' or '%')
                    if (ImGui.Selectable("##sel", ReferenceEquals(en, selected), ImGuiSelectableFlags.None, new Vector2(0, lineH))
                        && _selected != en.PluginName)
                    {
                        _selected = en.PluginName;
                    }
                    bool hovered = ImGui.IsItemHovered();
                    DrawMark(dl, k, new Vector2(p.X + markW * 0.5f, p.Y + lineH * 0.5f), lineH * 0.3f);
                    string name = en.Title?.S ?? en.PluginName;
                    string state = k == Mark.On ? TxtOn.S : k == Mark.Off ? TxtOff.S : "";
                    float end = right - stateW;
                    dl.PushClipRect(p, new Vector2(end, p.Y + lineH + 4f), true);
                    dl.AddText(new Vector2(p.X + markW, p.Y), k == Mark.On ? white : grey, name);
                    dl.PopClipRect();
                    dl.AddText(new Vector2(right - ImGui.CalcTextSize(state).X, p.Y), k == Mark.On ? green : grey, state);
                    // the whole name when it does not fit, and why there is no On or Off
                    if (hovered && state == "") Ui.Tip(name + "\n" + (k == Mark.Searching ? TxtSearching.S : TxtMissing.S));
                    else if (hovered && p.X + markW + ImGui.CalcTextSize(name).X > end) Ui.Tip(name);
                }
                catch (Exception e) { WarnOnce("listitem:" + en.PluginName, $"list item error {en.PluginName}: {Msg(e)}"); }
                finally { ImGui.PopID(); }
            }
        }

        // ---------- the right pane ----------
        private void DrawEntry(Entry en)
        {
            ImGui.SetWindowFontScale(1.2f);
            try { ImGui.PushTextWrapPos(0f); ImGui.TextUnformatted(en.Title?.S ?? en.PluginName); ImGui.PopTextWrapPos(); }
            finally { ImGui.SetWindowFontScale(1f); }
            Ui.Help(en.Help?.S);
            Ui.Note(en.Desc?.S);
            ImGui.Spacing();

            var main = en.Rows[0];
            var mb = main.B;
            bool usable = Usable(main), on = ValueFor(main) > 0.5f;
            // "###on": the id does not change with the language
            if (Ui.Check("on", (main.Label ?? TxtEnabled).S, ref on, main.Help?.S, usable) && usable) Queue(main, on ? 1f : 0f);
            if (!main.Ok) StatusLine(main);
            else
            {
                Ui.Text(main.LiveNote == null && mb?.Calm == true ? Ui.Grey : Ui.Orange, NoteOf(main)?.S);
                if (!on) Ui.Warn(mb?.OffNote?.S);
            }

            bool advanced = false;
            if (en.Parts.Length > 0) { ImGui.Separator(); ImGui.Spacing(); }
            foreach (var p in en.Parts) { if (p.Adv) advanced = true; else DrawPart(p); }
            if (advanced)
            {
                ImGui.Spacing();
                if (Ui.Fold("advanced", TxtAdvanced.S)) foreach (var p in en.Parts) if (p.Adv) DrawPart(p);
            }
            if (en.Rows.Any(r => r.Default != null && Usable(r)))
            {
                ImGui.Spacing();
                if (Ui.Reset(TxtReset.S, TxtResetSure.S)) ResetRows(en);
            }
            if (en.Generic || en.OwnScreen) DrawOwnGui(en);   // also a hosted one
        }

        private static bool Usable(Row r)
        {
            var b = r.B;   // the game thread may clear r.B at any time: read it once
            return r.Ok && b != null && !b.Locked && !r.LiveLocked;
        }

        // every setting of the mod but its on/off row back to the value of a new install
        private void ResetRows(Entry en)
        {
            foreach (var r in en.Rows) if (r.Default is { } v && Usable(r)) Queue(r, v);
            Write($"{en.PluginName}: reset to default");
        }

        private void DrawPart(Part p)
        {
            if (p.All.All(r => r.HideMissing && !r.Ok)) return;
            bool needed = p.Needs == null || ValueFor(p.Needs) > 0.5f;
            if (p.Sub) ImGui.Indent();
            try
            {
                if (p is Row r) DrawRow(r, needed);
                else if (p is Group g) DrawGroup(g, needed);
            }
            finally { if (p.Sub) ImGui.Unindent(); }
        }

        // ---------- groups ----------
        // What a box for several rows shows: true = all on, false = all off, null = they differ. Rows that cannot be used now do not
        // count, unless none can.
        private bool? StateOf(Group g)
        {
            var rows = g.Rows.Where(Usable).ToArray();
            if (rows.Length == 0) rows = g.Rows;
            if (g.Gate != null)
            {
                if (ValueFor(g.Gate) <= 0.5f) return false;
                if (rows.Any(r => r != g.Gate)) rows = rows.Where(r => r != g.Gate).ToArray();
            }
            int on = rows.Count(r => ValueFor(r) > 0.5f);
            return on == rows.Length ? true : on == 0 ? false : null;
        }

        private void SetAll(Group g, bool on)
        {
            foreach (var r in g.Rows) if (Usable(r)) Queue(r, on ? 1f : 0f);
        }

        private void DrawGroup(Group g, bool needed)
        {
            string id = g.Rows[0].Id;
            if (g.Kind == GroupKind.Box)
            {
                int usable = g.Rows.Count(Usable);
                if (Ui.CheckAll(id, g.Label.S, StateOf(g), out bool now, g.Help?.S, usable > 0 && needed)) SetAll(g, now);
                if (usable == g.Rows.Length) return;
                if (g.Rows.FirstOrDefault(r => !r.Ok) is { } lost) StatusLine(lost);
                else if (usable > 0) Ui.Warn(PartOnly.S);
                else Ui.Warn(g.Rows.Select(NoteOf).FirstOrDefault(n => n != null)?.S);
                return;
            }
            if (g.Kind == GroupKind.Line)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(g.Label.S);
                Ui.Help(g.Help?.S);
                foreach (var r in g.Rows)
                {
                    Ui.SameLineIfFits(Ui.BoxWidth(r.Label.S, r.Help?.S));
                    DrawBox(r, needed);
                }
                foreach (var r in g.Rows) Under(r);
                return;
            }
            int on = g.Rows.Count(r => ValueFor(r) > 0.5f);
            ImGui.Spacing();
            if (!Ui.Fold(id, $"{g.Label.S}: {on} / {g.Rows.Length}")) return;
            if (ImGui.Button(TxtAll.S + "###all")) SetAll(g, true);
            ImGui.SameLine();
            if (ImGui.Button(TxtNone.S + "###none")) SetAll(g, false);
            float cell = g.Rows.Max(r => Ui.BoxWidth(r.Label.S, r.Help?.S)) + ImGui.GetStyle().ItemSpacing.X, x0 = ImGui.GetCursorPosX();
            int columns = Math.Max(1, (int)(ImGui.GetContentRegionAvail().X / cell));
            for (int i = 0; i < g.Rows.Length; i++)
            {
                if (i % columns != 0) ImGui.SameLine(x0 + i % columns * cell);
                DrawBox(g.Rows[i], needed);
            }
            foreach (var r in g.Rows) Under(r);
        }

        // ---------- rows ----------
        private static Txt NoteOf(Row r) => r.LiveNote ?? r.B?.Note;

        // what a row has to say about itself: not found, or a note (why it is locked)
        private static void Under(Row r)
        {
            if (!r.Ok) StatusLine(r);
            else Ui.Warn(NoteOf(r)?.S);
        }

        private void DrawBox(Row r, bool needed)
        {
            bool usable = Usable(r) && needed;
            float v = ValueFor(r);
            // a value between off and on: one row that stands for several settings, and they differ
            bool? state = v > 0.99f ? true : v < 0.01f ? false : null;
            if (Ui.CheckAll(r.Id, r.Label?.S ?? r.Id, state, out bool now, r.Help?.S, usable) && usable) Queue(r, now ? 1f : 0f);
        }

        private void DrawRow(Row r, bool needed)
        {
            bool usable = Usable(r) && needed;
            float v = ValueFor(r);
            string label = r.Label?.S ?? r.Id;
            if (r.Button)
            {
                ImGui.Spacing();
                bool busy = v > 0.5f, clicked;
                Ui.Lock(!usable || busy);
                try { clicked = ImGui.Button(label + "###" + r.Id); }
                finally { Ui.Unlock(!usable || busy); }
                Ui.Help(r.Help?.S);
                if (clicked && usable && !busy) Queue(r, 1f);
            }
            else if (!r.IsSlider) DrawBox(r, needed);
            else if (r.Choices != null)
            {
                // "###<row id>.<n>" keeps the ids the same in every language
                ImGui.TextUnformatted(label);
                Ui.Help(r.Help?.S);
                int cur = (int)Math.Round(v);
                for (int k = 0; k < r.Choices.Length; k++)
                {
                    int val = (int)r.Min + k;
                    if (Ui.Pick(r.Id + "." + val, r.Choices[k].S, cur == val, null, usable) && usable && cur != val) Queue(r, val);
                }
            }
            else
            {
                string normal = r.Default is { } d ? TxtDefault.F(Printf(r.UnitFmt.S, d)) : null;
                if (Ui.Slider(r.Id, label, ref v, r.Min, r.Max, r.UnitFmt.S, normal, r.Help?.S, usable))
                {
                    float snapped = r.Min + (float)Math.Round((v - r.Min) / r.Step) * r.Step;
                    snapped = Math.Clamp((float)Math.Round(snapped, 3), r.Min, r.Max);
                    if (Math.Abs(snapped - ValueFor(r)) > 0.0001f) Queue(r, snapped);
                }
            }
            Under(r);
        }

        // a slider's value as ImGui writes it: the formats of this menu have one %.<n>f or %.<n>g
        private static readonly System.Text.RegularExpressions.Regex PrintfRx = new(@"%\.(\d)([fg])");
        private static string Printf(string format, float v) =>
            PrintfRx.Replace(format, m => ((double)v).ToString((m.Groups[2].Value == "f" ? "F" : "G") + m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), 1)
                    .Replace("%%", "%");
    }
}
