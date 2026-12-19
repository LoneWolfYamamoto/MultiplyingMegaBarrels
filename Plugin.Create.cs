// Plugin.Create.cs - Mutually Multiplying Mega Barrels: the create path and the per-frame steps of the plugin's own barrels.
//
//   DoCreate is the only game call of the plugin. Before the call: its own hard caps (one create per frame, a floor between
//   creates), the AddUnit lock read before and after the log flush, CallTimeProblem right before the call (MOD ready, quest / area
//   state, the parent re-check, the solo rule when SoloOnly is on, the timing), the own-call marker. After it: the vtable check of
//   the return, the known-live check, then the 12 four-byte writes of the game's own placer (each checked writable first, each read
//   back). After a good vtable the 12 fields are always written before any stop. Every refusal or surprise is either "CREATE NOT
//   made" (the run ends) or OFF forStart. The create's a2 is the parent's +0xBF0 value captured at its blast read; the parent object
//   is never passed to the game.
//   StepOwnBarrels: the +1 setup check of each own barrel; its flight starts only when that check passes.
//   StepFlights / FlightStep: each OnUpdate, for own, tracked, verified barrels only: check the barrel (same address, vtable, state,
//   not blown), read +0x160 and the matrices, then write the next point to +0x160..+0x168 and the rotation to +0x170..+0x17C (each
//   checked writable first and read back). A surprise stops every flight, writes UNEXPECTED and turns the chain off for this start.
//   StepRethrows: at most one re-throw per frame of a standing own barrel, as a new flight from where it stands (its writes are
//   FlightStep's, from the next frame, with all its checks).
//   StepTracked: vtable-only release reads of tracked barrels.

using System.Diagnostics;
using System.Numerics;
using SharpPluginLoader.Core.Memory;

namespace MultiplyingMegaBarrels;

public partial class Plugin
{
    private const int FieldC20 = 0xC20;
    private const int FieldC08 = 0xC08;
    private const int FieldBE4 = 0xBE4;
    private const int Field928 = 0x928;
    private const int Field5D8 = 0x5D8;

    // DoCreate's own counters, independent of ChainLoop
    private int _ownNo;
    private int _dsOwnCreates;
    private long _dsLastFrame = long.MinValue;
    private long _dsLastTs = long.MinValue;   // DoCreate's own floor (ChainLoop.FloorMs between own creates)
    private int _dsRunNo;
    private int _dsLinksRun;

    /// <summary>The game's create (exe+0x16EB8D0) through its hook: ECX = 0x41, EDX = the parent's +0xBF0, R8 = the main player, R9 = 0.</summary>
    private static unsafe nint CallCreate(nint fn, int a1, uint a2, nint a3)
    {
        var f = (delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint, nint, nint>)fn;
        return f(a1, (nint)a2, a3, 0, 0, 0, 0, 0);
    }

    private void OffStart(string why, long frame)
    {
        _chain.ChainOff(OffClass.ForStart, why, frame);
        TakeEnded(frame);
    }

    private void NotMade(int k, string tag, string why, long frame)
    {
        Note("CREATE", $"CREATE own#{k} {tag} NOT made: {why}");
        _chain.OnCreateResult(false, k, default, frame, 0, 0, why, null);
        TakeEnded(frame);
    }

    /// <summary>null when the MOD is ready (state Ready, not broken, hooks live); used by R1/L1, CallTimeProblem and DoCreate.</summary>
    private string? ModNotReady() => PluginRules.ModNotReadyProblem(_state == ModState.Ready, _broken, _modReady);

