// PluginRules.cs - Mutually Multiplying Mega Barrels: pure helpers for decisions that Plugin*.cs makes.
//
// WHAT THIS FILE IS
//   Small decisions of the plugin glue, kept apart from Plugin*.cs so that they can be tested without the game: the known-live set
//   before our create, the +1 setup verdict of an own barrel, the hook-start byte check, the status line text, the sPlayer pending
//   timeout, the texts of the capped CAUSE and GIMMICK log lines (LineCap counts them) and the frame-time statistics (a fixed
//   histogram, so a RUN end line never sorts a long list).
//   No game reads, no game calls, no SharpPluginLoader types. Plugin*.cs reads the game and passes plain values here.

using System.Text;

namespace MultiplyingMegaBarrels;

/// <summary>The +1 setup check of an own barrel.</summary>
public enum SetupOutcome { Ok, Failed, NotChecked }

/// <summary>Plain values for the status line.</summary>
public sealed class StatusInputs
{
    public bool Enabled;
    public bool ModOff;
    public bool SoloUnavailable;
    public bool InQuest;
    public bool ToggleRecent;              // within 5 s of an on/off change
    public bool ToggleOn;
    public OffClass Off;
    public bool RunActive;
    public string RunText = "";        // "run 4: 12 blasts, misses 1/3 (pending 0)"
    public string? LastStopText;       // "run 4 stopped: 3 misses (12 blasts)"
    public bool LastStopRecent;        // within 5 s
    public bool QuestOk;
    public string? SoloWhy;            // the last per-second solo check (null = solo or not checked)
    public bool SoloReadFailure;
    public bool SoloReady;             // the load-time solo checks passed (sPlayer cross-check done)
    public bool CreateCapReached;      // the per-start own-create cap is reached (no new roots until the game restarts)
}

/// <summary>one return-address level of the cause scan as already collected (Rva from the exe base, the function start, the frame size, frame pointer).</summary>
public readonly record struct CauseLevel(long Rva, long Fn, int Frame, bool Fp, bool InExe);

/// <summary>
/// a per-start line cap. Take answers Write for the first Max lines, Limit once for the next one (write the one limit line
/// instead), then Drop. Seen counts every line asked for.
/// </summary>
public sealed class LineCap
{
    public enum Answer { Write, Limit, Drop }

    public int Max { get; }
    public long Seen { get; private set; }

    public LineCap(int max) => Max = max;

    public Answer Take()
    {
        Seen++;
        return Seen <= Max ? Answer.Write : Seen == Max + 1 ? Answer.Limit : Answer.Drop;
    }
}

public static class PluginRules
{
    public const int SPlayerPendingFrames = 600;   // OnUpdates with a main player before a pending sPlayer check counts as failed
    public const int MaxCauseLines = 200;          // CAUSE lines per start (then one limit line)
    public const int MaxGimmickLines = 60;         // GIMMICK lines per start (then one limit line)

    /// <summary>a BLAST that gets the CAUSE line: the scan ran and the cause is not 0DC, 19F or 262 (other sites, 0x12DB202 included, and Unknown).</summary>
    public static bool NeedsCauseLevels(bool scanned, BlastCause cause) =>
        scanned && cause is not (BlastCause.Chain or BlastCause.Slinger or BlastCause.Weapon);

    /// <summary>
    /// the CAUSE line: every level the cause scan collected (L1 is the call into the shell-create function, L8 is the level the
    /// cause is read from), each as exe+RVA or "outside exe", with its function start and frame size as the unwind found them, the
    /// number of levels and why the walk ended (or why the scan gave no levels).
    /// </summary>
    public static string CauseLevelsText(string label, string key, long frame, string causeText, IReadOnlyList<CauseLevel> levels, string scanWhy, string scanEnd)
    {
        var sb = new StringBuilder();
        sb.Append($"CAUSE {label} {key} f={frame} cause {causeText} levels {levels.Count}");
        if (levels.Count > 0)
        {
            sb.Append(':');
            for (var i = 0; i < levels.Count; i++)
            {
                var l = levels[i];
                var at = l.InExe ? $"exe+0x{l.Rva:X}" : "outside exe";
                var fn = l.Fn >= 0 ? $"fn exe+0x{l.Fn:X}" : "fn ?";
                var fr = l.Frame >= 0 ? $"frame 0x{l.Frame:X}" : "frame ?";
                sb.Append($"{(i == 0 ? " " : ", ")}L{i + 1} {at} ({fn}, {fr}{(l.Fp ? ", fp" : "")})");
            }
        }
        if (scanWhy.Length > 0)
            sb.Append($"; no scan result: {scanWhy}");
        else if (scanEnd.Length > 0)
            sb.Append($"; end: {scanEnd}");
        return sb.ToString();
    }

