// Rows of the window and the generic ways to reach another plugin's settings by reflection.
#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using SharpPluginLoader.Core;

namespace EmbeddedModMenu
{
    internal sealed class Binding
    {
        public Func<float> Get;              // 1/0 for on/off rows
        public Action<float> Set;
        public Func<float, bool> Allowed;     // null = always
        public Txt Note;                      // shown under the row
        public bool Calm;                     // Note is only information (grey), not a warning (orange)
        public Txt OffNote;                   // shown under the row only while it is off
        public bool Locked;                   // nothing can be changed (shown greyed)
        // true when the target plugin saves this value in its own json (then it is not kept in ModMenuSettings.json)
        public bool SavesItself;
        // called on the game thread whenever the row is read; a non-null result is shown under the row instead of Note
        // (for a state the plugin finds out only after the menu has bound the row)
        public Func<Txt> NoteNow;
        // called on the game thread whenever the row is read or set; true = locked now (for a flag the plugin can clear
        // later in the session). Locked above is the lock known when the row was bound.
        public Func<bool> LockedNow;
        // only for an on/off row that can still be switched off: true = the mod stopped itself, so the list shows it as off
        public Func<bool> StoppedNow;
        // only for a row locked by a startup check when it was bound: true = the check has passed since then, so the row is
        // bound again (asked on the game thread at every search)
        public Func<bool> Again;
    }

    internal sealed class NotReadyException : Exception { public NotReadyException(string m) : base(m) { } }
    internal sealed class MissingMemberException2 : Exception { public MissingMemberException2(string m) : base(m) { } }

    // why a row is (not) usable; compared in code instead of the shown text, so it works in every language
    internal enum RowState { Searching, Found, Missing }

    // something in the right pane: a row, or a group that shows several rows as one thing
    internal abstract class Part
    {
        public Txt Label;                     // short, no brackets (the main switch uses "Enabled")
        public Txt Help;                      // the text on hover over the (?): one or two short sentences
        public bool Sub;                      // drawn one step further in (a setting of the box above it)
        public bool Adv;                      // drawn in the folded part "Advanced"
        public string NeedsId;                // greyed out while the row with this id is off (null = never)
        public Row Needs;
        public abstract IEnumerable<Row> All { get; }
    }

    internal enum GroupKind
    {
        Box,       // one box that shows and sets all rows at once
        Line,      // the boxes of the rows next to each other, behind the label
        Fold,      // the boxes of the rows in columns, in a folded part with All and None
    }

    // The rows of a group are ordinary rows: each is found, set and saved under its own id, as if it were drawn by itself. A group has no
    // id and no value of its own, so the values saved by any version of the menu stay valid.
    internal sealed class Group : Part
    {
        public GroupKind Kind;
        public Row[] Rows;
        public Row Gate;                      // Box: one of the rows; while it is off the others do nothing, so the box is off
        public override IEnumerable<Row> All => Rows;
    }

    internal sealed class Row : Part
    {
        public string Id;
        public bool IsSlider;
        public float Min, Max, Step;
        public Txt UnitFmt;                   // the printf text of the slider's value (for example "%.3g m")
        public Txt[] Choices;                 // named choices for the values Min, Min+1, ...
        public bool Button;                   // an on/off setting that the mod sets back by itself: drawn as a button
        public float? Default;                // the value of a new install; null = "Reset to default" leaves the row alone
        public string AskDefault;             // the default depends on the mod's version: this bool of a new settings object of the mod
        public override IEnumerable<Row> All { get { yield return this; } }
        public bool StoreOverride = true;     // false: not kept in ModMenuSettings.json
        public bool HideMissing;              // not drawn until found (a setting only newer versions of its mod have)
        public Func<IPlugin, Binding> Bind;
        public Entry Owner;

        // game thread
        public Binding B;
        public float? Original;
        public float Seen;
        // read by the render thread
        public volatile bool Ok;
        public volatile RowState State = RowState.Searching;   // why it is not usable (while Ok is false)
        public float Display;
        public volatile Txt LiveNote;         // the last result of B.NoteNow (set by the game thread)
        public volatile bool LiveLocked;      // the last result of B.LockedNow (set by the game thread)
        public volatile bool LiveStopped;     // the last result of B.StoppedNow (set by the game thread)
    }