    private void DoCreate(ChainPlan plan, int live, long frame, long seqAtGate)
    {
        var k = _ownNo + 1;
        var tag = plan.Tag;
        var tid = GetCurrentThreadId();
        // the thread and hook-depth guard
        if (tid != _updateTid || _hookDepth != 0)
        {
            OffStart($"DoCreate reached off the OnUpdate thread or inside a hook (tid {tid}, OnUpdate tid {_updateTid}, hook depth {_hookDepth})", frame);
            return;
        }
        // never create while the MOD is not ready, broken or its hooks are inert
        if (ModNotReady() is { } notReady)
        {
            NotMade(k, tag, $"{notReady} (no call made)", frame);
            return;
        }
        if (plan.Run != _dsRunNo)
        {
            _dsRunNo = plan.Run;
            _dsLinksRun = 0;
        }
        if (ChainLoop.DoCreateCapProblem(_dsLastFrame, frame, _dsOwnCreates, _dsLinksRun, _chain.CountCaps) is { } cap)   // no count cap with the stream
        {
            OffStart($"DoCreate cap: {cap} (no call made for own#{k})", frame);
            return;
        }
        // DoCreate's own floor, independent of the gates (which wait for it): creates stay at least FloorMs apart
        if (ChainLoop.DoCreateFloorProblem(_dsLastTs, Stopwatch.GetTimestamp(), Stopwatch.Frequency) is { } floor)
        {
            OffStart($"DoCreate floor: {floor} (no call made for own#{k})", frame);
            return;
        }
        if (!plan.IsValid)
        {
            NotMade(k, tag, $"plan {plan.Problem ?? "empty"}", frame);
            return;
        }
        var player = _mainPlayer;
        if (player == 0)
        {
            NotMade(k, tag, "the main player is not known", frame);
            return;
        }
        // the main player is the create's a3. There is no distance stop, so the readability of the player object is checked here.
        // It is not a distance check: the distance is only logged. Checked again in CallTimeProblem, right before the call.
        if (PlayerA3Problem(player) is { } pa3)
        {
            NotMade(k, tag, $"{pa3} (no call made)", frame);
            return;
        }
        var (lb, lf) = ReadAddUnitLock();
        if (lb != 1 || lf != 0)
        {
            OffStart($"ADDUNIT_LOCK before the call was byte={lb} flag={lf}, expected byte=1 flag=0 (a value not seen before; no call made for own#{k})", frame);
            return;
        }
        var fn = _gimmick?.Target ?? 0;
        if (fn == 0 || !IsExecutable(fn) || _gimmickHook is null)
        {
            OffStart("the create address is not executable code or its hook is gone (no call made)", frame);
            return;
        }
        var newMax = live + 1 > _peakLiveStart && live + 1 >= 4;
        var sync = plan.Link <= 3 || !_createdThisQuest || newMax;
        if (live + 1 > _peakLiveStart)
            _peakLiveStart = live + 1;
        Note("CREATE", $"CREATE own#{k} {tag} calling create +0x{(long)(fn - _modBase):X} through its hook: a1=0x{BarrelCreateA1:X} a2=0x{plan.BF0:X} " +
                       $"(parent {plan.ParentLabel} +0xBF0) a3=0x{player:X} (main player) r9=0; plan pos {V3(plan.Pos)} quat yaw-only ({plan.Quat.X:0.000}, " +
                       $"{plan.Quat.Y:0.000}, {plan.Quat.Z:0.000}, {plan.Quat.W:0.000}) BE4 0x{plan.BE4:X} {plan.Be4Note}; lock byte={lb} flag={lf}; " +
                       $"live+1 {live + 1}{(newMax ? " (new maximum)" : "")}; own creates this start {_dsOwnCreates}; " +
                       $"{Ms(Stopwatch.GetTimestamp() - plan.ParentBlastTs):0.0} ms after the parent's blast (wait {plan.WaitMs:0} ms)");
        var tf = Stopwatch.GetTimestamp();
        if (sync)
            Flush();
        var flushMs = Ms(Stopwatch.GetTimestamp() - tf);
        if (CallTimeProblem(plan, frame, seqAtGate, player) is { } late)
        {
            NotMade(k, tag, $"{late} (checked again right before the call)", frame);
            return;
        }
        var (cb, cf) = ReadAddUnitLock();
        if (cb != 1 || cf != 0)
        {
            OffStart($"ADDUNIT_LOCK read again right before the call was byte={cb} flag={cf}, expected byte=1 flag=0 (no call made for own#{k})", frame);
            return;
        }
        // the known-live set right before the call: only the tracked addresses whose vtable still reads uGm017 now.
        // An address the game freed since StepTracked (a Blown entry's memory reused) is not known live; it is released here.
        var vtBarrel = _modBase + (nint)BarrelVtableRva;
        var gone = new List<nint>();
        var knownLive = PluginRules.KnownLive(_table.Select(t => t.Key.Addr), a => IsReadable(a, 8) && MemoryUtil.Read<nint>(a) == vtBarrel, gone);
        var tg = Stopwatch.GetTimestamp();
        foreach (var a in gone)
        {
            if (_byAddr.TryGetValue(a, out var ge))
                Release(ge, "its vtable is gone before our create", frame, tg);
        }
        // a flying barrel released just above (or earlier) is a surprise: no create after it (the OFF follows at
        // the next ApplyFlightOff)
        if (FlightOffProblem() is { } fo)
        {
            NotMade(k, tag, $"{fo} (no call made)", frame);
            return;
        }
        // the known-live set above is built after CallTimeProblem, so the three race checks are read again
        // immediately before the call; any change since CallTimeProblem refuses the create as CallTimeProblem would (no call made).
        // the same last check also refuses when the known-live set found the parent's own address gone (its vtable is no
        // longer uGm017), when a quest callback came, and when the MOD is no longer ready (PluginRules.LastCallProblem, in that order).
        if (PluginRules.LastCallProblem(plan.ParentKey.Addr, gone, CreateRaceNow(seqAtGate), QuestCbQueue.IsEmpty, ModNotReady(), plan.ParentFree) is { } last)
        {
            NotMade(k, tag, $"{last} (checked again after the known-live set, right before the call)", frame);
            return;
        }
        _ownNo = k;
        if (_dsOwnCreates < int.MaxValue)
            _dsOwnCreates++;   // a statistic with no count cap; saturating
        if (_dsLinksRun < int.MaxValue)
            _dsLinksRun++;
        _dsLastFrame = frame;
        // keep this stamp BEFORE t0. ChainLoop.LastCreateTs is t0 (OnCreateResult), the gates wait until
        // FloorMs after t0, and DoCreate runs after the gates in the same frame, so DoCreateFloorProblem (measured from this
        // earlier stamp at a later time) can never fire after a gate GO; it stays a backstop only. Stamping after t0 would turn a
        // normal create into an OFF forStart.
        _dsLastTs = Stopwatch.GetTimestamp();
        _createdThisQuest = true;
        nint ret;
        int seen;
        _ownCallSeenOnThread = 0;
        var t0 = Stopwatch.GetTimestamp();
        _ownCallOnThread = k;
        try
        {
            ret = CallCreate(fn, BarrelCreateA1, plan.BF0, player);
        }
        finally
        {
            _ownCallOnThread = 0;
            seen = _ownCallSeenOnThread;
            _ownCallSeenOnThread = 0;
        }
        var t1 = Stopwatch.GetTimestamp();
        var vt = ret != 0 && IsReadable(ret, 8) ? MemoryUtil.Read<nint>(ret) : 0;
        if (ret == 0 || vt != vtBarrel)
        {
            Note("UNEXPECTED", $"UNEXPECTED create own#{k} returned 0x{ret:X} with vtable {(vt != 0 ? CodeText(vt) : "unreadable")}, not a uGm017 (no writes)");
            OffStart($"create returned 0x{ret:X}, not a uGm017 (no writes)", frame);
            return;
        }
        string? unexpected = seen != k ? "the create hook did not mark the call as own" : null;
        if (knownLive.Contains(ret))
            unexpected ??= $"create returned 0x{ret:X}, the address of a barrel that was live before the call";
        // record before the writes (own dedupe in DrainCreates; reads continue even if the writes stop). Nothing between the vtable
        // check and the 12 writes may stop them: the bookkeeping is in a try, its failure and a full table are only
        // noted here and acted on after the writes.
        var entry = new TrackEntry
        {
            Key = new BarrelKey(ret, frame), OwnNo = k, Label = $"own#{k}", State = TrackState.Standing, CreateTs = t0, Run = plan.Run, Link = plan.Link,
            Watch5D8 = plan.Link <= Max5D8Links, RootQuat = _chain.RootQuat,
            PlanSpot = plan.Pos,   // for the +0 pre-setup rule in StepBlasts (WritesEndTs stays long.MaxValue until the writes end cleanly)
        };
        string? trackFull = null;
        try
        {
            if (_byAddr.TryGetValue(ret, out var old))
                Release(old, "its address was returned by our create", frame, t1);
            if (_table.Count >= TrackCapacity)
                trackFull = $"the track table is full ({TrackCapacity}) at own#{k}";
            AddEntry(entry);
        }
        catch (Exception e)
        {
            unexpected ??= $"exception while recording own#{k} before its writes ({e.GetType().Name})";
        }
        var fields = new (string Name, int Off, uint Value, bool Or, uint? Expect)[]
        {
            ("x", 0x160, plan.PosXBits, false, 0u),
            ("y", 0x164, plan.PosYBits, false, 0u),
            ("z", 0x168, plan.PosZBits, false, 0u),
            ("16C", 0x16C, 0u, false, null),
            ("qx", 0x170, plan.QxBits, false, null),
            ("qy", 0x174, plan.QyBits, false, null),
            ("qz", 0x178, plan.QzBits, false, null),
            ("qw", 0x17C, plan.QwBits, false, null),
            ("928", Field928, ChainRules.Bit928Summon, true, 0x2020u),
            ("C20", FieldC20, plan.C20, false, 0xFFFFFFFFu),
            ("BE4", FieldBE4, plan.BE4, false, 0u),
            ("C08", FieldC08, plan.C08, false, 0u),
        };
        foreach (var f in fields)
        {
            if (!IsWritable(ret + f.Off, 4, out var why))
            {
                OffStart($"own#{k}: {f.Name} at +0x{f.Off:X} is not writable ({why}); nothing was written", frame);
                return;
            }
        }
        var equal = 0;
        foreach (var f in fields)
        {
            if (!Write4(ret + f.Off, f.Value, f.Or, out var oldV, out var rb, out var nv, out var why))
            {
                OffStart($"own#{k}: {f.Name} at +0x{f.Off:X} was not writable right before its write ({why}); the writes stopped there", frame);
                return;
            }
            if (rb == nv)
                equal++;
            else
            {
                Note("READBACK", $"READBACK DIFFERS own#{k} {f.Name} +0x{f.Off:X}: wrote 0x{nv:X}, read back 0x{rb:X}");
                unexpected ??= $"the readback of {f.Name} differed";
            }
            if (f.Expect is { } e && oldV != e)
            {
                Note("UNEXPECTED", $"UNEXPECTED own#{k} {f.Name} +0x{f.Off:X} old value 0x{oldV:X}, expected 0x{e:X}");
                unexpected ??= $"the old value of {f.Name} was 0x{oldV:X}, expected 0x{e:X}";
            }
        }
        var t2 = Stopwatch.GetTimestamp();
        var seqNow = Interlocked.Read(ref _foreignCreateSeq);
        var foreignDuring = seqNow != seqAtGate ? $"seq {seqAtGate}->{seqNow}" : null;
        // the +0 pre-setup rule needs the blast after our writes ended; a create with anything unexpected (it ends in
        // OffStart below) keeps long.MaxValue, so its blast is never that case
        if (unexpected is null)
            entry.WritesEndTs = t2;
        _chain.OnCreateResult(true, k, entry.Key, frame, t0, t2, null, foreignDuring);
        if (_chain.IsMember(entry.Key))
            MemberAddr[ret] = 1;   // only a member of the running run
        Note("CREATE", $"CREATE own#{k} {tag}: lock byte={cb} flag={cf}, call {Us(t1 - t0):0} us, ret 0x{ret:X} vt ok, writes {Us(t2 - t1):0} us, " +
                       $"readbacks {equal}/12 equal, BE4 0x{plan.BE4:X} {plan.Be4Note}, OnUpdate so far {Ms(t2 - _updStart):0.00} ms, " +
                       $"flushed {(sync ? $"sync ({flushMs:0.00} ms)" : "later")}, known live checked {knownLive.Count + gone.Count} (gone {gone.Count})");
        // only a barrel whose 12 writes ended cleanly gets a flight (anything unexpected ends in OffStart below)
        if (plan.Arc is { } leg && unexpected is null)
        {
            entry.Flight = new Flight { Leg = leg, LastWritten = plan.Pos, Run = plan.Run, RootSpot = _chain.Stream ? _chain.Spot : null };   // Run for homing, RootSpot for ARRIVE
            NoteFlight($"FLIGHT {entry.Label} {leg.Name} planned (run {plan.Run} link {plan.Link}, f={frame}): {leg.Text}; created at the start point " +
                       $"{V3(plan.Pos)} (adapted: the planned position, and the spot of the +0 pre-setup rule, is the start point); " +
                       $"the flight starts when its +1 setup check passes");
        }
        if (trackFull is not null)
            TrackIncomplete(trackFull, frame);
        if (foreignDuring is not null)
            Note("CREATE", $"CREATE own#{k}: a game barrel create ran during our call ({foreignDuring}); the run ends");
        if (unexpected is not null)
            OffStart($"own#{k}: {unexpected} (the barrel was placed)", frame);
        TakeEnded(frame);
    }

    private long _updStart;            // Stopwatch time at the start of this OnUpdate (set in StepFrame)

    private static unsafe bool Write4(nint p, uint value, bool orMask, out uint old, out uint rb, out uint nv, out string why)
    {
        old = rb = nv = 0;
        if (!IsWritable(p, 4, out why))
            return false;
        if (orMask)
        {
            old = Interlocked.Or(ref *(uint*)p, value);
            nv = old | value;
        }
        else
        {
            old = Volatile.Read(ref *(uint*)p);
            nv = value;
            Volatile.Write(ref *(uint*)p, nv);
        }
        rb = Volatile.Read(ref *(uint*)p);
        return true;
    }

    /// <summary>The three create-race checks, read now (in flight, foreign-create sequence, create queue and drops). Plugin state only.</summary>
    private static string? CreateRaceNow(long seqAtGate) =>
        PluginRules.CreateRaceProblem(Volatile.Read(ref _gm017InFlight), Interlocked.Read(ref _foreignCreateSeq), seqAtGate, CreateQueue.IsEmpty,
            Volatile.Read(ref _createDropped));

    /// <summary>
    /// the create's a3 (the main player) must still be the main player and its object readable (the pointer, and the
    /// position block the L6 gate used to read). Not a distance check. Reads only the player object.
    /// </summary>
    private string? PlayerA3Problem(nint player)
    {
        if (player == 0 || player != _mainPlayer)
            return $"the main player changed (0x{player:X}, now 0x{_mainPlayer:X})";
        if (!IsReadable(player, 8) || !IsReadable(player + CoordPositionOffset, 12))
            return $"the main player 0x{player:X} (the create's a3) is not readable";
        // a position that is readable but not finite also refuses (the game's create may read a3's position)
        if (!ChainRules.IsFinite(MemoryUtil.Read<Vector3>(player + CoordPositionOffset)))
            return $"the main player 0x{player:X} (the create's a3) has a position that is not finite";
        return null;
    }

