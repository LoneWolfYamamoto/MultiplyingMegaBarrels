// Plugin.Volley.cs - Mutually Multiplying Mega Barrels: the per-frame watch of standing tracked barrels, the read-only look at the
// gimmick manager's net-sync ID table, and the watch's stop conditions.
//
// Nothing in this file calls game code or writes game memory: it only reads (every read checked readable first).
//
// Step 12c (StepWatch, after StepFlights, on frames without an area-busy state or a waiting quest callback, in a quest, while the
//   chain is switched on or a run is active): every Standing tracked barrel (own and game) whose vtable is still uGm017 is read with
//   ReadVals (st, +0x160 pos, +0xBE4, +0xC08, +0x92C, +0xBD4, health). A WATCH line is written when BE4, C08, 92C, BD4, st or
//   readability changed (VolleyRules.WatchLine; per start at most MaxWatchLines). A barrel the game marked for removal at its +1
//   setup (92C bit 0x800, TrackEntry.RemovedByGame) is not watched or counted, and its release without a blast is no surprise.
//   The standing own / game counts give a per-run peak (one WATCH line after the RUN line).
// ID table: at load, FindIdTable locates the gimmick manager global from two call sites by byte pattern (exactly one hit each, both
//   RIP loads give the same global, the calls go to the setup function exe+0x1A90710 and the release function exe+0x1A98960, and
//   each of those contains its own store into [[mgr]+0x868][+0xBE4]); if any check fails, the table is not read. Each watched frame
//   then reads [global] (the manager), [manager+0x868] (the data pointer) and entries [0xD8]..[0xDF] (the two values of each of the 4 hunter slots, 8 bytes each), and
//   classifies each entry: 0, a tracked barrel (own / game, with its state), or something else. An IDTABLE line is written when the
//   classification changes (per start at most MaxIdTableLines).
// Stop conditions (UNEXPECTED, every flight stops, chain off for this start): a Standing own barrel released without a blast
//   (VolleyReleased; the OFF is applied at the next ApplyFlightOff, as for a barrel released while flying); +0x92C bit 0, 1 or 11
//   newly set on a Standing own barrel (compared with its previous watched read); a non-zero ID table entry that is not readable or
//   not a uGm017. After a surprise the watch goes on (reads only) but no second surprise is raised.

using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Memory;

namespace MultiplyingMegaBarrels;

public partial class Plugin
{
    // ---- the ID table patterns (read-only; nothing here is called or hooked) ----
    // exe+0x-13E3129A0 (the barrel's first-update path): mov rcx,[rip+mgr]; mov rdx,rdi; call exe+0x-13E56F8F0 (setup); mov rax,[rdi];
    // lea r8,[rip+..]; mov r9d,[rdi+0x8E4]. One hit at exe+0x1CED718 in this game version.
    private const string IdSetupSitePattern = "48 8B 0D ? ? ? ? 48 8B D7 E8 ? ? ? ? 48 8B 07 4C 8D 05 ? ? ? ? 44 8B 8F E4 08 00 00";
    // exe+0x-13E314F90 (the barrel update): mov rcx,[rip+mgr]; mov rdx,rsi; call exe+0x-13E5676A0 (release); mov rcx,[rsi+0x830]; test rcx,rcx;
    // jz ..; test byte [rcx+0xC],0xE. One hit at exe+0x1CEB26A.
    private const string IdReleaseSitePattern = "48 8B 0D ? ? ? ? 48 8B D6 E8 ? ? ? ? 48 8B 8E 30 08 00 00 48 85 C9 74 ? F6 41 0C 0E";
    private const int IdSiteDisp = 3;
    private const int IdSiteNext = 7;
    private const int IdSiteCall = 10;
    // inside the setup function: cmp dword [rbx+0xC08],0; jz ..; movsxd rcx,dword [rbx+0xBE4]; mov rax,[rdi+0x868]; mov [rax+rcx*8],rbx
    private const string IdSetupStorePattern = "83 BB 08 0C 00 00 00 74 ? 48 63 8B E4 0B 00 00 48 8B 87 68 08 00 00 48 89 1C C8";
    // inside the release function: the same, storing 0 (mov qword [rax+rcx*8],0), with no owner check
    private const string IdReleaseStorePattern = "83 BB 08 0C 00 00 00 74 ? 48 63 8B E4 0B 00 00 48 8B 87 68 08 00 00 48 C7 04 C8 00 00 00 00";
    private const int IdStoreMaxFromStart = 0x1000;     // each store lies within this many bytes after its function's start
    private const long IdMgrGlobalRva = 0x500DFC0;       // expected (checked; the scan fails if it differs)
    private const long IdSetupFnRva = 0x1A90710;         // expected, logged
    private const long IdReleaseFnRva = 0x1A98960;       // expected, logged
    private const int IdTableField = 0x868;              // manager + 0x868: the data pointer of the ID table (8-byte entries)
    private static readonly int[] IdWatched = { 0xD8, 0xD9, 0xDA, 0xDB, 0xDC, 0xDD, 0xDE, 0xDF };   // the 4 hunter slots, 2 each