    internal sealed class Entry
    {
        public string PluginName;             // IPlugin.Name, compared exactly by IPlugin.GetInstance
        public Txt Title;                     // the title of the mod's page
        public Txt Desc;                      // one short sentence under the title
        public Txt OldTitle, OldDesc;         // the same for versions without a screen of their own (null = no difference)
        public Txt NewTitle, NewDesc;         // then: the usual ones
        public Txt Help;                      // more about it, on hover
        public bool Generic;                  // an unknown mod (events on/off only)
        public bool OwnScreen;                // a supported mod that draws its settings itself (shown under the on/off row)
        public bool Hosted;                   // no entry here, but this menu is built into it: OwnScreen is set too
        public List<Row> Rows = new();        // every row, also those inside a group. Rows[0] is the on/off row
        public Part[] Parts = Array.Empty<Part>();   // what is drawn under the on/off row
        // game thread
        public bool LangGiven;                // this instance was told the menu's language
        public volatile IPlugin Inst;         // also read by the render thread (the mod's own settings screen)
        public volatile bool Searching = true;
    }

    internal sealed partial class Menu
    {
        // ---------- reflection helpers ----------
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        private static FieldInfo FindField(Type t, string n)
        {
            for (var x = t; x != null; x = x.BaseType) { var f = x.GetField(n, All); if (f != null) return f; }
            return null;
        }

        private static PropertyInfo FindProp(Type t, string n)
        {
            for (var x = t; x != null; x = x.BaseType) { var p = x.GetProperty(n, All); if (p != null) return p; }
            return null;
        }

        private static MethodInfo FindMethod(Type t, string n, Type[] args)
        {
            for (var x = t; x != null; x = x.BaseType) { var m = x.GetMethod(n, All, null, args, null); if (m != null) return m; }
            return null;
        }

        private sealed class Acc
        {
            public FieldInfo F; public PropertyInfo P;
            public Type Type => F?.FieldType ?? P.PropertyType;
            public object Get(object o) => F != null ? F.GetValue(F.IsStatic ? null : o) : P.GetValue(o);
            public void Set(object o, object v) { if (F != null) F.SetValue(F.IsStatic ? null : o, v); else P.SetValue(o, v); }
        }

        private static Acc FindAcc(Type t, string n)
        {
            var f = FindField(t, n);
            if (f != null) return new Acc { F = f };
            var p = FindProp(t, n);
            if (p != null && p.CanRead && p.CanWrite) return new Acc { P = p };
            return null;
        }

        // the object held in a field of the plugin (config objects); re-read on every use, so a replaced object is followed
        private static Func<object> Holder(IPlugin p, string field)
        {
            var f = FindField(p.GetType(), field) ?? throw new MissingMemberException2(field);
            return () => f.GetValue(f.IsStatic ? null : p);
        }

        private static Acc Typed(object o, string holder, string name, Type type)
        {
            var a = FindAcc(o.GetType(), name) ?? throw new MissingMemberException2($"{holder}.{name}");
            if (a.Type != type) throw new MissingMemberException2($"{holder}.{name} is {a.Type.Name}, not {type.Name}");
            return a;
        }

        // a private bool field of the plugin; null when it is missing or not a bool
        private static bool? FlagOf(IPlugin p, string field)
        {
            var f = FindField(p.GetType(), field);
            if (f == null || f.FieldType != typeof(bool)) return null;
            return (bool)f.GetValue(f.IsStatic ? null : p);
        }

        private static Binding BoolOf(IPlugin p, string holder, string name)
        {
            var h = Holder(p, holder);
            var o = h() ?? throw new NotReadyException(holder + " is null");
            var a = Typed(o, holder, name, typeof(bool));
            return new Binding
            {
                Get = () => { var x = h(); return x != null && (bool)a.Get(x) ? 1f : 0f; },
                Set = v => { var x = h(); if (x != null) a.Set(x, v > 0.5f); },
            };
        }

        // an on/off binding the other way round (on = the setting is false)
        private static Binding Not(Binding b) => new Binding
        {
            Get = () => b.Get() > 0.5f ? 0f : 1f,
            Set = v => b.Set(v > 0.5f ? 0f : 1f),
            Allowed = b.Allowed == null ? null : v => b.Allowed(v > 0.5f ? 0f : 1f),
            Note = b.Note, OffNote = b.OffNote, Locked = b.Locked, SavesItself = b.SavesItself, NoteNow = b.NoteNow, LockedNow = b.LockedNow,
        };