    /// <summary>Right before the call, after the Flush. Reads only plugin state, the quest state, the area, the parent's vtable
    /// and whether the main player object, the create's a3, is readable.</summary>
    private string? CallTimeProblem(ChainPlan plan, long frame, long seqAtGate, nint player)
    {
        if (ModNotReady() is { } notReady)
            return notReady;
        if (FlightOffProblem() is { } flightOff)   // never call the game's create after a flight surprise
            return flightOff;
        if (PlayerA3Problem(player) is { } pa3)
            return pa3;
        if (_chain.State != RunState.Creating)
            return $"the run is no longer creating (state {_chain.State})";
        if (_chain.Off != OffClass.None)
            return $"chain is off ({_chain.OffReasonText})";
        if (!QuestCbQueue.IsEmpty)
            return "a quest callback came";
        if (!QuestOk(out var qwhy))
            return $"quest not ok: {qwhy}";
        var q = _questInst;
        if (!_inField && (q == 0 || !IsReadable(q + QuestStateOffset, 4) || MemoryUtil.Read<uint>(q + QuestStateOffset) != QuestStateRunning))
            return "the quest state is no longer 0x2";   // the Guiding Lands has no quest state (QuestOk above covers it)
        string? busy;
        try
        {
            busy = AreaBusy();
        }
        catch (Exception e)
        {
            busy = $"area check failed ({e.GetType().Name})";
        }
        if (busy is not null)
            return $"the area is busy ({busy})";
        // the delayed create. Was: the parent's blast frame + 1 and 0-100 ms. Now: the plan's frame, at least the run's wait W
        // and at most ChainLoop.ParentMaxAgeMs after the parent's blast read, and the floor since the last own create.
        var nowTs = Stopwatch.GetTimestamp();
        var ms = Ms(nowTs - plan.ParentBlastTs);
        var lcf = _chain.LastCreateFrame;
        var lct = _chain.LastCreateTs;
        if (ChainRules.CreateTimingProblem(frame, plan.PlanFrame, plan.ParentBlastFrame, ms, plan.WaitMs,
                lcf == long.MinValue ? -1 : frame - lcf, lct == long.MinValue ? double.NaN : Ms(nowTs - lct), plan.ParentFree) is { } timing)
            return timing;
        // the parent re-checked right before the call (a2 is its +0xBF0 captured at the blast read, so the parent itself is
        // never passed to the game): younger than the bound, still tracked under the same key, its vtable still uGm017.
        // not from S2 on (plan.ParentFree): the game frees the root about 0.53 s after its blast, during the stream
        if (!plan.ParentFree)
        {
            var pa = plan.ParentKey.Addr;
            var pReadable = IsReadable(pa, 8);
            var pSameKey = _byAddr.TryGetValue(pa, out var pEntry) && pEntry.Key == plan.ParentKey;
            if (PluginRules.ParentRecheckProblem(ms, pSameKey, pReadable, pReadable && MemoryUtil.Read<nint>(pa) == _modBase + (nint)BarrelVtableRva) is { } parent)
                return parent;
        }
        if (CreateRaceNow(seqAtGate) is { } race)
            return race;
        if (_trackIncomplete is { } ti)
            return $"tracking incomplete ({ti})";
        CountLive(out var ob, out var os, out var fo, out var mb);
        if (ob + os + fo + mb + 1 > _chain.LiveCap)   // the cap in force (24 with pairs)
            return $"live {ob + os + fo + mb} + 1 > {_chain.LiveCap}";
        if (SoloNow(out _, "call") is { } solo)
            return $"not solo: {solo}";
        return null;
    }

    // ---- step 12: own barrels (+1 setup, 5D8, QUAT for links 1-3) ----
    private void StepOwnBarrels(long frame, long now)
    {
        foreach (var t in _table.ToList())
        {
            if (t.OwnNo == 0)
                continue;
            if (!t.SetupDone && frame >= t.Key.CreateFrame + 1)
            {
                t.SetupDone = true;
                if (t.State == TrackState.MaybeLive)
                {
                    // an epoch came since the create: the address is no longer ours to judge
                    Note("SETUP", $"SETUP {t.Label} +1 not checked: an epoch came (maybe-live since epoch {t.MaybeSinceEpoch})");
                }
                else if (t.State == TrackState.Blown)
                {
                    var r = PluginRules.SetupAtPlusOne(false, true, t.SetupAtBlast, true, false, 0);
                    t.SetupOk = r == SetupOutcome.Ok;
                    if (t.SetupOk)
                        Note("SETUP", $"SETUP {t.Label} +1 ok (it blew before +1; setup seen at its blast read)");
                    else if ((t.PreSetupText ?? _chain.PreSetupBlastText(t.Key)) is { } pre)
                    {
                        // the one recognised case (an own barrel set off at +0, before the game's +1 setup, after our writes,
                        // with no other anomaly) is test data: chain off for this quest only, not for the start. StepBlasts
                        // applies ChainRules.PreSetupText to every tracked own barrel, so this no longer depends on the run being active
                        // when the blast is read (ChainLoop's own record is the fallback)
                        Note("SETUP", $"SETUP {t.Label} +1 not set up: it blew at +0 before setup (test data: {pre}); chain off for this quest only");
                        _chain.ChainOff(OffClass.ForQuest, $"{t.Label} blew at +0 before setup (test data)", frame);
                        TakeEnded(frame);
                    }
                    else
                    {
                        Note("SETUP", $"SETUP {t.Label} +1 FAILED: it blew before +1 and the setup was not seen at its blast read");
                        OffStart($"{t.Label} not set up at +1 (blew before +1 without setup)", frame);
                    }
                }
                else
                {
                    var vtOk = IsReadable(t.Key.Addr, 8) && MemoryUtil.Read<nint>(t.Key.Addr) == _modBase + (nint)BarrelVtableRva;
                    var v = vtOk ? ReadVals(t.Key.Addr) : new BarrelVals();
                    var r = PluginRules.SetupAtPlusOne(false, false, false, vtOk, PluginRules.SetupValuesOk(v.Ok, v.St, v.F878, v.FB98, v.F928, v.F8D8), v.Health);
                    t.SetupOk = r == SetupOutcome.Ok;
                    if (r == SetupOutcome.NotChecked)
                    {
                        // the game freed it before +1 (its vtable is gone): StepTracked releases it; not "not set up"
                        Note("SETUP", $"SETUP {t.Label} +{frame - t.Key.CreateFrame} not checked: its vtable is no longer uGm017 (released)");
                        continue;
                    }
                    Note("SETUP", $"SETUP {t.Label} +{frame - t.Key.CreateFrame} {(t.SetupOk ? "ok" : "FAILED")}: st {v.St} 878 0x{v.F878:X} B98 0x{v.FB98:X} 928 0x{v.F928:X} " +
                                  $"8D8 0x{v.F8D8:X} hp {v.Health:0.0} pos {V3(v.Pos)}{(v.Ok ? "" : " (not readable)")}");
                    if (!t.SetupOk)
                        OffStart($"{t.Label} not set up at +1", frame);
                    else
                    {
                        if (t.Watch5D8)
                        {
                            var rq = t.RootQuat;
                            Note("QUAT", $"QUAT {t.Label} +1 tilt {ChainRules.TiltDeg(v.Quat):0.00} yaw {ChainRules.YawDeg(v.Quat):0.0} " +
                                         $"(root tilt {ChainRules.TiltDeg(rq):0.00} yaw {ChainRules.YawDeg(rq):0.0})");
                        }
                        // +0x92C newly has bit 0x800 at the +1 setup (compared with the watch's +0 read): the game is
                        // removing it (seen in a play test for a start point outside the playable area; released without a blast 42 frames
                        // later). It does not fly, it is no surprise and no OFF, it does not count as standing; the stream goes on
                        if (_chain.Stream && v.Ok && StreamRules.RemovedAtSetup(v.F92C, t.WatchHave && t.WOk ? t.W92C : null))
                        {
                            t.RemovedByGame = true;
                            Note("SETUP", $"SETUP {t.Label} +{frame - t.Key.CreateFrame} removed by the game: 92C 0x{(t.WatchHave && t.WOk ? t.W92C : 0u):X}->0x{v.F92C:X} " +
                                          $"(bit 0x{StreamRules.RemovedBit:X} newly set at its setup) at {V3(v.Pos)}; not flown, not counted as standing, no OFF; " +
                                          $"its release without a blast will be no surprise");
                            if (t.Flight is { } rf)
                                StopFlight(t, rf, "not started: the game is removing it (92C bit 0x800 at its +1 setup)", frame);
                            _chain.OnMemberRemovedByGame(t.Key, $"92C 0x{v.F92C:X} at +1", frame);
                            TakeEnded(frame);
                        }
                        // the setup check passed, so the flight may start (its first write is at the next OnUpdate)
                        else if (t.Flight is not null)
                            StartFlight(t, frame, now, v.Quat);
                    }
                }
            }
            if (t.Watch5D8)
                Step5D8(t, frame);
        }
    }

    private void Step5D8(TrackEntry t, long frame)
    {
        var n = frame - t.Key.CreateFrame;
        var done = t.State != TrackState.Standing || n > Max5D8Frames;
        if (!done && IsReadable(t.Key.Addr + Field5D8, 4))
        {
            var v = MemoryUtil.Read<uint>(t.Key.Addr + Field5D8);
            if (v != 0 && t.On5D8 < 0)
                t.On5D8 = n;
            else if (v == 0 && t.On5D8 >= 0 && t.Off5D8 < 0)
            {
                t.Off5D8 = n;
                done = true;
            }
        }
        if (!done)
            return;
        t.Watch5D8 = false;
        var on = t.On5D8 >= 0 ? $"+{t.On5D8}" : "never";
        var off = t.Off5D8 >= 0 ? $"+{t.Off5D8}" : "not seen";
        Note("5D8", $"5D8 {t.Label} on {on} off {off}{(t.On5D8 >= 0 && t.Off5D8 >= 0 ? $" ({t.Off5D8 - t.On5D8} frames)" : "")}" +
                    $"{(t.State != TrackState.Standing ? $" (watch ended: {t.State})" : "")}");
    }

