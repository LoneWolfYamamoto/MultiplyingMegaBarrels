// The Mod Menu that is built into every mod of this author (menu version: MenuVersion below).
//
// The files of this folder are the same in every mod. A mod only calls the four methods of EmbeddedMenu from its plugin
// class: Attach in OnLoad, Update in OnUpdate, Draw in OnImGuiFreeRender, Detach in OnUnload. Nothing here depends on the mod
// it is built into, and there is no plugin class here.
//
// When several mods with this menu are installed, only one of the copies works: the leader. The others only count their calls.
//   - SharpPluginLoader loads every plugin in a load context of its own, so the copies cannot see each other's types. They meet
//     in one table of plain .NET objects, kept in the process under a fixed name (AppDomain data).
//   - Leader = the highest menu version. The same version: the plugin file name that comes first in ordinal order.
//   - A copy whose OnUpdate or OnImGuiFreeRender is not called any more (its events were switched off) is passed over while the
//     other copies still get theirs; it counts again as soon as it is called again.
//   - A mod that is unloaded takes its record out of the table and the next copy goes on. The table holds only a weak reference
//     to each copy, so it never keeps an unloaded mod alive.
//   - While the old separate plugin "ModMenu" is loaded, the leader stands down.
// An error in here is caught here: it is never thrown into the mod that hosts the menu.
//
// THE TABLE IS A FIXED AGREEMENT between all menu versions, also future ones. Never change the key, the names below, their types,
// the order in Better() or the meaning of "stop". A later version may add names. Protocol is the number of the agreement; raise
// it together with MenuVersion when names are added that a version relies on.
//   table   Dictionary<string, object>, also the lock for everything in it
//     "hosts"    List<Dictionary<string, object>>, one record per copy
//     "rev"      long[1], raised at every change that can change the leader
//     "active"   string, the id of the copy that runs the menu now (missing: none)
//   record
//     "id"       string, unique per load        "plugin"  string, IPlugin.Name       "dll"   string, the plugin's file name
//     "version"  string, the menu version       "protocol" int
//     "call"     WeakReference to a Func<string, object, object>; ("stop", id of the new leader) = save and stop at once
//     "beat"     long[2], raised at every OnUpdate [0] and OnImGuiFreeRender [1]
//     "silent"   bool[2], set by another copy when beat [0] or [1] stands still; cleared by its owner
//     "broken"   bool[1], set by its owner when its menu gave up after repeated errors
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using SharpPluginLoader.Core;

namespace EmbeddedModMenu
{
    internal static class EmbeddedMenu
    {
        public const string MenuVersion = "1.0.13";
        public const int Protocol = 1;
        public const string TableKey = "LoneWolfYamamoto.ModMenu.Hosts";
        // process data next to the table: true while the leading menu draws the settings screen of a mod (see Ui.InMenu). A fixed name too
        public const string InMenuKey = "LoneWolfYamamoto.ModMenu.InMenu";

        private static volatile HostSeat _seat;

        // OnLoad: the first line, before the mod's own checks (a mod that switches itself off can still show the menu)
        public static void Attach(IPlugin host)
        {
            try { AttachCore(host); }
            catch (Exception e) { Complain("the menu could not be set up in this mod", e); }
        }

        // OnUpdate: the first line, before any return
        public static void Update()
        {
            var s = _seat;
            if (s == null) return;
            try { s.Update(); }
            catch (Exception e) { Complain("update", e); }
        }

        // OnImGuiFreeRender: the first line, before any return
        public static void Draw()
        {
            var s = _seat;
            if (s == null) return;
            try { s.Draw(); }
            catch (Exception e) { Complain("draw", e); }
        }