        // the value a bool setting has in a new install of the version that is loaded: that of a new settings object. null = unknown
        private static float? NewInstall(IPlugin p, string holder, string name)
        {
            try
            {
                var t = FindField(p.GetType(), holder)?.FieldType;
                return t != null && FindAcc(t, name)?.Get(Activator.CreateInstance(t)) is bool b ? (b ? 1f : 0f) : null;
            }
            catch { return null; }
        }

        private static Binding FloatOf(IPlugin p, string holder, string name, Action after = null)
        {
            var h = Holder(p, holder);
            var o = h() ?? throw new NotReadyException(holder + " is null");
            var a = Typed(o, holder, name, typeof(float));
            return new Binding
            {
                Get = () => { var x = h(); return x != null ? (float)a.Get(x) : 0f; },
                Set = v => { var x = h(); if (x == null) return; a.Set(x, v); after?.Invoke(); },
            };
        }

        // an int setting shown as a slider. The value written is rounded and kept within min..max here, so a plugin that
        // checks the range only at load never gets a value out of range.
        private static Binding IntOf(IPlugin p, string holder, string name, int min, int max)
        {
            var h = Holder(p, holder);
            var o = h() ?? throw new NotReadyException(holder + " is null");
            var a = Typed(o, holder, name, typeof(int));
            return new Binding
            {
                Get = () => { var x = h(); return x != null ? (float)(int)a.Get(x) : 0f; },
                Set = v => { var x = h(); if (x != null) a.Set(x, Math.Clamp((int)Math.Round(v), min, max)); },
            };
        }

        // An instance the menu has known for less than 5 s may still be inside its OnLoad: SharpPluginLoader lists the new
        // instance of a DLL reloaded while the game runs before it calls OnLoad on its file-watcher thread. A startup-check
        // flag that is still false then is not trusted yet; the row throws NotReadyException and is bound again later.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IPlugin, object> FirstSeen = new();
        private static bool Young(IPlugin p)
        {
            double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            double first = (double)FirstSeen.GetValue(p, _ => now);
            return now - first < 5.0;
        }

        private static readonly Txt StartupOff =
            T("This mod switched itself off when the game started, so it cannot be turned on. SharpPluginLoader's log says why.",
              "この MOD は、ゲームの起動のときに自分で止まったので、入れられません。わけは SharpPluginLoader の記録に出ています。");

        // Several mods keep the result of their startup check in a private bool _ready (set in OnLoad). When it is false
        // the plugin does nothing whatever its Enabled says, so the row is locked and shown off with a note instead of a
        // switch that does nothing. A missing _ready means no lock (the plugin checks it itself anyway).
        // Some mods clear the flag later in the session (a safety stop): then the row is locked live, with another note, and the
        // list shows the mod as off.
        private static Binding WhenReady(IPlugin p, Func<IPlugin, Binding> bind, Txt note = null)
        {
            if (FlagOf(p, "_ready") == false)
            {
                if (Young(p)) throw new NotReadyException("_ready is false (startup check may not have finished yet)");
                return new Binding
                {
                    Get = () => 0f,
                    Set = v => { },
                    Allowed = v => false,
                    Locked = true,
                    Note = note ?? StartupOff,
                    Again = () => FlagOf(p, "_ready") == true,
                };
            }
            var ready = LiveFlag(p, "_ready", true);
            return LockWhile(bind(p), ready == null ? null : () => !ready(), CheckStopped);
        }

        // A setting of a mod whose startup checks stopped it (private bool _ready false, set in OnLoad): it does nothing,
        // so it is locked as it is. The main switch above it says why. A missing _ready means no lock.
        private static Binding ReadySub(IPlugin p, Binding b)
        {
            if (FlagOf(p, "_ready") == false)
            {
                if (Young(p)) throw new NotReadyException("_ready is false (startup check may not have finished yet)");
                b.Locked = true;
                b.Again = () => FlagOf(p, "_ready") == true;
            }
            return b;
        }