    // ---- step 13: vtable-only release reads ----
    private void StepTracked(long frame, long now)
    {
        var vtBarrel = _modBase + (nint)BarrelVtableRva;
        foreach (var t in _table.ToList())
        {
            var a = t.Key.Addr;
            var readable = IsReadable(a, 8);
            var vt = readable ? MemoryUtil.Read<nint>(a) : 0;
            if (!readable || vt != vtBarrel)
            {
                Release(t, !readable ? "its address is not readable" : $"its vtable is now {CodeText(vt)}", frame, now);
                continue;
            }
            if (t.State == TrackState.MaybeLive && !t.StillLiveNoted)
            {
                t.StillLiveNoted = true;
                Note("TRACK", $"TRACK maybe-live {t.Label} 0x{a:X} still live (since epoch {t.MaybeSinceEpoch})");
            }
        }
    }

    // =====================================================================
    // flights (step 12b, OnUpdate thread only)
    // =====================================================================

    private const int FieldSt = 0xC;
    // the stream's caps (a stream makes many more flights than the probes)
    private readonly LineCap _flightCap = new(StreamRules.MaxFlightLines);
    private readonly LineCap _frameLineCap = new(StreamRules.MaxFlightFrameLines);
    private readonly LineCap _arriveCap = new(StreamRules.MaxArriveLines);    private string? _flightOffPending;   // a flying barrel was released (Release cannot turn the chain off itself); applied at a safe point
    private bool _flightsOff;            // after a surprise: no flight starts or writes again in this start

    private void NoteFlight(string text)
    {
        switch (_flightCap.Take())
        {
            case LineCap.Answer.Write:
                Note("FLIGHT", text);
                break;
            case LineCap.Answer.Limit:
                Note("FLIGHT", $"FLIGHT limit of {StreamRules.MaxFlightLines} FLIGHT lines for this start reached (flights go on; later FLIGHT lines are not written)");
                break;
        }
    }

    /// <summary>a per-frame FLIGHT line (its own low cap; the FLIGHT start / stop lines keep theirs).</summary>
    private void NoteFlightFrame(string text)
    {
        switch (_frameLineCap.Take())
        {
            case LineCap.Answer.Write:
                Note("FLIGHT", text);
                break;
            case LineCap.Answer.Limit:
                Note("FLIGHT", $"FLIGHT limit of {StreamRules.MaxFlightFrameLines} per-frame FLIGHT lines for this start reached (flights go on; " +
                               $"later per-frame lines are not written, start / stop / ARRIVE lines still are)");
                break;
        }
    }

    private void NoteArrive(string text)
    {
        switch (_arriveCap.Take())
        {
            case LineCap.Answer.Write:
                Note("ARRIVE", text);
                break;
            case LineCap.Answer.Limit:
                Note("ARRIVE", $"ARRIVE limit of {StreamRules.MaxArriveLines} ARRIVE lines for this start reached (later ARRIVE lines are not written)");
                break;
        }
    }

    /// <summary>Why no create may be made after a flight surprise (null = none): CallTimeProblem, DoCreate (after its releases).</summary>
    private string? FlightOffProblem() => PluginRules.FlightOffProblem(_flightOffPending, _flightsOff);

    /// <summary>
    /// Why no flight may write now (null = it may): the MOD not ready, the chain off, or an earlier surprise. Switching the chain
    /// off (Enabled false) is not a reason: flights already out finish to their arrival (no barrel freezes in the
    /// air); ChainLoop ends the run, so no new launch follows. A flight not started yet still starts (its barrel stands at its start).
    /// </summary>
    private string? FlightHoldReason() =>
        StreamRules.FlightHold(_flightsOff, ModNotReady(), _chain.Off != OffClass.None ? _chain.OffReasonText : null, _chain.ToggleOn);

    /// <summary>The +1 setup check of an own barrel with a flight passed in this frame: the flight starts (writes from the next OnUpdate).</summary>
    private void StartFlight(TrackEntry t, long frame, long now, Quaternion setupQuat)
    {
        var f = t.Flight;
        if (f is null || f.StartFrame >= 0 || f.Stopped)
            return;
        if (FlightHoldReason() is { } hold)
        {
            StopFlight(t, f, $"not started: {hold}", frame);
            return;
        }
        f.StartFrame = frame;
        f.StartTs = now;
        f.LastStepFrame = frame;
        f.LastStepTs = now;
        f.Flying = true;
        _chain.OnMemberFlight(t.Key, MemberPhase.Flying, now);   // for the per-member log (pure bookkeeping)
        // the tumble starts from the barrel's own yaw at its +1 setup read (the game's setup may have set its own quat)
        f.LastQuat = setupQuat;
        f.Yaw0Deg = ChainRules.YawDeg(setupQuat);
        f.Spin = f.Leg.Tumble && StreamRules.QuatOk(setupQuat) && double.IsFinite(f.Yaw0Deg);
        NoteFlight($"FLIGHT {t.Label} {f.Leg.Name} starts f={frame} (+{frame - t.Key.CreateFrame} after its create, +1 setup ok): from {V3(f.Leg.Start)} " +
                   $"to {V3(f.Leg.Spot)} in {f.Leg.FlightS:0.000} s, peak {f.Leg.PeakH:0} u" +
                   (f.Leg.SweepDeg != 0 ? $", spiral sweep {f.Leg.SweepDeg:+0;-0} deg" : "") +
                   (f.Leg.Tumble ? (f.Spin ? $", tumbling from yaw {f.Yaw0Deg:0.0} deg and spinning {StreamRules.SpinTurnsPerS:0.0} turns/s about its long axis (setup quat {QuatText(setupQuat)})"
                                           : $", no tumble (the setup quat {QuatText(setupQuat)} is not a unit quat)") : "") +
                   $"; writes from the next OnUpdate; planned arrival {f.Leg.FlightS * 1000:0} ms after this frame started");
    }

    private static string QuatText(Quaternion q) => $"({q.X:0.000},{q.Y:0.000},{q.Z:0.000},{q.W:0.000})";

    private static bool SameBits(Quaternion a, Quaternion b) =>
        BitConverter.SingleToUInt32Bits(a.X) == BitConverter.SingleToUInt32Bits(b.X) &&
        BitConverter.SingleToUInt32Bits(a.Y) == BitConverter.SingleToUInt32Bits(b.Y) &&
        BitConverter.SingleToUInt32Bits(a.Z) == BitConverter.SingleToUInt32Bits(b.Z) &&
        BitConverter.SingleToUInt32Bits(a.W) == BitConverter.SingleToUInt32Bits(b.W);

    /// <summary>
    /// writes q to +0x170..+0x17C (the 16 bytes the create already writes). Pre-deploy all 4 components
    /// are written first, then the 16 bytes are read back once (a per-component readback could see a half-written quat). The same
    /// bits: ok. Different bits that form a unit quat: the game drives the quat (driven = true; f.QuatDriven is set, one FLIGHT line, no
    /// more quat writes for this barrel, no OFF). Different bits that are not a unit quat, an unreadable readback, or a field that
    /// stopped being writable: a surprise (returned). The caller updates LastQuat / QuatWrites only when it returns null and not driven.
    /// </summary>
    private string? WriteQuat(TrackEntry t, Flight f, Quaternion q, long frame, out bool driven)
    {
        driven = false;
        var a = t.Key.Addr;
        if (!IsWritable(a + FieldQuat, 16, out var why))
            return $"{t.Label}: +0x{FieldQuat:X}..+0x{FieldQuat + 15:X} is not writable ({why})";
        var bits = new[] { BitConverter.SingleToUInt32Bits(q.X), BitConverter.SingleToUInt32Bits(q.Y), BitConverter.SingleToUInt32Bits(q.Z), BitConverter.SingleToUInt32Bits(q.W) };
        for (var i = 0; i < 4; i++)
        {
            var off = FieldQuat + 4 * i;
            if (!Write4(a + off, bits[i], false, out _, out _, out _, out var w2))
                return $"{t.Label}: +0x{off:X} was not writable right before its quat write ({w2}); the flight writes stopped there";
        }
        if (!IsReadable(a + FieldQuat, 16))
        {
            Note("READBACK", $"READBACK DIFFERS {t.Label} quat +0x{FieldQuat:X}: wrote {QuatText(q)}, the 16 bytes are not readable");
            return $"{t.Label}: the quat readback at +0x{FieldQuat:X} is not readable";
        }
        var rq = MemoryUtil.Read<Quaternion>(a + FieldQuat);
        if (SameBits(rq, q))
            return null;
        if (StreamRules.QuatOk(rq))
        {
            driven = true;
            f.QuatDriven = true;
            NoteFlight($"FLIGHT {t.Label} {f.Leg.Name} f={frame}: game drives the quat (read back {QuatText(rq)} right after our write {QuatText(q)}, " +
                       $"after {f.QuatWrites} quat writes); no more quat writes for this barrel, the flight goes on (no OFF)");
            return null;
        }
        Note("READBACK", $"READBACK DIFFERS {t.Label} quat +0x{FieldQuat:X}: wrote {QuatText(q)}, read back {QuatText(rq)} (not a unit quat)");
        return $"{t.Label}: the readback of the quat write at +0x{FieldQuat:X} differed and is not a unit quat";
    }