    public static string CauseLimitText(int max) =>
        $"CAUSE limit of {max} CAUSE lines for this start reached (later blasts of other causes get no CAUSE line)";

    /// <summary>
    /// the GIMMICK line for a gimmick-spawn hook call that did not become a tracked barrel (the play-test log had 376 hook calls and
    /// 363 tracked barrels). Only values the hook already had: a1, a2, the return value, whether its vtable read as uGm017 (null = not
    /// read: the return was 0), the thread, and why it was not tracked.
    /// </summary>
    public static string UntrackedGimmickText(long frame, uint tid, bool workerThread, long a1, long a2, long ret, bool? barrelVt, string reason) =>
        $"GIMMICK call not tracked f={frame} tid {tid}{(workerThread ? " (worker thread)" : "")} a1 0x{a1:X} a2 0x{a2:X} ret 0x{ret:X} " +
        $"barrel vtable {(barrelVt is { } v ? (v ? "yes" : "no") : "not read")}: {reason}";

    public static string GimmickLimitText(int max) =>
        $"GIMMICK limit of {max} GIMMICK lines for this start reached (later untracked hook calls get no line)";

    /// <summary>
    /// The known-live set right before our create: only the addresses whose
    /// vtable still reads uGm017 now. The others are added to gone (the game freed them since the last StepTracked).
    /// </summary>
    public static HashSet<nint> KnownLive(IEnumerable<nint> addrs, Func<nint, bool> stillBarrel, List<nint> gone)
    {
        var set = new HashSet<nint>();
        foreach (var a in addrs)
        {
            if (a == 0 || set.Contains(a) || gone.Contains(a))
                continue;
            if (stillBarrel(a))
                set.Add(a);
            else
                gone.Add(a);
        }
        return set;
    }

    /// <summary>The setup values the game writes at +1 (st 8, +0x878, +0xB98, +0x928 &amp; 6, +0x8D8 = 0x41).</summary>
    public static bool SetupValuesOk(bool readable, uint st, ulong f878, ulong fb98, uint f928, uint f8d8) =>
        readable && st == 8 && f878 != 0 && fb98 != 0 && (f928 & 6) == 6 && f8d8 == 0x41;

    /// <summary>
    /// The +1 verdict of an own barrel. A maybe-live entry (an epoch came) or one whose vtable is no longer uGm017 (the game freed it)
    /// is not checked: those are not "not set up". A barrel that blew before +1 passes only with the setup seen at its
    /// blast read. Otherwise the values at +1 must be the setup values and the health above 0.
    /// </summary>
    public static SetupOutcome SetupAtPlusOne(bool maybeLive, bool blown, bool setupAtBlast, bool vtOk, bool valuesOk, float health)
    {
        if (maybeLive)
            return SetupOutcome.NotChecked;
        if (blown)
            return setupAtBlast ? SetupOutcome.Ok : SetupOutcome.Failed;
        if (!vtOk)
            return SetupOutcome.NotChecked;
        return valuesOk && health > 0 ? SetupOutcome.Ok : SetupOutcome.Failed;
    }