        // a private bool of the plugin, read again on every call; null when it is missing or not a bool. A read that fails
        // gives whenFails.
        private static Func<bool> LiveFlag(IPlugin p, string field, bool whenFails)
        {
            var f = FindField(p.GetType(), field);
            if (f == null || f.FieldType != typeof(bool)) return null;
            object target = f.IsStatic ? null : p;
            return () => { try { return (bool)f.GetValue(target); } catch { return whenFails; } };
        }

        // true while any of these flags is set; null when none of them exists
        private static Func<bool> AnyOf(params Func<bool>[] flags)
        {
            var list = flags.Where(x => x != null).ToArray();
            if (list.Length == 0) return null;
            return () => list.Any(x => x());
        }

        // locks the row live (read again whenever the row is read or set) while stopped() is true, with this note
        private static Binding LockWhile(Binding b, Func<bool> stopped, Txt note)
        {
            if (stopped == null) return b;
            var locked = b.LockedNow;
            var noteNow = b.NoteNow;
            b.LockedNow = () => stopped() || (locked != null && locked());
            b.NoteNow = () => stopped() ? note : noteNow?.Invoke();
            return b;
        }

        // for a main switch: while stopped() is true, "on" is refused and the note says why; "off" is still allowed
        private static Binding RefuseOnWhile(Binding b, Func<bool> stopped, Func<Txt> note)
        {
            if (stopped == null) return b;
            var allowed = b.Allowed;
            var noteNow = b.NoteNow;
            b.Allowed = v => (v < 0.5f || !stopped()) && (allowed == null || allowed(v));
            b.NoteNow = () => stopped() ? note() : noteNow?.Invoke();
            b.StoppedNow = stopped;
            return b;
        }

        private static readonly Txt CheckFailed = T("Not usable in this game start: its startup check failed.", "起動のときの確かめで、この働きは使えませんでした。");
        private static readonly Txt CheckStopped =
            T("Stopped by the mod's own safety check. Restart the game to use it again.",
              "MOD 自身の安全のための確かめで止まりました。ゲームを起動し直すと、また使えます。");

        // A setting whose work depends on one of the plugin's own checks (a private bool, true = usable). False when the row
        // is bound: the startup check failed, the box is locked (still showing the setting) with a note. True then: read
        // again live, since some mods clear the flag later in the session (a safety stop); the box is then locked with
        // another note. A missing flag means no lock.
        private static Binding CheckedBy(IPlugin p, string okField, Binding b)
        {
            var ok = LiveFlag(p, okField, false);
            if (ok == null) return b;
            if (!ok())
            {
                if (Young(p)) throw new NotReadyException(okField + " is false (startup check may not have finished yet)");
                b.Locked = true;
                b.Note = CheckFailed;
                b.Again = ok;
                return b;
            }
            return LockWhile(b, () => !ok(), CheckStopped);
        }

        // ---------- SharpPluginLoader internals (by reflection, read and event flags only) ----------
        private static object _pm;
        private static MethodInfo _getPlugins, _getPluginData;

        private static bool InitPm()
        {
            if (_pm != null) return true;
            var t = typeof(IPlugin).Assembly.GetType("SharpPluginLoader.Core.PluginManager");
            if (t == null) return false;
            _pm = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
            _getPlugins = t.GetMethod("GetPlugins", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            _getPluginData = t.GetMethod("GetPluginData", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(IPlugin) }, null);
            return _pm != null;
        }

        private static IPlugin[] AllPlugins()
        {
            if (!InitPm() || _getPlugins == null) return Array.Empty<IPlugin>();
            return _getPlugins.Invoke(_pm, null) as IPlugin[] ?? Array.Empty<IPlugin>();
        }

        // Soft off for a plugin this menu does not know: clear its event flags (Core reads them before every dispatch), so it
        // stops getting events. Its own hooks, if any, keep running. The events that say a monster is gone or a quest is over
        // are never cleared: a plugin that keeps monsters from OnMonsterCreate drops them there, and without these events it
        // would use freed game memory after it is switched on again.
        private static readonly FieldInfo[] EventFlags = typeof(PluginData)
            .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(f => f.FieldType == typeof(bool) && f.Name.StartsWith("On", StringComparison.Ordinal))
            .ToArray();

        private static readonly HashSet<string> CleanUpEvents = new()
        {
            "OnMonsterDeath", "OnMonsterDestroy", "OnQuestLeave", "OnQuestReturn", "OnQuestComplete", "OnQuestFail", "OnQuestCancel", "OnQuestAbandon",
        };