    /// <summary>
    /// Pre-deploy a flight that stops inside FlightStep for a gap is set upright once (FinalQuat of its own yaw) before
    /// StopFlight, but only when the barrel is fully verified right now, with reads only first: same _byAddr entry, Standing, vtable
    /// uGm017, st 8, health > 0, it tumbled (quat writes, not game-driven) and +0x170 holds our last quat bit for bit. Anything not
    /// verified: no write (the old stop). Returns a surprise only from the write itself (WriteQuat), else null; the flight is stopped.
    /// </summary>
    private string? StopUpright(TrackEntry t, Flight f, string why, long frame, nint vtBarrel, string tag)
    {
        var a = t.Key.Addr;
        string? not = null;
        if (!f.Spin || f.QuatDriven || f.QuatWrites == 0)
            not = f.QuatDriven ? "the game drives its quat" : "it did not tumble yet";
        else if (!_byAddr.TryGetValue(a, out var cur) || !ReferenceEquals(cur, t) || !_table.Contains(t) || t.State != TrackState.Standing)
            not = "not verified (tracking or state)";
        else if (!IsReadable(a, 8) || MemoryUtil.Read<nint>(a) != vtBarrel)
            not = "not verified (vtable)";
        else if (!IsReadable(a + FieldSt, 4) || MemoryUtil.Read<uint>(a + FieldSt) != 8)
            not = "not verified (st)";
        else
        {
            var f888 = IsReadable(a + 0x888, 8) ? MemoryUtil.Read<nint>(a + 0x888) : 0;
            var hpOk = f888 != 0 && ((long)f888 & 7) == 0 && IsReadable(f888 + 0x60, 8) && MemoryUtil.Read<float>(f888 + 0x64) > 0;
            if (!hpOk)
                not = "not verified (health)";
            else if (!IsReadable(a + FieldQuat, 16) || !SameBits(MemoryUtil.Read<Quaternion>(a + FieldQuat), f.LastQuat))
                not = "not verified (+0x170 does not hold our last quat)";
        }
        var uq = StreamRules.FinalQuat(f.Yaw0Deg);
        if (not is null && !StreamRules.QuatOk(uq))
            not = $"the upright quat {QuatText(uq)} is not a unit quat";
        if (not is null)
        {
            f.UprightText = $"not set upright: {not}";
            StopFlight(t, f, why, frame, tag);
            return null;
        }
        if (WriteQuat(t, f, uq, frame, out var driven) is { } qs)
        {
            f.UprightText = "the upright write failed";
            StopFlight(t, f, why, frame, tag);
            return qs;
        }
        if (driven)
            f.UprightText = "not set upright: the game drove the quat at the upright write";
        else
        {
            f.UprightText = $"set upright {QuatText(uq)} once";
            f.LastQuat = uq;
            f.QuatWrites++;
        }
        StopFlight(t, f, why, frame, tag);
        return null;
    }

    private const int FieldQuat = 0x170;

    private void StopFlight(TrackEntry t, Flight f, string why, long frame, string? tag = null)
    {
        if (f.Stopped)
            return;
        f.Flying = false;
        f.Stopped = true;
        f.StopWhy = why;
        _chain.OnMemberFlight(t.Key, MemberPhase.Stopped, Stopwatch.GetTimestamp());   // for the per-member log
        // the tumble angle of our last quat write (before an upright write at the stop, if any) and what the stop did
        NoteFlight($"FLIGHT {t.Label} {f.Leg.Name} stopped{(tag is null ? "" : $" ({tag})")} f={frame}: {why} ({f.FlightFrames} flight writes, game moved it {f.GameMoved} times; " +
                   (f.Leg.Tumble ? $"{f.QuatWrites} quat writes, last tumble {(double.IsFinite(f.LastTumbleDeg) ? $"{f.LastTumbleDeg:0} deg" : "none")}" +
                                   $"{(f.UprightText is { } ut ? $", {ut}" : "")}; " : "") +
                   $"no more writes, it stays where it is, our last write {V3(f.LastWritten)})");
        NoteHomingShift(t, f, "at its stop");
    }

    /// <summary>Stops every flight that has not stopped (started or not). No write follows for any of them.</summary>
    private void StopAllFlights(string why)
    {
        var frame = Interlocked.Read(ref _frameNo);
        foreach (var t in _table)
        {
            if (t.Flight is { Stopped: false } f)
                StopFlight(t, f, why, frame);
        }
    }

    /// <summary>
    /// an immediate stop read from the quest state (StepQuestState, StepWindDown): every flight not stopped goes
    /// through StopUpright (a tumbling barrel that is fully verified right now, reads first, gets the upright quat once; anything not
    /// verified stops with no write), but only on the OnUpdate thread outside any hook, with no flight hold, no area change and no
    /// quest callback waiting; otherwise (and for the rest) StopAllFlights as before. A surprise from the upright write is a flight
    /// surprise as in FlightStep.
    /// </summary>
    private void StopAllFlightsUpright(string why)
    {
        var frame = Interlocked.Read(ref _frameNo);
        if (GetCurrentThreadId() != _updateTid || _hookDepth != 0 || FlightHoldReason() is not null || _busyReason is not null || !QuestCbQueue.IsEmpty)
            return;   // the caller's StopAllFlights stops them with no write
        var vtBarrel = _modBase + (nint)BarrelVtableRva;
        foreach (var t in _table.ToList())
        {
            if (t.Flight is not { Stopped: false } f)
                continue;
            if (StopUpright(t, f, why, frame, vtBarrel, "quest state stop") is { } surprise)
            {
                FlightSurprise(t, surprise, frame);
                return;
            }
        }
    }

    /// <summary>A surprise during a flight: stop every flight, one UNEXPECTED line, chain off for this start.</summary>
    private void FlightSurprise(TrackEntry? t, string why, long frame)
    {
        Note("UNEXPECTED", $"UNEXPECTED flight{(t is not null ? $" {t.Label} {t.Flight?.Leg.Name}" : "")}: {why}; every flight stops (no more writes), chain off for this start");
        _flightsOff = true;
        StopAllFlights($"surprise: {why}");
        OffStart($"flight surprise: {why}", frame);
    }

    /// <summary>Applies a surprise that Release noted (a flying barrel released). True when it did (the chain is now off).</summary>
    private bool ApplyFlightOff(long frame)
    {
        if (_flightOffPending is not { } why)
            return false;
        _flightOffPending = null;
        _flightsOff = true;
        StopAllFlights($"surprise: {why}");
        OffStart($"flight surprise: {why}", frame);
        return true;
    }

    /// <summary>
    /// Release of an entry with a flight (called from Release, which must not turn the chain off itself: DoCreate releases entries
    /// right before its call). A barrel released while flying is a surprise: every flight stops at once, the OFF follows at the next
    /// safe point (ApplyFlightOff). An arrived or stopped one without a blast gets one ARRIVE line.
    /// </summary>
    private void FlightReleased(TrackEntry e, Flight f, string why, long frame, long now)
    {
        if (f.Flying && !f.Stopped)
        {
            Note("UNEXPECTED", $"UNEXPECTED flight {e.Label} {f.Leg.Name}: released while flying ({why}); every flight stops (no more writes), chain off for this start");
            _flightsOff = true;
            _flightOffPending ??= $"{e.Label} released while flying ({why})";
            StopFlight(e, f, $"released while flying ({why})", frame);
            StopAllFlights($"surprise: {e.Label} released while flying");
            return;
        }
        if (!f.BlastNoted)
            NoteArrive($"ARRIVE {e.Label} {f.Leg.Name} released without a blast f={frame} ({why}); " +
                       (f.ArriveFrame >= 0 ? $"it had arrived {frame - f.ArriveFrame} frames ({Ms(now - f.ArriveTs):0} ms) earlier" : $"flight: {f.StopWhy ?? "not started"}") +
                       $", {f.FlightFrames} flight writes, game moved it {f.GameMoved} times");
    }