    private static nint _idMgrGlobal;                    // 0 = the table is not read
    private string? _idPrevText;
    private int _idPrevRun = -1;
    private readonly LineCap _idCap = new(VolleyRules.MaxIdTableLines);
    private readonly LineCap _watchCap = new(VolleyRules.MaxWatchLines);
    private readonly LineCap _summaryCap = new(VolleyRules.MaxSummaryLines);   // peak and watch-ended lines
    private bool _watchSurprised;                         // one watch surprise per start (then reads only)
    private int _watchPeakRun;
    private int _watchPeakOwn;
    private int _watchPeakGame;
    private int _watchPeakTotal;
    private long _watchPeakFrame;

    /// <summary>
    /// locate the gimmick manager global for the read-only ID table look. Null = found and verified; else why not (the caller
    /// logs "ID table not read (no pattern)" and the plugin goes on without it).
    /// </summary>
    private static string? FindIdTable()
    {
        var setupHits = PatternScanner.Scan(IdSetupSitePattern) ?? new List<nint>();
        var releaseHits = PatternScanner.Scan(IdReleaseSitePattern) ?? new List<nint>();
        if (setupHits.Count != 1 || !_text.Contains(setupHits[0]) || !IsReadable(setupHits[0], IdSiteCall + 5))
            return $"setup call site pattern: {setupHits.Count} hits";
        if (releaseHits.Count != 1 || !_text.Contains(releaseHits[0]) || !IsReadable(releaseHits[0], IdSiteCall + 5))
            return $"release call site pattern: {releaseHits.Count} hits";
        var sh = setupHits[0];
        var rh = releaseHits[0];
        var g1 = sh + IdSiteNext + MemoryUtil.Read<int>(sh + IdSiteDisp);
        var g2 = rh + IdSiteNext + MemoryUtil.Read<int>(rh + IdSiteDisp);
        var setupFn = CallTarget(sh + IdSiteCall);
        var releaseFn = CallTarget(rh + IdSiteCall);
        var setupStore = FindOne(IdSetupStorePattern, out var ssHits);
        var releaseStore = FindOne(IdReleaseStorePattern, out var rsHits);
        Note("CHECK", $"CHECK id-table: setup site +0x{(long)(sh - _modBase):X} -> global {CodeText(g1)}, call {CodeText(setupFn)} (expected +0x{IdSetupFnRva:X}); " +
                      $"release site +0x{(long)(rh - _modBase):X} -> global {CodeText(g2)}, call {CodeText(releaseFn)} (expected +0x{IdReleaseFnRva:X}); " +
                      $"expected global +0x{IdMgrGlobalRva:X}; table store {ssHits} hit(s) at {CodeText(setupStore)}, zero store {rsHits} hit(s) at {CodeText(releaseStore)}");
        if (g1 != g2)
            return "the two call sites load different globals";
        if (!InModule(g1) || (long)(g1 - _modBase) != IdMgrGlobalRva)
            return $"the global {CodeText(g1)} is not the expected +0x{IdMgrGlobalRva:X}";
        if (setupFn == 0 || releaseFn == 0 || setupFn == releaseFn || !_text.Contains(setupFn) || !_text.Contains(releaseFn))
            return "the call targets are not two code addresses";
        if (setupStore == 0 || !(setupStore > setupFn && setupStore < setupFn + IdStoreMaxFromStart))
            return "the table store (+0x868, +0xBE4) is not inside the setup function";
        if (releaseStore == 0 || !(releaseStore > releaseFn && releaseStore < releaseFn + IdStoreMaxFromStart))
            return "the zero store (+0x868, +0xBE4) is not inside the release function";
        _idMgrGlobal = g1;
        return null;
    }