    /// <summary>
    /// Refuse to hook a function whose first bytes look like another plugin's detour:
    /// / EB (jmp), FF 25 (jmp [rip]), 48 B8 or 49 BB (mov rax|r11, imm64 then a jump through the register), 68 (push imm32; ret),
    /// CC (a breakpoint), or first 5 bytes that differ from the bytes the load scan read and checked.
    /// </summary>
    public static string? HookStartProblem(byte[]? now, byte[]? atScan)
    {
        if (now is null || now.Length < 5)
            return "the first bytes are not readable";
        var b0 = now[0];
        var b1 = now[1];
        if (b0 == 0xE9)
            return "it starts with E9 (jmp rel32; another plugin may have hooked it)";
        if (b0 == 0xEB)
            return "it starts with EB (jmp rel8; another plugin may have hooked it)";
        if (b0 == 0xFF && b1 == 0x25)
            return "it starts with FF 25 (jmp [rip]; another plugin may have hooked it)";
        if (b0 == 0x48 && b1 == 0xB8)
            return "it starts with 48 B8 (mov rax, imm64; a jump through rax, another plugin may have hooked it)";
        if (b0 == 0x49 && b1 == 0xBB)
            return "it starts with 49 BB (mov r11, imm64; a jump through r11, another plugin may have hooked it)";
        if (b0 == 0x68)
            return "it starts with 68 (push imm32; a push/ret jump, another plugin may have hooked it)";
        if (b0 == 0xCC)
            return "it starts with CC (a breakpoint)";
        if (atScan is not null && atScan.Length >= 5)
        {
            for (var i = 0; i < 5; i++)
            {
                if (now[i] != atScan[i])
                    return $"the first 5 bytes changed since the load scan ({Hex(atScan, 5)} -> {Hex(now, 5)})";
            }
        }
        return null;
    }

    public static string Hex(byte[] bytes, int count) => string.Join(" ", bytes.Take(count).Select(x => x.ToString("X2")));

    /// <summary>The status line. The quest/area branch comes before the solo branch, and a solo read failure is told apart.</summary>
    public static string? StatusText(StatusInputs s)
    {
        if (!s.Enabled)
            return null;
        if (s.ModOff)
            return "Chain: MOD off - see log";
        if (s.SoloUnavailable)
            return "Chain: solo check unavailable - chain will not run (see log)";
        if (!s.InQuest && !s.ToggleRecent)
            return null;
        if (!s.ToggleOn)
            return "Chain: OFF (Enabled = false)";
        if (s.Off == OffClass.ForQuest)
            return "Chain: OFF for this quest - see log";
        if (s.Off == OffClass.ForStart)
            return "Chain: OFF until restart - see log";
        if (s.RunActive)
            return $"Chain: ON - {s.RunText}";
        if (s.LastStopText is not null && s.LastStopRecent)
            return $"Chain: ON - {s.LastStopText}";
        // after the per-start create cap no root is accepted until the game is started again
        if (s.CreateCapReached)
            return $"Chain: ON - no new chains: {ChainLoop.MaxOwnCreatesPerStart} barrels made this game start (restart the game to chain again)";
        if (s.InQuest && !s.QuestOk)
            return "Chain: ON - paused: quest/area changing";
        if (s.InQuest && s.SoloWhy is not null)
        {
            if (!s.SoloReady)
                return "Chain: ON - paused: solo check not ready (see log)";
            return s.SoloReadFailure ? "Chain: ON - paused: solo check not readable (see log)" : "Chain: ON - paused: not solo";
        }
        return "Chain: ON - waiting for your barrel";
    }

    /// <summary>the RunText of the status line, with the run's wait W ("run 4: 12 blasts, misses 1/3 (pending 0), wait 70 ms").</summary>
    public static string RunStatusText(int run, int blasts, string streakText, double waitMs) =>
        $"run {run}: {blasts} blasts, {streakText.Replace("streak", "misses")}, wait {waitMs:0} ms";