    /// <summary>The blast of an own barrel with a flight (from StepBlasts, before any flight write of this OnUpdate): one ARRIVE line, the flight stops.</summary>
    private void FlightBlast(TrackEntry e, Flight f, BlastRead b, bool valsOk, long frame)
    {
        if (f.BlastNoted)
            return;
        f.BlastNoted = true;
        var wasFlying = f.Flying && !f.Stopped;
        var plannedArrivalTs = f.StartFrame >= 0 ? FlightArrivalTs(f) : long.MinValue;   // the sped-up arrival when sped up
        string when;
        if (f.StartFrame < 0)
            when = $"before its flight started ({(f.Stopped ? f.StopWhy : "no +1 setup check passed yet")}), still at the start point";
        else if (wasFlying)
        {
            var sAt = FlightProgress(f, b.Ts);
            var before = Ms(plannedArrivalTs - b.Ts);
            var frameMs = _fps > 1 ? 1000.0 / _fps : double.NaN;
            when = $"STILL FLYING: s {sAt:0.000} at the blast, {f.FlightFrames} flight writes, {before:0} ms before the planned arrival" +
                   $"{(double.IsFinite(frameMs) ? $" (about {before / frameMs:0} frames at {_fps:0} fps)" : "")}";
        }
        else if (f.ArriveFrame >= 0)
            when = $"after its arrival: {b.Frame - f.ArriveFrame} frames ({Ms(b.Ts - f.ArriveTs):0} ms) after the arrival frame, " +
                   $"{Ms(b.Ts - plannedArrivalTs):0} ms after the planned arrival";
        else
            when = $"its flight had stopped ({f.StopWhy}) after {f.FlightFrames} flight writes";
        // a stream leg's target is where its flight really ends, its own target shifted by homing
        // (StreamRules.FlightPoint at s 1 = the leg's target + the whole HomeDelta); the root's spot is the true one of its run
        // (Flight.RootSpot), and, when homing moved the spot before its launch, the spot at its launch (the leg's center) too
        var target = f.Leg.Spot + (f.Leg.SweepDeg != 0 && f.Leg.Center is not null ? StreamRules.HomingOffset(f.HomeDelta, 1) : Vector3.Zero);
        var shiftedU = Vector2.Distance(new Vector2(target.X, target.Z), new Vector2(f.Leg.Spot.X, f.Leg.Spot.Z));
        var d = Vector3.Distance(b.Pos, target);
        var h = Vector2.Distance(new Vector2(b.Pos.X, b.Pos.Z), new Vector2(target.X, target.Z));
        var root = f.RootSpot ?? f.Leg.Center;   // the probes: the leg's center is the root's spot
        NoteArrive($"ARRIVE {e.Label} {f.Leg.Name} blew f={b.Frame} at {V3(b.Pos)}{(valsOk ? "" : " (values unreadable)")} cause {b.CauseText} owner " +
                   $"{b.Owner.ToString().ToLowerInvariant()}{(b.OnUpdateThread ? "" : " (off-thread)")}; {b.Frame - e.Key.CreateFrame} frames " +
                   $"({Ms(b.Ts - e.CreateTs):0} ms) since its create; {when}; distance from the spot {d:0.0} u (horizontal {h:0.0}, height " +
                   $"{b.Pos.Y - target.Y:+0.0;-0.0;0.0}), from our last write {Vector3.Distance(b.Pos, f.LastWritten):0.0} u; game moved it {f.GameMoved} times" +
                   // the arc ends at the leg's own target; the distance from the root's spot too
                   (root is { } c
                       ? $"; (the spot above is its target{(shiftedU >= 1f ? $", shifted {shiftedU:0} u by homing" : "")}) from the root's spot {Vector3.Distance(b.Pos, c):0.0} u (horizontal " +
                         $"{Vector2.Distance(new Vector2(b.Pos.X, b.Pos.Z), new Vector2(c.X, c.Z)):0.0}, height {b.Pos.Y - c.Y:+0.0;-0.0;0.0})" +
                         (f.RootSpot is { } rs && f.Leg.Center is { } lc && StreamRules.HorizDist(rs, lc) >= 1f
                             ? $", from the spot at its launch {Vector3.Distance(b.Pos, lc):0.0} u (horizontal {StreamRules.HorizDist(b.Pos, lc):0.0})"
                             : "")
                       : ""));
        if (!f.Stopped)
        {
            f.Flying = false;
            f.Stopped = true;
            f.StopWhy = "it blew";
        }
        NoteHomingShift(e, f, "at its blast");
    }

    private static bool SameBits(Vector3 a, Vector3 b) =>
        BitConverter.SingleToUInt32Bits(a.X) == BitConverter.SingleToUInt32Bits(b.X) &&
        BitConverter.SingleToUInt32Bits(a.Y) == BitConverter.SingleToUInt32Bits(b.Y) &&
        BitConverter.SingleToUInt32Bits(a.Z) == BitConverter.SingleToUInt32Bits(b.Z);

    /// <summary>s of a flight at now: from its start and the leg's flight time, or, once sped up, StreamRules.RetimedProgress.</summary>
    private double FlightProgress(Flight f, long now) => f.RetimeTs != 0
        ? StreamRules.RetimedProgress(f.RetimeS, Ms(now - f.RetimeTs) / 1000.0, f.RetimeRemainS)
        : ArcRules.Progress(Ms(now - f.StartTs) / 1000.0, f.Leg.FlightS);

    /// <summary>the Stopwatch time a started flight arrives: StartTs + its flight time, or the sped-up arrival.</summary>
    private static long FlightArrivalTs(Flight f)
    {
        var tps = (double)Stopwatch.Frequency;
        return f.RetimeTs != 0 ? f.RetimeTs + (long)(f.RetimeRemainS * tps) : f.StartTs + (long)(f.Leg.FlightS * tps);
    }

    /// <summary>
    /// Step 9b: applies ChainLoop's speed-ups (RetimeRequest, asked at a near blast read in step 9). Only a flight that is
    /// flying (started, not stopped) of an own barrel still tracked under the same key is sped up: from now, s goes on from where it is
    /// (FlightProgress at now) and the rest takes StreamRules.RetimeRemainMs (the wanted arrival, at most MaxSpeedUp times faster, at
    /// least MinRemainMs left, never slower). Nothing is read or written in the game here: the next position and quat writes are
    /// FlightStep's, with all its checks. A request that does not apply (busy frame, flight hold, not flying) is dropped, and ChainLoop
    /// gets the flight's real arrival back (OnMemberRetimeDropped).
    /// </summary>
    private void StepRetimes(long frame, long now)
    {
        var asks = _chain.TakeRetimes();
        if (asks.Count == 0)
            return;
        var hold = _busyReason ?? FlightHoldReason();
        foreach (var r in asks)
        {
            if (!_byAddr.TryGetValue(r.Key.Addr, out var t) || t.Key != r.Key || t.Flight is not { } f)
            {
                _chain.OnMemberRetimeDropped(r, 0, false, "not tracked or no flight");
                continue;
            }
            var started = f.StartFrame >= 0 && !f.Stopped;
            if (hold is not null || !f.Flying || f.Stopped || f.StartFrame < 0)
            {
                var why = hold ?? (f.Stopped ? $"its flight stopped: {f.StopWhy}" : "its flight has not started");
                NoteFlight($"FLIGHT {t.Label} {f.Leg.Name} f={frame}: not sped up ({why})");
                _chain.OnMemberRetimeDropped(r, started ? FlightArrivalTs(f) : 0, f.RetimeTs != 0, why);
                continue;
            }
            var s = FlightProgress(f, now);
            var oldRemain = Ms(FlightArrivalTs(f) - now);
            var newRemain = StreamRules.RetimeRemainMs(oldRemain, Ms(r.TargetTs - now));
            if (!(s < 1) || !double.IsFinite(newRemain) || !(newRemain < oldRemain))
            {
                NoteFlight($"FLIGHT {t.Label} {f.Leg.Name} f={frame}: not sped up (s {s:0.000}, {oldRemain:0} ms left)");
                _chain.OnMemberRetimeDropped(r, FlightArrivalTs(f), f.RetimeTs != 0, $"s {s:0.000}, {oldRemain:0} ms left");
                continue;
            }
            f.RetimeTs = now;
            f.RetimeS = s;
            f.RetimeRemainS = newRemain / 1000.0;
            _chain.OnMemberRetimed(t.Key, FlightArrivalTs(f));
            NoteFlight($"FLIGHT {t.Label} {f.Leg.Name} f={frame}: sped up after a near blast at s {s:0.000}: the rest of its flight {oldRemain:0} -> {newRemain:0} ms " +
                       $"({oldRemain / newRemain:0.00}x; wanted arrival +{r.TargetMs:0} ms after the root's blast, at most {StreamRules.MaxSpeedUp:0}x, at least " +
                       $"{StreamRules.MinRemainMs:0} ms left; s goes on from {s:0.000})");
        }
    }

    /// <summary>
    /// Step 12b': the re-throws ChainLoop asked for (PlanRethrows; at most one per frame). Only an own barrel still
    /// tracked under the same key, standing (not blown, not maybe-live, not removed by the game), whose flight arrived (stopped as
    /// "arrived", no blast seen) gets a new flight, and only after reads that confirm it now: on the OnUpdate thread outside any hook, no
    /// flight hold, no busy frame, no flight surprise pending; vtable uGm017, st 8, health > 0 through +0x888 (as FlightStep); +0x160..
    /// readable and finite (where it stands: the new flight's start, so its first write is next to it, never a jump); +0x170.. readable.
    /// The new flight is a plain arc (StreamRules.RethrowLeg: no spiral, no homing, tumbling) of RethrowMinS..RethrowMaxS from where it
    /// stands to 150 u from the spot. Nothing is written here: its writes are FlightStep's from the next frame (one +0x160 write with
    /// readback, at most one +0x170 write, the finite checks). Anything not confirmed: dropped (OnRethrowDropped), nothing changes.
    /// </summary>
    private void StepRethrows(long frame, long now)
    {
        var asks = _chain.TakeRethrows();
        if (asks.Count == 0)
            return;
        var hold = _busyReason ?? FlightHoldReason() ?? FlightOffProblem() ?? (_windDown is not null ? "the quest-end wind-down" : null);
        var tid = GetCurrentThreadId();
        if (hold is null && (tid != _updateTid || _hookDepth != 0))
            hold = $"off the OnUpdate thread or inside a hook (tid {tid}, hook depth {_hookDepth})";
        var vtBarrel = _modBase + (nint)BarrelVtableRva;
        foreach (var r in asks)
        {
            TrackEntry? t = null;
            var pos = default(Vector3);
            var quat = default(Quaternion);
            var why = hold;
            if (why is null)
                why = RethrowProblem(r, frame, vtBarrel, out t, out pos, out quat);
            if (why is not null)
            {
                // a transient hold (hold is not null) only clears the ask (asked again later, its first hold logged);
                // a barrel problem (RethrowProblem) ends the barrel's re-throws
                var transient = hold is not null;
                if (_chain.OnRethrowDropped(r, why, transient) && _byAddr.TryGetValue(r.Key.Addr, out var dt) && dt.Key == r.Key)
                    NoteFlight($"FLIGHT {dt.Label} {r.Name} f={frame}: {(transient ? "re-throw held back" : "not re-thrown")} ({why})");
                continue;
            }
            var flightS = StreamRules.RethrowFlightS(Ms(r.ArriveTs - now));
            string? legProblem = $"no flight time for an arrival {Ms(r.ArriveTs - now):0} ms from now";
            ArcLeg? leg = null;
            if (double.IsFinite(flightS))
                leg = StreamRules.RethrowLeg($"{t!.Flight!.Leg.Name}+{r.No}", t.Flight.Leg.Link, pos, r.Spot, r.Aim, flightS, r.ArriveMs, $"re-throw {r.No} of {r.Name}", out legProblem);
            if (leg is not { } nl)
            {
                var lw = legProblem ?? "no leg";
                NoteFlight($"FLIGHT {t!.Label} {r.Name} f={frame}: not re-thrown ({lw})");
                _chain.OnRethrowDropped(r, lw, transient: false);
                continue;
            }
            var old = t!.Flight!;
            var spin = nl.Tumble && !old.QuatDriven && StreamRules.QuatOk(quat) && double.IsFinite(ChainRules.YawDeg(quat));
            var nf = new Flight
            {
                Leg = nl, StartFrame = frame, StartTs = now, LastStepFrame = frame, LastStepTs = now, Flying = true, LastWritten = pos,
                LastQuat = quat, Yaw0Deg = ChainRules.YawDeg(quat), Spin = spin, QuatDriven = old.QuatDriven, Run = r.Run, RootSpot = old.RootSpot,
            };
            t.Flight = nf;
            var arrivalTs = now + (long)(flightS * Stopwatch.Frequency);
            _chain.OnRethrowStarted(r, arrivalTs, nl.Spot, flightS);
            NoteFlight($"FLIGHT {t.Label} {nl.Name} re-throw {r.No} starts f={frame}: it stood unblown at {V3(pos)} after its arrival; from there to {V3(nl.Spot)} " +
                       $"(aimed at {r.AimText}; {Vector3.Distance(nl.Spot, r.Spot):0} u from the spot {V3(r.Spot)}, at its own height) in {flightS:0.000} s, peak {nl.PeakH:0} u, " +
                       $"{(spin ? $"tumbling from yaw {nf.Yaw0Deg:0.0} deg" : "no tumble (the game drives its quat or the quat is not a unit quat)")}; arriving with " +
                       $"{r.Joins}; writes from the next OnUpdate (the same checks as every flight)");
        }
    }