        private static readonly Txt NothingToStop =
            T("This mod runs, but it cannot be switched here.", "この MOD は動いていますが、ここでは入り切りできません。");

        private static Binding EventsOf(IPlugin p)
        {
            // loaded again as a version with this menu built in: its events may run this very menu. AddUnknownPlugins lists it anew.
            if (EmbeddedMenu.IsHost(p)) throw new NotReadyException("it has this menu built in now");
            if (!InitPm() || _getPluginData == null) throw new MissingMemberException2("PluginManager.GetPluginData");
            var data = _getPluginData.Invoke(_pm, new object[] { p }) as PluginData ?? throw new NotReadyException("no plugin data");
            if (EventFlags.Length == 0) throw new MissingMemberException2("PluginData event flags");
            var stoppable = EventFlags.Where(f => !CleanUpEvents.Contains(f.Name)).ToArray();
            var on = stoppable.Where(f => (bool)f.GetValue(data)).ToArray();
            if (on.Length == 0)
            {
                // it only sets its own hooks in OnLoad, or gets only events that are never stopped: shown on and locked
                return new Binding
                {
                    Get = () => 1f,
                    Set = v => { },
                    Allowed = v => false,
                    Locked = true,
                    Note = NothingToStop,
                    Again = () => stoppable.Any(f => (bool)f.GetValue(data)),
                };
            }
            return new Binding
            {
                Get = () => on.Any(f => (bool)f.GetValue(data)) ? 1f : 0f,
                Set = v => { bool b = v > 0.5f; foreach (var f in on) f.SetValue(data, b); },
            };
        }

        // ---------- building rows ----------
        private static Row Switch(string id, Func<IPlugin, Binding> bind, bool store = true) =>
            new Row { Id = id, Bind = bind, StoreOverride = store };

        // an on/off row with its own label. on = its value in a new install
        private static Row Box(string id, Txt label, Txt help, bool on, Func<IPlugin, Binding> bind, bool store = true) =>
            new Row { Id = id, Label = label, Help = help, Default = on ? 1f : 0f, Bind = bind, StoreOverride = store };

        // the default of this box differs between the versions of the mod: it is asked of the loaded one
        private static Row AskDefault(string setting, Row r) { r.AskDefault = setting; return r; }

        // unit: how the value is written, a printf text
        private static Row Slider(string id, Txt label, Txt help, float min, float max, float step, float normal, Txt unit, Func<IPlugin, Binding> bind) =>
            new Row { Id = id, Label = label, Help = help, IsSlider = true, Min = min, Max = max, Step = step, Default = normal, Bind = bind, UnitFmt = unit };

        // one of a few named choices for the values 1, 2, ...
        private static Row Choice(string id, Txt label, Txt help, int normal, Func<IPlugin, Binding> bind, params Txt[] choices) =>
            new Row { Id = id, Label = label, Help = help, IsSlider = true, Min = 1f, Max = choices.Length, Step = 1f, Default = normal, Bind = bind, Choices = choices };

        // one box for settings that nobody sets one by one. firstIsGate: the others do nothing while the first one is off
        private static Group OneBox(Txt label, Txt help, bool firstIsGate, params Row[] rows) =>
            new Group { Kind = GroupKind.Box, Label = label, Help = help, Rows = rows, Gate = firstIsGate ? rows[0] : null };

        // boxes next to each other
        private static Group OneLine(Txt label, Txt help, params Row[] rows) => new Group { Kind = GroupKind.Line, Label = label, Help = help, Rows = rows };

        // many boxes of the same kind, folded away
        private static Group Folded(Txt label, Txt help, params Row[] rows) => new Group { Kind = GroupKind.Fold, Label = label, Help = help, Rows = rows };

        private static T1 Sub<T1>(T1 p) where T1 : Part { p.Sub = true; return p; }          // one step further in
        private static T1 Adv<T1>(T1 p) where T1 : Part { p.Adv = true; return p; }          // in the folded part "Advanced"
        private static T1 Needs<T1>(string id, T1 p) where T1 : Part { p.NeedsId = id; return p; }   // greyed out while that row is off