    /// <summary>the LastStopText of the status line, with the run's wait W (English, as before; the "too close" text is gone).</summary>
    public static string StopStatusText(int run, string reason, int blasts, double waitMs)
    {
        var what = reason.StartsWith("L12") ? $"3 misses ({blasts} blasts)"
            : reason.StartsWith("child own#") ? $"next barrel did not go off ({blasts} blasts)"
            : reason.StartsWith("L8: live") && reason.Contains("still at the cap") ? $"too many barrels at the spot ({blasts} blasts)"
            // pre-deploy S1 not made because too many barrels stand (the stand cap or the tracked cap held it past
            // the 400-ms bound); the status names the own leftovers of earlier runs
            : reason.StartsWith("L3: the parent's blast was read") && (reason.Contains("tracked cap:") || reason.Contains("stand cap:"))
                ? $"stream not started: too many barrels standing ({LeftoverCount(reason)} own leftovers from earlier runs)"
            // the 400-ms bound of the wait (EvaluateLink L3, the Tick backstop, or CallTimeProblem after a slow Flush)
            : reason.StartsWith("L3: the parent's blast was read") && reason.Contains("over the bound") ? $"waited too long for the next barrel ({blasts} blasts)"
            : reason.StartsWith("L3: the waiting link") ? $"waited too long for the next barrel ({blasts} blasts)"
            : reason.StartsWith("CREATE own#") && reason.Contains("over the bound") ? $"waited too long for the next barrel ({blasts} blasts)"
            : reason.StartsWith("L4: child blew at +0") ? "new barrel blew before setup (test data); off for this quest"
            : reason.StartsWith("L5") ? "not solo"
            : reason == "switched off" ? "switched off (Enabled = false)"
            // the create cap and the quest-state wind-down end the launching (no OFF)
            : reason.StartsWith("L3: the own-create cap") ? $"the limit of {ChainLoop.MaxOwnCreatesPerStart} barrels per game start was reached ({blasts} blasts)"
            : reason.StartsWith("quest complete") || reason.StartsWith("quest state left 0x2 (now 0x3") ? "the target is done: the barrels out land, no new ones"
            : reason.StartsWith("arc probe:") ? "arc probe: 2 barrels launched"
            // its own ends
            : reason.StartsWith("stream over:") ? $"stream over ({StreamCounts(reason)})"
            : reason.StartsWith("stream: watching ended") ? "stream: stopped watching after 60 s (no OFF)"
            // the volley's own ends
            : reason.StartsWith("volley over:") ? $"volley over ({VolleyCounts(reason)})"
            : reason.StartsWith("volley probe: watching ended") ? "volley probe: stopped watching after 60 s (no OFF)"
            : reason.Contains("too many barrels standing for the volley") ? "volley not started: too many barrels standing"
            : reason.Contains("not made: another barrel is still standing") ? $"{(reason.Contains("P2 not made") ? "P2" : "P1")} not made: another barrel is standing - place one barrel at a time"
            : reason.Length > 60 ? reason[..60] : reason;
        return $"run {run} stopped: {what}, wait {waitMs:0} ms";
    }

    /// <summary>the number after "own leftovers from earlier runs " in a stream wait text ("?" when it is not there).</summary>
    public static string LeftoverCount(string reason)
    {
        const string tag = "own leftovers from earlier runs ";
        var i = reason.LastIndexOf(tag, StringComparison.Ordinal);
        if (i < 0)
            return "?";
        var j = i + tag.Length;
        var k = j;
        while (k < reason.Length && char.IsAsciiDigit(reason[k]))
            k++;
        return k > j ? reason[j..k] : "?";
    }

    /// <summary>"3 of 3 made, 2 blown, 1 gone" from a "volley over: ..." reason (the part before " (" or the whole rest).</summary>
    public static string VolleyCounts(string reason)
    {
        var rest = reason.StartsWith("volley over: ") ? reason["volley over: ".Length..] : reason;
        var cut = rest.IndexOf(" (", StringComparison.Ordinal);
        rest = cut >= 0 ? rest[..cut] : rest;
        return rest.Replace(" gone without a blast", " gone");
    }

    /// <summary>"16 of 16 made, 12 blown, 0 gone, 4 removed" from a "stream over: ..." reason (the part before " (").</summary>
    public static string StreamCounts(string reason)
    {
        var rest = reason.StartsWith("stream over: ") ? reason["stream over: ".Length..] : reason;
        var cut = rest.IndexOf(" (", StringComparison.Ordinal);
        rest = cut >= 0 ? rest[..cut] : rest;
        return rest.Replace(" gone without a blast", " gone").Replace(" removed by the game at setup", " removed");
    }