    /// <summary>The entry text of one ID table slot (no surprise here); problem = a non-zero entry that is not readable or not a uGm017.</summary>
    private string IdEntryText(nint entry, nint vtBarrel, out string? problem)
    {
        var readable = entry != 0 && ((long)entry & 7) == 0 && IsReadable(entry, 8);
        var vt = readable ? MemoryUtil.Read<nint>(entry) : 0;
        problem = VolleyRules.IdEntryProblem(entry, readable, vt == vtBarrel, readable ? CodeText(vt) : "");
        if (entry == 0)
            return "0";
        if (_byAddr.TryGetValue(entry, out var t))
            return $"{t.Label}{(t.State == TrackState.Standing ? "" : $" ({t.State.ToString().ToLowerInvariant()})")}";
        return $"other 0x{entry:X} ({(!readable ? "not readable" : vt == vtBarrel ? "uGm017, not tracked" : $"vtable {CodeText(vt)}")})";
    }

    /// <summary>One read of the ID table slots [0xD8]..[0xDF] into entries (false with why = the table is not available now).</summary>
    private bool ReadIdSlots(nint[] entries, out string why)
    {
        why = "";
        var g = _idMgrGlobal;
        if (g == 0 || !IsReadable(g, 8))
        {
            why = "the manager global is not readable";
            return false;
        }
        var mgr = MemoryUtil.Read<nint>(g);
        if (mgr == 0 || ((long)mgr & 7) != 0 || !IsReadable(mgr + IdTableField, 8))
        {
            why = $"no manager (0x{mgr:X})";
            return false;
        }
        var data = MemoryUtil.Read<nint>(mgr + IdTableField);
        var last = IdWatched[^1];
        if (data == 0 || ((long)data & 7) != 0 || !IsReadable(data + IdWatched[0] * 8, (last - IdWatched[0] + 1) * 8))
        {
            why = $"table data 0x{data:X} not readable";
            return false;
        }
        for (var j = 0; j < IdWatched.Length; j++)
            entries[j] = MemoryUtil.Read<nint>(data + IdWatched[j] * 8);
        return true;
    }

    // ---- pre-deploy the ID table baseline per quest / epoch ----
    private readonly nint[] _idEntries = new nint[IdWatched.Length];
    private readonly bool[] _idGoodSeen = new bool[IdWatched.Length];      // the slot held 0 or a tracked barrel since the baseline
    private readonly bool[] _idObserveNoted = new bool[IdWatched.Length];  // the "observation only" line was written since the baseline
    private bool _idBaseNeeded = true;
    private string _idBaseReason = "start";

    /// <summary>every epoch (quest enter / leave, area busy, ...) asks for a new baseline at the next ID table read.</summary>
    private void IdTableRebase(string reason)
    {
        _idBaseNeeded = true;
        _idBaseReason = reason;
        _idPrevText = null;
    }

    /// <summary>
    /// Release of any entry (called from Release after FlightReleased). A Standing own barrel released without a blast that was
    /// not flying (FlightReleased handled that one) is a surprise: every flight stops now, the OFF follows at the next ApplyFlightOff
    /// (Release must not turn the chain off itself). ChainLoop is told in every case (a volley barrel no longer stands).
    /// </summary>
    private void VolleyReleased(TrackEntry e, string why, long frame, bool wasFlying)
    {
        if (e.RemovedByGame)
        {
            // the game marked it for removal at its +1 setup (92C bit 0x800); its release without a blast is
            // what that mark announced, so no surprise and no OFF
            Note("STREAM", e.ClearedByKey
                ? $"STREAM {e.Label} {e.Key} released by the game without a blast ({why}) after a clear from the menu marked it (92C bit 0x800); no surprise"
                : $"STREAM {e.Label} {e.Key} released by the game without a blast ({why}), as announced at its +1 setup (92C bit 0x800); no surprise");
        }
        else if (VolleyRules.GoneProblem(e.OwnNo != 0, e.State == TrackState.Standing, wasFlying) && !_watchSurprised && !_flightsOff)
        {
            _watchSurprised = true;
            Note("UNEXPECTED", $"UNEXPECTED watch: standing {e.Label} {e.Key} released without a blast ({why}); every flight stops (no more writes), chain off for this start");
            _flightsOff = true;
            _flightOffPending ??= $"standing {e.Label} released without a blast ({why})";
            StopAllFlights($"surprise: standing {e.Label} released without a blast");
        }
        _chain.OnMemberGone(e.Key, why, frame);
        // the barrel's watch ends; its change counts per field (own small cap, not the WATCH cap)
        if (e.WatchFrames > 0)
            NoteSummary($"WATCH {e.Label} {e.Key} watch ended ({why}): {e.WatchFrames} watched frames, {e.WatchLines} WATCH lines, changes " +
                        string.Join(", ", VolleyRules.ChangeFields.Select((n, i) => $"{n} {e.WChanges[i]}")));
    }