    /// <summary>why the re-throw r may not start now (null = it may; t, pos and quat are then the barrel, where it stands, its quat).</summary>
    private string? RethrowProblem(RethrowRequest r, long frame, nint vtBarrel, out TrackEntry? t, out Vector3 pos, out Quaternion quat)
    {
        pos = default;
        quat = default;
        if (!_byAddr.TryGetValue(r.Key.Addr, out t) || t.Key != r.Key || !_table.Contains(t))
            return "not tracked under its key";
        if (t.OwnNo == 0 || t.Run != r.Run || t.RemovedByGame || t.State != TrackState.Standing)
            return $"not a standing own barrel of run {r.Run} (state {t.State}{(t.RemovedByGame ? ", removed by the game" : "")})";
        if (t.Flight is not { } f || !f.Stopped || f.StopWhy != "arrived" || f.BlastNoted || f.ArriveFrame < 0)
            return $"its flight did not end by arriving ({t.Flight?.StopWhy ?? "no flight"})";
        if (frame <= f.ArriveFrame)
            return "it arrived in this frame";
        var a = t.Key.Addr;
        if (!IsReadable(a, 8) || MemoryUtil.Read<nint>(a) != vtBarrel)
            return "its vtable is not uGm017";
        if (!IsReadable(a + FieldSt, 4) || MemoryUtil.Read<uint>(a + FieldSt) is var st && st != 8)
            return "st is not 8 (or not readable)";
        var f888 = IsReadable(a + 0x888, 8) ? MemoryUtil.Read<nint>(a + 0x888) : 0;
        if (!(f888 != 0 && ((long)f888 & 7) == 0 && IsReadable(f888 + 0x60, 8) && MemoryUtil.Read<float>(f888 + 0x64) > 0))
            return "not-blown cannot be confirmed (health through +0x888)";
        if (!IsReadable(a + CoordPositionOffset, 12))
            return "+0x160..+0x16B is not readable";
        pos = MemoryUtil.Read<Vector3>(a + CoordPositionOffset);
        if (!ChainRules.IsFinite(pos) || pos.Length() > 1e6f)
            return $"where it stands {V3(pos)} is not finite or too large";
        if (!IsReadable(a + FieldQuat, 16))
            return $"+0x{FieldQuat:X}..+0x{FieldQuat + 15:X} is not readable";
        quat = MemoryUtil.Read<Quaternion>(a + FieldQuat);
        if (!IsWritable(a + CoordPositionOffset, 12, out var w))
            return $"+0x160..+0x16B is not writable ({w})";
        return null;
    }

    /// <summary>
    /// Step 12b: every flying own barrel, from the frame after its +1 setup check passed, gets: still tracked under its key, same
    /// address, vtable uGm017, st 8, not blown (state and health); a read of +0x160..+0x168 against our last write ("game moved it");
    /// a read of +0x190..+0x25B (which float triples equal our last write); then the next arc point written to +0x160..+0x168 (checked
    /// writable first, each 4 bytes read back). At s = 1 the spot is written and the flight holds (ARRIVE "arrived, not blown").
    /// Nothing else is ever written, and nothing is written to a barrel that is not an own, tracked, verified one.
    /// </summary>
    private void StepFlights(long frame, long now)
    {
        if (ApplyFlightOff(frame))
            return;
        var any = false;
        foreach (var t in _table)
        {
            if (t.Flight is { Flying: true, Stopped: false })
            {
                any = true;
                break;
            }
        }
        if (!any)
            return;
        var tid = GetCurrentThreadId();
        if (tid != _updateTid || _hookDepth != 0)
        {
            FlightSurprise(null, $"flight step off the OnUpdate thread or inside a hook (tid {tid}, OnUpdate tid {_updateTid}, hook depth {_hookDepth})", frame);
            return;
        }
        if (FlightHoldReason() is { } hold)
        {
            StopAllFlights(hold);
            return;
        }
        var vtBarrel = _modBase + (nint)BarrelVtableRva;
        foreach (var t in _table.ToList())
        {
            if (t.Flight is not { Flying: true, Stopped: false } f || frame <= f.StartFrame)
                continue;
            if (FlightStep(t, f, frame, now, vtBarrel) is { } surprise)
            {
                FlightSurprise(t, surprise, frame);
                return;
            }
        }
    }