    /// <summary>the RunText of the status line ("stream 3: 7 of 16 launched so far, 5 standing (up to 8)").</summary>
    /// m = StreamRules.Unbounded (no count cap): "stream 3: 7 launched so far, ...".
    public static string StreamStatusText(int run, int made, int m, int standing, bool watching, int standCap = StreamRules.MaxStanding) =>
        $"stream {run}: {made}{(m == StreamRules.Unbounded ? "" : $" of {(watching ? made.ToString() : $"up to {m}")}")} launched{(watching ? "" : " so far")}, {standing} standing " +
        $"(up to {standCap}){(watching ? ", waiting for them to blow" : "")}";   // standCap, the cap in force (16 with pairs)

    /// <summary>
    /// the RunText of the status line ("volley 3: 2 of 3 launched, 1 standing, wait 70 ms (own barrels may share
    /// BE4 while standing, up to 3)").
    /// </summary>
    public static string VolleyStatusText(int run, int made, int n, int standing, bool watching, double waitMs) =>
        $"volley {run}: {made} of {n} launched{(watching ? "" : " so far")}, {standing} standing, wait {waitMs:0} ms " +
        $"(own barrels may share BE4 while standing, up to {n})";

    /// <summary>
    /// no create (no game call) after a flight surprise. pending = a flying barrel was released and the OFF is not
    /// applied yet (Plugin.ApplyFlightOff); flightsOff = a surprise happened in this start. Null when neither.
    /// </summary>
    public static string? FlightOffProblem(string? pending, bool flightsOff) =>
        pending is not null ? $"a flight surprise is pending ({pending})"
        : flightsOff ? "flights are off for this start after a flight surprise"
        : null;

    /// <summary>
    /// why a flying barrel must stop before this OnUpdate's write (null = it may go on): an OnUpdate gap (more than
    /// MaxStepGapMs since its last step, e.g. SPL events paused) or a flight that should already have arrived (elapsed beyond the
    /// flight time + MaxStepGapMs while still flying). The flight stops (no write, no OFF).
    /// </summary>
    public static string? FlightGapProblem(double msSinceLastStep, double msSinceStart, double flightS)
    {
        if (!(msSinceLastStep <= MaxStepGapMs))
            return $"gap: {msSinceLastStep:0.0} ms since its last step (more than {MaxStepGapMs:0} ms)";
        if (!(msSinceStart <= flightS * 1000 + MaxStepGapMs))
            return $"gap: {msSinceStart:0.0} ms since its start, over its flight time {flightS * 1000:0} ms + {MaxStepGapMs:0} ms";
        return null;
    }

    public const double MaxStepGapMs = 100;

    /// <summary>A pending sPlayer cross-check counts as failed at the first quest enter or after 600 OnUpdates with a main player.</summary>
    public static bool SPlayerPendingTimedOut(int framesWithPlayer, bool questEntered) => questEntered || framesWithPlayer >= SPlayerPendingFrames;

    /// <summary>
    /// The three create-race checks of CallTimeProblem: a game barrel create in flight, the foreign-create sequence moved since the
    /// gates, or a new barrel queued / dropped on another thread. DoCreate reads them again right before the call,
    /// because the known-live set is built between CallTimeProblem and the call. Null when none.
    /// </summary>
    public static string? CreateRaceProblem(int inFlight, long seqNow, long seqAtGate, bool queueEmpty, int dropped)
    {
        if (inFlight != 0)
            return "a game barrel create is in flight";
        if (seqNow != seqAtGate)
            return "a game barrel create ran after the gates were checked";
        if (!queueEmpty || dropped != 0)
            return "a new barrel was created on another thread after the gates were checked";
        return null;
    }

    /// <summary>
    /// the parent re-check of a delayed create (BuildLinkInputs for L4 at every evaluation, with ageMs null because ChainLoop bounds
    /// the age itself; CallTimeProblem right before the call, with the age). The create's a2 is the parent's +0xBF0 value captured at its
    /// blast read, so the parent is never passed to the game and never read for a2 later;
    /// it is read only for this check. The parent must be younger than ChainLoop.ParentMaxAgeMs (the game frees a blown barrel ~0.53 s
    /// after its blast), still be in the track table under the same key (not released, its address not reused by a newer barrel), and
    /// its vtable must still read uGm017. Order: age, table, readable, vtable. Null when fine.
    /// </summary>
    public static string? ParentRecheckProblem(double? ageMs, bool entrySameKey, bool vtReadable, bool vtIsBarrel)
    {
        if (ageMs is { } a && !(a >= 0 && a <= ChainLoop.ParentMaxAgeMs))
            return $"the parent's blast was read {a:0.0} ms ago (bound {ChainLoop.ParentMaxAgeMs:0} ms; the game frees a blown barrel about 0.53 s after its blast)";
        if (!entrySameKey)
            return "the parent is no longer tracked under the same key (released, or its address was reused)";
        if (!vtReadable)
            return "the parent's vtable is not readable";
        if (!vtIsBarrel)
            return "the parent's vtable is no longer uGm017";
        return null;
    }