    private void NoteSummary(string text)
    {
        switch (_summaryCap.Take())
        {
            case LineCap.Answer.Write:
                Note("WATCH", text);
                break;
            case LineCap.Answer.Limit:
                Note("WATCH", $"WATCH limit of {VolleyRules.MaxSummaryLines} peak / watch-ended lines for this start reached (later ones are not written)");
                break;
        }
    }

    /// <summary>A watch surprise: UNEXPECTED, every flight stops, chain off for this start (as FlightSurprise). Once per start.</summary>
    private void WatchSurprise(string why, long frame)
    {
        if (_watchSurprised || _flightsOff)
            return;   // the chain is already off for this start after an earlier surprise; the WATCH / IDTABLE lines still show it
        _watchSurprised = true;
        Note("UNEXPECTED", $"UNEXPECTED watch: {why}; every flight stops (no more writes), chain off for this start");
        _flightsOff = true;
        StopAllFlights($"surprise: {why}");
        OffStart($"watch surprise: {why}", frame);
    }

    private void NoteWatch(string text)
    {
        switch (_watchCap.Take())
        {
            case LineCap.Answer.Write:
                Note("WATCH", text);
                break;
            case LineCap.Answer.Limit:
                Note("WATCH", $"WATCH limit of {VolleyRules.MaxWatchLines} WATCH lines for this start reached (the watch and its checks go on; later WATCH lines are not written)");
                break;
        }
    }

    private void NoteIdTable(string text)
    {
        switch (_idCap.Take())
        {
            case LineCap.Answer.Write:
                Note("IDTABLE", text);
                break;
            case LineCap.Answer.Limit:
                Note("IDTABLE", $"IDTABLE limit of {VolleyRules.MaxIdTableLines} IDTABLE lines for this start reached (the reads and their checks go on; later IDTABLE lines are not written)");
                break;
        }
    }