        // on: the on/off row of the mod
        private static Entry E(string plugin, Txt title, Txt desc, Txt help, Row on, params Part[] parts)
        {
            var e = new Entry { PluginName = plugin, Title = title, Desc = desc, Help = help, Parts = parts };
            e.Rows.Add(on);
            foreach (var p in parts) e.Rows.AddRange(p.All);
            foreach (var r in e.Rows) r.Owner = e;
            foreach (var p in parts) if (p.NeedsId != null) p.Needs = e.Rows.First(r => r.Id == p.NeedsId);
            return e;
        }

        // A mod that draws its own settings screen: only the on/off row (its _config.Enabled) is made here.
        // now (a mod whose Enabled is only its state right now): the label of the box; nothing is kept here then.
        private static Entry Own(string plugin, Txt title, Txt desc, Txt help = null, Txt now = null, Txt nowHelp = null)
        {
            var on = Switch(plugin + ".Enabled", p => WhenReady(p, x => BoolOf(x, "_config", "Enabled")), store: now == null);
            on.Label = now;
            on.Help = nowHelp;
            var e = E(plugin, title, desc, help, on);
            e.OwnScreen = true;
            return e;
        }

        // ---------- a mod with this menu built in that this menu version has no entry for ----------
        private static readonly Txt HostedDesc =
            T("This mod is newer than this menu.", "このメニューより新しい MOD です。");
        private static readonly Txt HostedNoSwitch =
            T("This mod cannot be switched here.", "この MOD は、ここでは入り切りできません。");

        // Its events are never stopped (they may be what runs this very menu): the row is the bool "Enabled" of its own settings.
        // The row id starts with the DLL's name, as in Entries.cs, so the saved choice stays valid when a later menu version has an
        // entry for the mod.
        private static Entry Hosted(IPlugin p, string name)
        {
            string dll = DllNameOf(p) ?? name;
            var e = E(dll, Txt.Raw(name), HostedDesc, null, Switch(dll + ".Enabled", HostedEnabled));
            e.OwnScreen = e.Hosted = true;
            return e;
        }

        // the field of a plugin with its settings object: its class comes from the same mod and has this setting. "_config" first, then a
        // class that SharpPluginLoader saves (IConfig), then any other. null = none
        private static FieldInfo SettingsField(IPlugin p, string setting, Type type)
        {
            var asm = p.GetType().Assembly;
            return p.GetType().GetFields(All)
                .Where(f => f.FieldType.Assembly == asm && !f.FieldType.IsValueType && FindAcc(f.FieldType, setting)?.Type == type)
                .OrderBy(f => f.Name == "_config" ? 0 : typeof(SharpPluginLoader.Core.Configuration.IConfig).IsAssignableFrom(f.FieldType) ? 1 : 2)
                .FirstOrDefault();
        }

        // The settings screens of the mods have no language buttons: their setting Language ("en" or "ja") follows the menu's. The mod
        // saves its own json when it sees the change. True when there is nothing more to do for this instance.
        private bool GiveLanguage(Entry en)
        {
            var p = en.Inst;
            if (p == null || !en.OwnScreen) return true;
            try
            {
                var f = SettingsField(p, "Language", typeof(string));
                if (f == null) return true;
                object o = f.GetValue(f.IsStatic ? null : p);
                if (o == null) return false;   // not loaded yet
                var a = FindAcc(f.FieldType, "Language");
                string now = (a.Get(o) as string ?? "").Trim().ToLowerInvariant(), want = Lang.Code == "ja" ? "ja" : "en";
                if (now == want) return true;
                if (now != "" && now != "en" && now != "ja") return true;   // it knows other languages: left alone
                a.Set(o, want);
                Write($"{en.PluginName}: its Language set to {want}");
            }
            catch (Exception e) { WriteOnce("language:" + en.PluginName, $"{en.PluginName}: its Language could not be set: {Msg(e)}"); }
            return true;
        }

        private static Binding HostedEnabled(IPlugin p)
        {
            var found = SettingsField(p, "Enabled", typeof(bool));
            if (found != null) return WhenReady(p, x => BoolOf(x, found.Name, "Enabled"));
            if (Young(p)) throw new NotReadyException("no settings object with Enabled yet");
            return new Binding { Get = () => 1f, Set = v => { }, Allowed = v => false, Locked = true, Note = HostedNoSwitch };
        }
    }
}