    /// <summary>
    /// the MOD is ready only when its state is Ready, it is not broken (a ChainOff that threw) and the hooks are live
    /// (_modReady 1). Used for ModReady (R1, L1), CallTimeProblem and DoCreate. Null when ready.
    /// </summary>
    public static string? ModNotReadyProblem(bool stateReady, bool broken, int modReady)
    {
        if (!stateReady)
            return "the MOD is not in the Ready state";
        if (broken)
            return "the MOD is broken for this start (the chain could not be turned off after an exception)";
        if (modReady != 1)
            return "the hooks are inert (the MOD is not marked ready for them)";
        return null;
    }

    /// <summary>
    /// the last checks in DoCreate, after the known-live set and right before the call, in this order: the parent's own
    /// address was found gone by the known-live set (its vtable is no longer uGm017), the three create-race checks read again (race),
    /// a quest callback came, the MOD is no longer ready. Any one refuses the create (CREATE NOT made, the run ends). Null when none.
    /// </summary>
    public static string? LastCallProblem(nint parentAddr, IReadOnlyCollection<nint> gone, string? race, bool questCbQueueEmpty, string? modNotReady,
        bool parentFree = false)
    {
        // stream (S2 on, parentFree): the root is not checked here (the game may have freed it; it is never passed to the game)
        if (!parentFree && (parentAddr == 0 || gone.Contains(parentAddr)))
            return "the parent's own address was found gone by the known-live set (its vtable is no longer uGm017)";
        if (race is not null)
            return race;
        if (!questCbQueueEmpty)
            return "a quest callback came";
        if (modNotReady is not null)
            return modNotReady;
        return null;
    }
}

/// <summary>
/// Frame-time statistics in a fixed histogram (0.25-ms buckets up to 200 ms, one overflow bucket), so the mean, p95 and max of a
/// whole quest cost O(800) to read, never a sort of a long list.
/// </summary>
public sealed class FrameStats
{
    public const double BucketMs = 0.25;
    public const int Buckets = 800;
    private readonly long[] _h = new long[Buckets + 1];

    public long Count { get; private set; }
    public double Sum { get; private set; }
    public double Max { get; private set; }
    public long Over16 { get; private set; }
    public long Over33 { get; private set; }

    public void Add(double ms)
    {
        if (!double.IsFinite(ms) || ms < 0)
            ms = 0;
        Count++;
        Sum += ms;
        if (ms > Max)
            Max = ms;
        if (ms > 16.7)
            Over16++;
        if (ms > 33.0)
            Over33++;
        _h[Math.Min((int)(ms / BucketMs), Buckets)]++;
    }

    public void Clear()
    {
        Array.Clear(_h);
        Count = 0;
        Sum = 0;
        Max = 0;
        Over16 = 0;
        Over33 = 0;
    }

    public double Mean => Count == 0 ? 0 : Sum / Count;

    /// <summary>The upper edge of the bucket that holds the 95th percentile (never above the max).</summary>
    public double P95
    {
        get
        {
            if (Count == 0)
                return 0;
            var target = (long)Math.Ceiling(Count * 0.95);
            long acc = 0;
            for (var i = 0; i <= Buckets; i++)
            {
                acc += _h[i];
                if (acc >= target)
                    return i == Buckets ? Max : Math.Min(Max, (i + 1) * BucketMs);
            }
            return Max;
        }
    }

    public string Text => Count == 0 ? "n/a" : $"mean/p95/max {Mean:0.0}/{P95:0.0}/{Max:0.0}";
}