    /// <summary>Step 12c (see the file header). Reads only.</summary>
    private void StepWatch(long frame, long now)
    {
        if (!_inQuest || !(_chain.ToggleOn || _chain.RunActive) || ModNotReady() is not null)
            return;
        var tid = GetCurrentThreadId();
        if (tid != _updateTid || _hookDepth != 0)
            return;   // never expected (StepFrame runs on the OnUpdate thread); the watch simply does not read then
        var vtBarrel = _modBase + (nint)BarrelVtableRva;
        int own = 0, game = 0;
        var ownBe4 = new HashSet<uint>();   // the BE4 values of own standing barrels this frame
        foreach (var t in _table.ToList())
        {
            if (t.State != TrackState.Standing || t.RemovedByGame)
                continue;   // a barrel the game is removing (92C bit 0x800 at its +1 setup) is not watched and not counted
            var a = t.Key.Addr;
            if (!IsReadable(a, 8) || MemoryUtil.Read<nint>(a) != vtBarrel)
                continue;   // StepTracked releases it later in this frame
            if (t.OwnNo != 0)
                own++;
            else
                game++;
            var v = ReadVals(a);
            t.WatchFrames++;
            var first = !t.WatchHave;
            if (t.OwnNo != 0 && v.Ok)
                ownBe4.Add(v.BE4);
            // the changes since the previous watched read, by field (VolleyRules.ChangeFields: readable, BE4, C08, 92C, BD4, st)
            var changes = new List<(int Field, string Text)>();
            if (!first)
            {
                if (v.Ok != t.WOk)
                    changes.Add((0, v.Ok ? "readable again" : "not readable"));
                if (v.Ok && t.WOk)
                {
                    if (v.BE4 != t.WBe4)
                        changes.Add((1, $"BE4 0x{t.WBe4:X}->0x{v.BE4:X}"));
                    if (v.C08 != t.WC08)
                        changes.Add((2, $"C08 {t.WC08}->{v.C08}"));
                    if (v.F92C != t.W92C)
                        changes.Add((3, $"92C 0x{t.W92C:X}->0x{v.F92C:X}"));
                    if (v.FBD4 != t.WBD4)
                        changes.Add((4, $"BD4 0x{t.WBD4:X}->0x{v.FBD4:X}"));
                    if (v.St != t.WSt)
                        changes.Add((5, $"st {t.WSt}->{v.St}"));
                }
            }
            // a 92C stop bit counts only when it is still set at the next watched frame while the barrel is still Standing
            // with health > 0 (VolleyRules.Confirm92C); the first sighting is only a WATCH change line. New bits are compared with the
            // previous watched read (at the first one: with "none set").
            uint confirmed = 0, fresh = 0;
            if (t.OwnNo != 0 && v.Ok)
            {
                confirmed = VolleyRules.Confirm92C(t.Pending92C, v.F92C, t.State == TrackState.Standing, v.Health);
                fresh = VolleyRules.NewBad92C(first || !t.WOk ? 0u : t.W92C, v.F92C);
            }
            var pendingWas = t.Pending92C;
            var pendingFrame = t.Pending92CFrame;
            t.Pending92C = confirmed != 0 ? 0 : fresh;   // a sighting waits one watched frame only
            t.Pending92CFrame = fresh != 0 ? frame : 0;
            // change lines are capped per barrel and field (then the changes of that field are only counted)
            var notes = new List<string>();
            var loggable = false;
            foreach (var (field, _) in changes)
            {
                var n = ++t.WChanges[field];
                if (n <= VolleyRules.MaxChangeLinesPerField)
                    loggable = true;
                else if (n == VolleyRules.MaxChangeLinesPerField + 1)
                {
                    loggable = true;
                    notes.Add($"{VolleyRules.ChangeFields[field]} changed more than {VolleyRules.MaxChangeLinesPerField} times: from now on only counted");
                }
            }
            if (fresh != 0)
                notes.Add($"92C bit(s) 0x{fresh:X} newly set: a stop only if still set at the next watched frame while standing with health > 0");
            // change-only (no periodic lines): a line only for a change (within its per-field cap) or a fresh 92C bit
            if (fresh != 0 || loggable)
            {
                t.WatchLines++;
                NoteWatch($"WATCH {t.Label} 0x{a:X} f={frame} #{t.WatchFrames} " +
                          (v.Ok ? $"BE4 0x{v.BE4:X} C08 {v.C08} 92C 0x{v.F92C:X} BD4 0x{v.FBD4:X} st {v.St} hp {v.Health:0.0} pos {V3(v.Pos)}" : "values not readable") +
                          $"{(changes.Count > 0 ? $" [changed: {string.Join(", ", changes.Select(c => c.Text))}]" : "")}" +
                          $"{(t.OwnNo != 0 && t.Flight is { } fl ? $" ({fl.Leg.Name} {(fl.Flying && !fl.Stopped ? "flying" : fl.StopWhy ?? "not started")})" : "")}" +
                          $"{(notes.Count > 0 ? $"; {string.Join("; ", notes)}" : "")}");
            }
            t.WatchHave = true;
            t.WOk = v.Ok;
            if (v.Ok)
            {
                t.WBe4 = v.BE4;
                t.WC08 = v.C08;
                t.W92C = v.F92C;
                t.WBD4 = v.FBD4;
                t.WSt = v.St;
            }
            if (confirmed != 0)
            {
                WatchSurprise($"+0x92C of standing {t.Label} 0x{a:X} newly has bit(s) 0x{confirmed:X}: first seen f={pendingFrame} (pending 0x{pendingWas:X}), " +
                              $"still set at f={frame} (now 0x{v.F92C:X}, hp {v.Health:0.0})", frame);
                // the watch goes on (reads only); the run has ended with the OFF
            }
        }
        // the per-run peak of standing barrels (own + game)
        if (_chain.RunActive)
        {
            if (_watchPeakRun != _chain.RunNo)
            {
                _watchPeakRun = _chain.RunNo;
                _watchPeakOwn = _watchPeakGame = _watchPeakTotal = 0;
                _watchPeakFrame = 0;
            }
            _watchPeakOwn = Math.Max(_watchPeakOwn, own);
            _watchPeakGame = Math.Max(_watchPeakGame, game);
            if (own + game > _watchPeakTotal)
            {
                _watchPeakTotal = own + game;
                _watchPeakFrame = frame;
            }
        }
        // the ID table (read only); a baseline is taken at the first read after each epoch even with nothing standing
        if (_idMgrGlobal == 0 || (own + game == 0 && !_chain.RunActive && !_idBaseNeeded))
            return;
        var runNo = _chain.RunActive ? _chain.RunNo : 0;
        if (!ReadIdSlots(_idEntries, out var idWhy))
        {
            var na = $"not available ({idWhy})";
            if (na != _idPrevText || runNo != _idPrevRun)
            {
                NoteIdTable($"IDTABLE f={frame}{(runNo != 0 ? $" run {runNo}" : "")} standing own {own} game {game}: {na}");
                _idPrevText = na;
                _idPrevRun = runNo;
            }
            return;   // the baseline (if needed) waits for a readable table
        }
        var parts = new string[IdWatched.Length];
        var problems = new string?[IdWatched.Length];
        for (var j = 0; j < IdWatched.Length; j++)
            parts[j] = $"[0x{IdWatched[j]:X}] {IdEntryText(_idEntries[j], vtBarrel, out problems[j])}";
        var text = string.Join(", ", parts);
        if (_idBaseNeeded)
        {
            _idBaseNeeded = false;
            Array.Clear(_idGoodSeen);
            Array.Clear(_idObserveNoted);
            NoteIdTable($"IDTABLE baseline f={frame} (after: {_idBaseReason}) standing own {own} game {game}: {text}");
        }
        if (text != _idPrevText || runNo != _idPrevRun)
        {
            NoteIdTable($"IDTABLE f={frame}{(runNo != 0 ? $" run {runNo}" : "")} standing own {own} game {game}: {text}");
            _idPrevText = text;
            _idPrevRun = runNo;
        }
        // a bad entry stops only when its slot held 0 or a tracked barrel since the baseline (it changed in this quest)
        // AND an own standing barrel holds that BE4; any other bad entry is stale or foreign: one observation line, no OFF
        for (var j = 0; j < IdWatched.Length; j++)
        {
            var slot = (uint)IdWatched[j];
            var holds = ownBe4.Contains(slot);
            switch (VolleyRules.IdEntryVerdict(problems[j], _idGoodSeen[j], holds))
            {
                case IdVerdict.Ok:
                    if (VolleyRules.IdGood(_idEntries[j], _byAddr.ContainsKey(_idEntries[j]), problems[j]))
                        _idGoodSeen[j] = true;
                    break;
                case IdVerdict.Surprise:
                    WatchSurprise($"ID table entry [0x{slot:X}] changed in this quest to a bad value ({problems[j]}) while an own standing barrel holds BE4 0x{slot:X}", frame);
                    break;
                default:
                    if (!_idObserveNoted[j])
                    {
                        _idObserveNoted[j] = true;
                        NoteIdTable($"IDTABLE [0x{slot:X}] stale/foreign entry, observation only (no OFF) f={frame}: {problems[j]}; " +
                                    $"{(_idGoodSeen[j] ? "it held 0 or a tracked barrel since the baseline" : "not 0 or a tracked barrel since the baseline")}, " +
                                    $"{(holds ? "an own standing barrel holds this BE4" : "no own standing barrel holds this BE4")}");
                    }
                    break;
            }
        }
    }

    /// <summary>The WATCH peak line of a run that ended.</summary>
    private void NoteWatchPeak(int runNo)
    {
        if (_watchPeakRun != runNo)
            return;
        NoteSummary($"WATCH run {runNo} peak standing: own {_watchPeakOwn}, game {_watchPeakGame}, most at once {_watchPeakTotal}" +
                    $"{(_watchPeakFrame > 0 ? $" (first at f={_watchPeakFrame})" : "")}");
        _watchPeakRun = 0;
    }
}
