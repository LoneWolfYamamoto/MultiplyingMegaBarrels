// Plugin.Clear.cs - Mutually Multiplying Mega Barrels: clearing the own barrels left standing, asked from a menu.
//
// The game removes a gimmick by setting bit 0x800 of its +0x92C; it then releases it within about 40 frames without a blast (the
// mod already sees this for barrels the game removes at their setup). A clear sets the same bit on own barrels that stand: no game
// call, one 4-byte OR per barrel (Interlocked.Or, the other bits kept), only after the checks below.
//
// A menu (the ModMenu mod) sets Config.ClearNow; this step takes it (sets it back to false at once, so the menu box shows unticked
// again) and clears, at most once per ClearMinGapMs. A request made while the mod is not ready is dropped with one line (UpdateCore).
// On the OnUpdate thread outside any hook, area ready, no quest callback waiting, in a quest or the Guiding Lands, and solo by the
// solo check (whatever SoloOnly says; refused when not solo or the check cannot read): the active run ends, every flight stops (no
// more writes), then every tracked own barrel (OwnNo != 0) that is Standing, past its +1 setup and not already marked is checked:
// readable, vtable uGm017, +0xC == 8 (standing), +0x92C readable and writable. If 0x800 is already set it is only marked; otherwise
// the bit is ORed in and read back. A marked barrel is RemovedByGame + ClearedByKey: not watched, not counted as standing, not a
// re-throw, link parent or root, and its release without a blast is no surprise (VolleyReleased). Barrels placed by the hunter,
// other hunters' barrels and maybe-live entries from an earlier epoch are not touched.

using SharpPluginLoader.Core.Memory;

namespace MultiplyingMegaBarrels;

public partial class Plugin
{
    private const double ClearMinGapMs = 1000;
    private const uint ClearBit = 0x800;          // +0x92C bit 11: the game's own "remove this gimmick" mark
    private const int Field92C = 0x92C;
    private const int MaxClearLines = 300;        // CLEAR lines per start (the summary line is always written)
    private long _clearLastTs;
    private int _clearLines;
    private int _clearPresses;

    /// <summary>a clear asked from the menu while the mod is not Ready (UpdateCore, before its early return): dropped with one line.</summary>
    private void DropClearRequest(string why)
    {
        if (_config is null || !_config.ClearNow)
            return;
        _config.ClearNow = false;
        Note("CLEAR", $"CLEAR request from the menu dropped: {why}; nothing written");
    }