    /// <summary>One flight frame of one barrel. Returns a surprise (the caller stops every flight and turns the chain off), or null.</summary>
    private string? FlightStep(TrackEntry t, Flight f, long frame, long now, nint vtBarrel)
    {
        var a = t.Key.Addr;
        // pre-deploy a gap stop sets the barrel upright once when StopUpright fully verifies it first (reads only); an
        // unverified one stops with no write, as before
        if (frame != f.LastStepFrame + 1)
            return StopUpright(t, f, $"a frame without its flight step (last step f={f.LastStepFrame})", frame, vtBarrel, "gap");   // never jump along the arc
        // an OnUpdate gap that the frame count does not show (frames only advance in OnUpdate, e.g. SPL events paused): stop, no OFF
        if (PluginRules.FlightGapProblem(Ms(now - f.LastStepTs), Ms(now - f.StartTs), f.Leg.FlightS) is { } gap)
            return StopUpright(t, f, gap, frame, vtBarrel, "gap");
        if (!_byAddr.TryGetValue(a, out var cur) || !ReferenceEquals(cur, t) || !_table.Contains(t))
            return $"{t.Label} is no longer tracked under its address 0x{a:X}";
        if (t.State == TrackState.MaybeLive)
        {
            StopFlight(t, f, "an epoch came (maybe-live)", frame);   // NewEpochV1 stops flights first; kept as a guard
            return null;
        }
        if (t.State == TrackState.Blown)
        {
            StopFlight(t, f, "it blew", frame);                       // StepBlasts stops it first; kept as a guard
            return null;
        }
        if (!IsReadable(a, 8) || MemoryUtil.Read<nint>(a) != vtBarrel)
            return $"{t.Label} 0x{a:X}: its vtable is no longer uGm017 while flying";
        if (!IsReadable(a + FieldSt, 4))
            return $"{t.Label}: st (+0x{FieldSt:X}) is not readable";
        var st = MemoryUtil.Read<uint>(a + FieldSt);
        if (st != 8)
            return $"{t.Label}: st {st} while flying, expected 8";
        // not blown: health through +0x888 (as ReadVals). 0 or less with no blast read yet = a blast this OnUpdate has not seen (it may be
        // running on another thread right now): this flight stops, no write, no OFF
        var f888 = IsReadable(a + 0x888, 8) ? MemoryUtil.Read<nint>(a + 0x888) : 0;
        if (f888 != 0 && ((long)f888 & 7) == 0 && IsReadable(f888 + 0x60, 8))
        {
            var hp = MemoryUtil.Read<float>(f888 + 0x64);
            if (!(hp > 0))
            {
                StopFlight(t, f, $"health {hp:0.0} with no blast read yet (a blast not seen yet)", frame);
                return null;
            }
        }
        else
        {
            // "not blown" cannot be confirmed: no write. Stopping is enough (nothing was written; ReadVals also reads it as NaN, no OFF)
            StopFlight(t, f, $"its health (+0x888 0x{(long)f888:X}) is not readable, so not-blown cannot be confirmed", frame);
            return null;
        }
        if (!IsReadable(a + CoordPositionOffset, 12))
            return $"{t.Label}: +0x160..+0x16B is not readable";
        var held = MemoryUtil.Read<Vector3>(a + CoordPositionOffset);
        var moved = !SameBits(held, f.LastWritten);
        if (!IsReadable(a + ArcRules.CopyFrom, ArcRules.CopyBytes))
            return $"{t.Label}: +0x{ArcRules.CopyFrom:X}..+0x{ArcRules.CopyFrom + ArcRules.CopyBytes - 1:X} is not readable";
        var blk = MemoryUtil.ReadBytes(a + ArcRules.CopyFrom, ArcRules.CopyBytes);
        var ours = ArcRules.CopiesOf(blk, f.LastWritten);
        var copies = $"copies of our last write {ArcRules.OffsetsText(ours)}";
        if (f.PrevWritten is { } pv)
            copies += $", of the write before {ArcRules.OffsetsText(ArcRules.CopiesOf(blk, pv))}";
        var s = FlightProgress(f, now);   // a sped-up flight goes on from where it was (StepRetimes)
        // the stream's spiral (the probes' arc for a leg without a sweep). homing: a stream leg (a sweep and a center,
        // the spot at its launch) follows the spot's move since its launch, blended by s (StreamRules.HomingOffset: 0 at the start, all
        // of it at the arrival), horizontally. While its run is the active one the move is taken anew each frame (the spot moves at most
        // 300 u/s, so the point moves smoothly); after that the last move stays. both through the StreamRules helpers the
        // offline tests drive (HomeDeltaFor, FlightPoint)
        f.HomeDelta = StreamRules.HomeDeltaFor(f.Leg, _chain.HomingLive(f.Run), _chain.HomeSpot, f.HomeDelta);
        var p = StreamRules.FlightPoint(f.Leg, s, f.HomeDelta);
        if (f.Leg.SweepDeg != 0 && f.Leg.Center is not null)
        {
            var shift = new Vector2(f.HomeDelta.X, f.HomeDelta.Z).Length();
            if (float.IsFinite(shift) && shift > f.HomeShiftU)
            {
                f.HomeShiftU = shift;
                _chain.OnMemberHomeShift(t.Key, shift);   // pure bookkeeping (the HOMING line of the run)
            }
        }
        if (!ChainRules.IsFinite(p) || p.Length() > 1e6f)
            return $"{t.Label}: the arc point {V3(p)} is not finite or too large";
        // the quat read before any write of this frame. Not our last quat write = the game drives the quat:
        // one FLIGHT line, no more quat writes for this barrel, no OFF (the position writes go on)
        var last = s >= 1;
        string quatText = "";
        Quaternion? q = null;
        if (f.Spin && !f.QuatDriven)
        {
            if (!IsReadable(a + FieldQuat, 16))
                return $"{t.Label}: +0x{FieldQuat:X}..+0x{FieldQuat + 15:X} is not readable";
            var heldQ = MemoryUtil.Read<Quaternion>(a + FieldQuat);
            // before our first quat write a change is the game's own setup:
            // the tumble starts from the quat it set
            if (f.QuatWrites == 0 && !SameBits(heldQ, f.LastQuat) && StreamRules.QuatOk(heldQ) && double.IsFinite(ChainRules.YawDeg(heldQ)))
            {
                NoteFlight($"FLIGHT {t.Label} {f.Leg.Name} f={frame}: the game set the quat {QuatText(heldQ)} after the +1 read {QuatText(f.LastQuat)}, " +
                           $"before our first quat write; the tumble starts from its yaw {ChainRules.YawDeg(heldQ):0.0} deg");
                f.LastQuat = heldQ;
                f.Yaw0Deg = ChainRules.YawDeg(heldQ);
            }
            if (!SameBits(heldQ, f.LastQuat))
            {
                f.QuatDriven = true;
                NoteFlight($"FLIGHT {t.Label} {f.Leg.Name} f={frame}: game drives the quat (+0x{FieldQuat:X} is {QuatText(heldQ)}, our last {QuatText(f.LastQuat)} " +
                           $"after {f.QuatWrites} quat writes); no more quat writes for this barrel, the flight goes on (no OFF)");
            }
            else
            {
                // the tumble axis at right angles to the homing-shifted path (HomeDelta is zero for a probe leg)
                var nq = last ? StreamRules.FinalQuat(f.Yaw0Deg) : StreamRules.TumbleQuat(f.Leg, s, f.Yaw0Deg, StreamRules.SpinTurnsPerS, f.HomeDelta);
                if (!StreamRules.QuatOk(nq))
                    return $"{t.Label}: the tumble quat {QuatText(nq)} at s {s:0.000} is not a unit quat";
                q = nq;
            }
        }
        if (!IsWritable(a + CoordPositionOffset, 12, out var why))
            return $"{t.Label}: +0x160..+0x16B is not writable ({why})";
        var bits = new[] { BitConverter.SingleToUInt32Bits(p.X), BitConverter.SingleToUInt32Bits(p.Y), BitConverter.SingleToUInt32Bits(p.Z) };
        for (var i = 0; i < 3; i++)
        {
            var off = CoordPositionOffset + 4 * i;
            if (!Write4(a + off, bits[i], false, out _, out var rb, out var nv, out var w2))
                return $"{t.Label}: +0x{off:X} was not writable right before its write ({w2}); the flight writes stopped there";
            if (rb != nv)
            {
                Note("READBACK", $"READBACK DIFFERS {t.Label} flight +0x{off:X}: wrote 0x{nv:X}, read back 0x{rb:X}");
                return $"{t.Label}: the readback of the flight write at +0x{off:X} differed";
            }
        }
        // the quat after the position (the same checks: writable, each 4 bytes read back; a difference is a surprise)
        if (q is { } wq)
        {
            // log only: where the rotation of our last quat shows in the +0x190.. block (as the position copies), once per flight
            if (!f.BasisNoted && f.QuatWrites >= 1)
            {
                f.BasisNoted = true;
                NoteFlight($"FLIGHT {t.Label} {f.Leg.Name} f={frame}: rotation of our last quat {QuatText(f.LastQuat)} in +0x{ArcRules.CopyFrom:X}..: " +
                           $"{StreamRules.BasisText(blk, f.LastQuat)} (log only)");
            }
            if (WriteQuat(t, f, wq, frame, out var driven) is { } qs)
                return qs;
            if (driven)
                quatText = "; quat: game-driven at our write (no more quat writes)";
            else
            {
                f.LastQuat = wq;
                f.QuatWrites++;
                if (!last)
                    f.LastTumbleDeg = StreamRules.TumbleAngleDeg(f.Leg.FlightS, s);
                quatText = $"; quat {QuatText(wq)}{(last ? " (upright)" : $" tumble {f.LastTumbleDeg:0} deg, spin {StreamRules.SpinAngleDeg(f.Leg.FlightS, s):0} deg")}";
            }
        }
        var lastWrite = f.LastWritten;
        f.PrevWritten = lastWrite;
        f.LastWritten = p;
        f.LastStepFrame = frame;
        f.LastStepTs = now;
        f.FlightFrames++;
        if (moved)
            f.GameMoved++;
        // per-frame lines only for the first frames of each flight and the frames the game moved it (low cap)
        if (StreamRules.FrameLine(f.FlightFrames, moved))
        {
            f.FrameLines++;
            NoteFlightFrame($"FLIGHT {t.Label} {f.Leg.Name} f={frame} #{f.FlightFrames} s {s:0.000} (+{Ms(now - f.StartTs):0.0} ms) st 8; +0x160 " +
                            $"{(moved ? $"game moved it: ours {V3(lastWrite)}, now {V3(held)}" : "held our last write")}; {copies}; wrote {V3(p)}, read back ok{quatText}");
        }
        if (last)
        {
            f.Flying = false;
            f.Stopped = true;
            f.StopWhy = "arrived";
            f.ArriveFrame = frame;
            f.ArriveTs = now;
            _chain.OnMemberFlight(t.Key, MemberPhase.Arrived, now);   // for the per-member log (pure bookkeeping)
            NoteArrive($"ARRIVE {t.Label} {f.Leg.Name} arrived, not blown: f={frame}, {frame - t.Key.CreateFrame} frames since its create, " +
                       $"{f.FlightFrames} flight writes, game moved it {f.GameMoved} times" +
                       (f.Leg.Tumble ? $", {f.QuatWrites} quat writes{(f.QuatDriven ? " (then the game drove the quat)" : f.Spin ? ", set upright" : " (no tumble)")}" : "") +
                       $"; holding at the spot (no more writes), watching until its blast or release");
            NoteHomingShift(t, f, "at its arrival");
        }
        return null;
    }

    // one HOMING line per member whose endpoint homing shifted (1 u or more), at its arrival, blast or stop (capped per start)
    private readonly LineCap _homingCap = new(StreamRules.MaxHomingLines);

    private void NoteHomingShift(TrackEntry t, Flight f, string when)
    {
        if (f.HomeNoted || !(f.HomeShiftU >= 1f))
            return;
        f.HomeNoted = true;
        switch (_homingCap.Take())
        {
            case LineCap.Answer.Write:
                Note("HOMING", $"HOMING {t.Label} {f.Leg.Name} (run {f.Run}): endpoint shifted {new Vector2(f.HomeDelta.X, f.HomeDelta.Z).Length():0} u " +
                               $"(largest {f.HomeShiftU:0} u) {when}, following the spot from {V3(f.Leg.Center ?? f.Leg.Spot)}");
                break;
            case LineCap.Answer.Limit:
                Note("HOMING", $"HOMING limit of {StreamRules.MaxHomingLines} member HOMING lines for this start reached (later ones are not written)");
                break;
        }
    }
}