        // OnUnload: the first line
        public static void Detach()
        {
            try
            {
                var s = _seat;
                _seat = null;
                s?.Leave();
            }
            catch (Exception e) { Complain("detach", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AttachCore(IPlugin host)
        {
            if (host == null || _seat != null) return;
            _seat = new HostSeat(host);
        }

        private static readonly HashSet<string> Complained = new();
        internal static void Complain(string where, Exception e)
        {
            try
            {
                lock (Complained) { if (!Complained.Add(where + e.GetType().Name)) return; }
                Log.Warn($"[ModMenu] {where}: {e.GetType().Name}: {e.Message}");
            }
            catch { }
        }

        // whether a loaded plugin has this menu built in (any version): such a plugin's events are never stopped by the menu
        internal static bool IsHost(IPlugin p)
        {
            try
            {
                var asm = p.GetType().Assembly;
                if (asm.GetType(typeof(EmbeddedMenu).FullName, false) != null) return true;
                return HostSeat.Records().Any(r => (r.TryGetValue("dll", out var d) ? d as string : null) == asm.GetName().Name);
            }
            catch { return true; }   // not known: better no switch than one that stops the menu
        }
    }

    // this copy's place in the table, and the menu while this copy is the leader
    internal sealed class HostSeat
    {
        private const int CheckEvery = 60;      // own calls between two looks at the leader's beat
        private const int StillChecks = 3;      // that many looks without a new beat: silent
        private const int MaxFailures = 60;     // failed calls in a row before this copy gives up
        private const double StandaloneEvery = 2.0;

        private readonly string _id = Guid.NewGuid().ToString("N");
        private readonly string _name, _dll;
        private readonly Dictionary<string, object> _table, _record;
        private readonly List<Dictionary<string, object>> _hosts;
        private readonly long[] _rev;
        private readonly long[] _beat = new long[2];
        private readonly bool[] _silent = new bool[2], _broken = new bool[1];
        private readonly Func<string, object, object> _call;   // kept alive here; the table only has a weak reference to it

        private long _seenRev = -1;
        private volatile bool _leads;
        private volatile Menu _menu;
        private volatile bool _left;

        private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        private double _nextStandalone;
        private bool _standalone;

        public HostSeat(IPlugin host)
        {
            _name = host.Name ?? "";
            _dll = host.GetType().Assembly.GetName().Name ?? _name;
            MenuSettings.FindFolder();
            _call = Answer;
            _table = Table(true) ?? throw new InvalidOperationException("the table of the menu copies has an unknown form");
            _record = new Dictionary<string, object>
            {
                ["id"] = _id, ["plugin"] = _name, ["dll"] = _dll,
                ["version"] = EmbeddedMenu.MenuVersion, ["protocol"] = EmbeddedMenu.Protocol,
                ["call"] = new WeakReference(_call), ["beat"] = _beat, ["silent"] = _silent, ["broken"] = _broken,
            };
            lock (_table)
            {
                _hosts = _table["hosts"] as List<Dictionary<string, object>> ?? throw new InvalidOperationException("no list of menu copies");
                _rev = _table["rev"] as long[] ?? throw new InvalidOperationException("no change counter of the menu copies");
                _hosts.Add(_record);
                Raise();
            }
        }

        // ---------- the table ----------
        private static Dictionary<string, object> Table(bool create)
        {
            var domain = AppDomain.CurrentDomain;   // the same object in every load context
            lock (domain)
            {
                var o = domain.GetData(EmbeddedMenu.TableKey);
                if (o == null && create)
                {
                    o = new Dictionary<string, object> { ["hosts"] = new List<Dictionary<string, object>>(), ["rev"] = new long[1] };
                    domain.SetData(EmbeddedMenu.TableKey, o);
                }
                return o as Dictionary<string, object>;
            }
        }

        // copies of the list only; the records themselves are the shared ones
        internal static Dictionary<string, object>[] Records()
        {
            var t = Table(false);
            if (t == null) return Array.Empty<Dictionary<string, object>>();
            lock (t) return (t["hosts"] as List<Dictionary<string, object>>)?.ToArray() ?? Array.Empty<Dictionary<string, object>>();
        }

        private void Raise() => Volatile.Write(ref _rev[0], _rev[0] + 1);   // inside the lock

        private static T Val<T>(Dictionary<string, object> r, string key, T otherwise = default) =>
            r.TryGetValue(key, out var o) && o is T v ? v : otherwise;

        private static bool Usable(Dictionary<string, object> r)
        {
            var broken = Val<bool[]>(r, "broken");
            var silent = Val<bool[]>(r, "silent");
            return !(broken is { Length: > 0 } && broken[0]) && !(silent != null && silent.Any(x => x));
        }

        // the fixed order of the copies: usable, higher menu version, higher protocol, plugin file name, id
        private static bool Better(Dictionary<string, object> a, Dictionary<string, object> b)
        {
            bool ua = Usable(a), ub = Usable(b);
            if (ua != ub) return ua;
            static Version Ver(Dictionary<string, object> r) => Version.TryParse(Val(r, "version", ""), out var v) ? v : new Version(0, 0);
            int c = Ver(a).CompareTo(Ver(b));
            if (c == 0) c = Val(a, "protocol", 0).CompareTo(Val(b, "protocol", 0));
            if (c != 0) return c > 0;
            c = string.CompareOrdinal(Val(a, "dll", ""), Val(b, "dll", ""));
            if (c == 0) c = string.CompareOrdinal(Val(a, "id", ""), Val(b, "id", ""));
            return c < 0;
        }

        private static Func<string, object, object> CallOf(Dictionary<string, object> r) =>
            Val<WeakReference>(r, "call")?.Target as Func<string, object, object>;

        // what another copy may ask of this one (on the game thread, from its OnUpdate)
        private object Answer(string what, object arg)
        {
            try
            {
                if (what == "stop") { StepDown("another copy of the menu takes over"); return true; }
            }
            catch (Exception e) { EmbeddedMenu.Complain("stop", e); }
            return null;
        }

        // ---------- who leads ----------
        private void Reconsider()
        {
            bool lead;
            Dictionary<string, object> old = null;
            lock (_table)
            {
                // a copy that was unloaded without Detach
                if (_hosts.RemoveAll(r => r.ContainsKey("call") && r["call"] is WeakReference { IsAlive: false }) > 0) Raise();
                _seenRev = _rev[0];
                var best = _record;
                foreach (var r in _hosts) if (!ReferenceEquals(r, best) && Better(r, best)) best = r;
                lead = ReferenceEquals(best, _record);
                _watched = lead ? null : best;
                var active = Val<string>(_table, "active");
                if (lead && active != null && active != _id) old = _hosts.FirstOrDefault(r => Val<string>(r, "id") == active);
            }
            if (!lead)
            {
                if (_leads) StepDown("a copy with a higher place leads now");
                return;
            }
            if (_leads) return;
            // the one before saves and stops first, also when it is not called any more itself
            if (old != null) { try { CallOf(old)?.Invoke("stop", _id); } catch (Exception e) { EmbeddedMenu.Complain("handover", e); } }
            lock (_table) _table["active"] = _id;
            _nextStandalone = 0;
            _leads = true;
        }

        private void StepDown(string why)
        {
            _leads = false;
            var m = _menu;
            _menu = null;
            try { m?.Stop(why); }
            finally
            {
                lock (_table) { if (Val<string>(_table, "active") == _id) _table.Remove("active"); }
            }
        }

        public void Leave()
        {
            _left = true;
            try { StepDown("its mod is unloaded"); }
            finally { lock (_table) { if (_hosts.Remove(_record)) Raise(); } }
        }

        // ---------- the leader's beat, watched by the others ----------
        private volatile Dictionary<string, object> _watched;
        private readonly Dictionary<string, object>[] _seenRecord = new Dictionary<string, object>[2];
        private readonly int[] _calls = new int[2], _still = new int[2];
        private readonly long[] _seenBeat = new long[2];

        private void Watch(int kind)
        {
            if (++_calls[kind] < CheckEvery) return;
            _calls[kind] = 0;
            var w = _watched;
            if (w == null || Val<long[]>(w, "beat") is not { Length: 2 } beat) return;
            long now = Volatile.Read(ref beat[kind]);
            if (!ReferenceEquals(w, _seenRecord[kind]) || now != _seenBeat[kind])
            {
                _seenRecord[kind] = w;
                _seenBeat[kind] = now;
                _still[kind] = 0;
                return;
            }
            if (++_still[kind] < StillChecks) return;
            _still[kind] = 0;
            lock (_table)
            {
                if (Val<bool[]>(w, "silent") is not { Length: 2 } silent || silent[kind]) return;
                silent[kind] = true;
                Raise();
            }
        }

        // called again after another copy had passed this one over
        private void Wake(int kind)
        {
            lock (_table) { _silent[kind] = false; Raise(); }
        }

        // ---------- the calls from the mod ----------
        private int _failures;
        private volatile int _drawFailures;

        public void Update()
        {
            _beat[0]++;
            if (_silent[0]) Wake(0);
            if (Volatile.Read(ref _rev[0]) != _seenRev) Reconsider();
            if (!_leads) { Watch(0); return; }
            if (_broken[0] || _left) return;

            double now = Clock.Elapsed.TotalSeconds;
            if (now >= _nextStandalone)
            {
                _nextStandalone = now + StandaloneEvery;
                bool there = IPlugin.GetInstance("ModMenu") != null;
                if (there != _standalone)
                {
                    _standalone = there;
                    if (there) Log.Warn("[ModMenu] the old separate plugin ModMenu is loaded, so the newer menu built into your mods does not run. " +
                                        "Remove nativePC\\plugins\\CSharp\\ModMenu\\ModMenu.dll, but leave ModMenu.json there: its values are taken over");
                }
            }
            if (_standalone)
            {
                var old = _menu;
                _menu = null;
                old?.Stop("the separate plugin ModMenu is loaded");
                return;
            }
            try
            {
                if (_menu == null)
                {
                    var m = new Menu();
                    m.Start($"in {_dll}", string.Join(", ", Records().Select(r => $"{Val(r, "dll", "?")} {Val(r, "version", "?")}")));
                    _menu = m;
                }
                _menu.Update();
                _failures = 0;
                if (_drawFailures >= MaxFailures) GiveUp();
            }
            catch (Exception e)
            {
                EmbeddedMenu.Complain("update", e);
                if (++_failures >= MaxFailures) GiveUp();
            }
        }

        public void Draw()
        {
            _beat[1]++;
            if (_silent[1]) Wake(1);
            if (!_leads) { Watch(1); return; }
            var m = _menu;
            if (m == null) return;
            if (_drawFailures >= MaxFailures) return;   // Update gives up
            try { m.Draw(); _drawFailures = 0; }
            catch (Exception e)
            {
                EmbeddedMenu.Complain("draw", e);
                _drawFailures++;
            }
        }

        private void GiveUp()
        {
            Log.Warn($"[ModMenu] the menu in {_dll} gave up after {MaxFailures} errors in a row");
            StepDown("too many errors");
            lock (_table) { _broken[0] = true; Raise(); }
        }
    }
}