    /// <summary>step 12e: the menu's clear request clears the own barrels that stand (Plugin.Clear.cs). Called only on frames with reads.</summary>
    private void StepClearKey(long frame, long now)
    {
        if (!_config.ClearNow)
            return;
        _config.ClearNow = false;   // taken: the menu box shows unticked again
        if (_clearLastTs != 0 && Ms(now - _clearLastTs) < ClearMinGapMs)
        {
            Note("CLEAR", $"CLEAR request from the menu ignored: less than {ClearMinGapMs:0} ms after the last one");
            return;
        }
        _clearLastTs = now;
        var press = ++_clearPresses;
        if (GetCurrentThreadId() != _updateTid || _hookDepth != 0)
        {
            Note("CLEAR", $"CLEAR {press} refused: not on the OnUpdate thread outside a hook");
            return;
        }
        if (!_inQuest)
        {
            Note("CLEAR", $"CLEAR {press} refused: not in a quest or the Guiding Lands");
            return;
        }
        if (_busyReason is not null || !QuestCbQueue.IsEmpty)
        {
            Note("CLEAR", $"CLEAR {press} refused: {(_busyReason is not null ? $"area busy ({_busyReason})" : "a quest callback waits")}");
            return;
        }
        // solo by the solo check, whatever SoloOnly says (in a room the barrels may be shared with the other hunters)
        string? notSolo;
        var readFailure = false;
        if (_solo is null || !_soloOk)
            notSolo = $"solo check not ready ({_soloLoadState})";
        else
            notSolo = _solo.SoloWhy(_mainPlayer, out readFailure);
        if (notSolo is not null)
        {
            Note("CLEAR", $"CLEAR {press} refused: not solo ({notSolo}{(readFailure ? ", read failure" : "")}); nothing written");
            return;
        }
        // a barrel create still on its way to the table (a reused address could be a hunter's new barrel): try again
        if (Volatile.Read(ref _gm017InFlight) != 0 || !CreateQueue.IsEmpty)
        {
            Note("CLEAR", $"CLEAR {press} refused: a barrel create is still in progress; nothing written (press again)");
            return;
        }
        var runText = _chain.RunActive ? $"run {_chain.RunNo} ended" : "no run active";
        if (_chain.RunActive)
            _chain.End("clear from the menu", dropAll: false, frame);
        TakeEnded(frame);
        StopAllFlightsUpright("clear from the menu");   // a verified tumbling barrel stops upright; the rest stop with no write
        StopAllFlights("clear from the menu");
        var vtBarrel = _modBase + (nint)BarrelVtableRva;
        int marked = 0, already = 0, skipped = 0, failed = 0, game = 0, maybeLive = 0, noSetup = 0;
        foreach (var t in _table.ToList())
        {
            if (t.OwnNo == 0)
            {
                if (t.State == TrackState.Standing)
                    game++;
                continue;
            }
            if (t.State == TrackState.MaybeLive)
            {
                maybeLive++;   // its pointer is from an earlier epoch: not written (counted only)
                continue;
            }
            if (t.State != TrackState.Standing || t.RemovedByGame)
                continue;
            if (!t.SetupDone)
            {
                noSetup++;   // made this frame, before its +1 setup: not written (the next press clears it)
                ClearLine($"CLEAR {press} {t.Label} {t.Key} skipped: before its +1 setup");
                continue;
            }
            var a = t.Key.Addr;
            string? skip = null;
            uint st = 0, f92c = 0;
            if (!IsReadable(a, 8) || MemoryUtil.Read<nint>(a) != vtBarrel)
                skip = "not a live barrel any more (StepTracked releases it)";
            else if (!IsReadable(a + FieldSt, 4) || (st = MemoryUtil.Read<uint>(a + FieldSt)) != 8)
                skip = $"st {st}, not 8 (not standing)";
            else if (!IsReadable(a + Field92C, 4))
                skip = "+0x92C not readable";
            else
                f92c = MemoryUtil.Read<uint>(a + Field92C);
            if (skip is not null)
            {
                skipped++;
                ClearLine($"CLEAR {press} {t.Label} {t.Key} skipped: {skip}");
                continue;
            }
            if ((f92c & ClearBit) != 0)
            {
                already++;
                t.RemovedByGame = true;
                t.ClearedByKey = true;
                ClearLine($"CLEAR {press} {t.Label} {t.Key} already marked (92C 0x{f92c:X}); not written");
                continue;
            }
            if (!Write4(a + Field92C, ClearBit, orMask: true, out var old, out var rb, out _, out var why))
            {
                failed++;
                ClearLine($"CLEAR {press} {t.Label} {t.Key} not written: +0x92C not writable ({why})");
                continue;
            }
            if ((rb & ClearBit) == 0)
            {
                failed++;
                ClearLine($"CLEAR {press} {t.Label} {t.Key} written but read back 0x{rb:X} without 0x800 (was 0x{old:X})");
                continue;
            }
            marked++;
            t.RemovedByGame = true;
            t.ClearedByKey = true;
            ClearLine($"CLEAR {press} {t.Label} {t.Key} marked: 92C 0x{old:X} -> 0x{rb:X}");
        }
        Note("CLEAR", $"CLEAR {press} (menu): {runText}, flights stopped; own standing barrels marked {marked}, already marked {already}, " +
                      $"skipped {skipped} (before setup {noSetup}), not written {failed}, maybe-live from an earlier epoch {maybeLive} (not touched); " +
                      $"game barrels standing {game} (not touched); the game releases the marked ones");
    }

    private void ClearLine(string text)
    {
        if (++_clearLines <= MaxClearLines)
            Note("CLEAR", text + (_clearLines == MaxClearLines ? $"; limit of {MaxClearLines} CLEAR barrel lines reached" : ""));
    }
}
