// ChainLoop.cs - Mutually Multiplying Mega Barrels: the pure run logic.
//
// WHAT THIS FILE IS
//   The on/off (OnEnabled, fed from the Enabled setting every OnUpdate), the chain-off reasons (forQuest / forStart), the run
//   state machine (Idle -> LinkDue(k) -> Creating -> WaitChild(k) -> LinkDue(k+1) -> ... -> ended -> Idle), the root gates R1-R12,
//   the link gates L1-L13 with their report order, the BE4 rule, the frozen create plan, the stream of own barrels (pairs, refill,
//   re-throw, homing, own leftovers as roots, the stop rules) and the crash-guard numbers.
//   It never reads game memory, never calls the game and never touches hooks. Plugin.cs reads the game, fills the plain values
//   below, and acts on what this class returns. All log text goes through the Action<string, string> given to the constructor
//   (kind, text). Every instance method must be called on the OnUpdate thread.
//
// TIME
//   "Ts" values are Stopwatch ticks (ticksPerSecond from the constructor). "Frame" is the OnUpdate frame number.
//   A blast stamped frame f (shell hook in the job phase after OnUpdate f) is handled in OnUpdate f+1.

using System.Numerics;
using System.Text;

namespace MultiplyingMegaBarrels;

/// <summary>A barrel identity: its address and the frame it was created in (addresses are reused by the game).</summary>
public readonly record struct BarrelKey(nint Addr, long CreateFrame)
{
    public override string ToString() => $"0x{(long)Addr:X}@{CreateFrame}";
}

/// <summary>
/// a speed-up ChainLoop asks of a flying stream member after a near blast: arrive at TargetTs (Stopwatch time; TargetMs after
/// the root's blast) if StreamRules.RetimeRemainMs allows it (at most MaxSpeedUp times faster, at least MinRemainMs left). WasMs is its
/// planned arrival before this request (Plugin gives it back with OnMemberRetimeDropped when it does not apply the request).
/// </summary>
public readonly record struct RetimeRequest(BarrelKey Key, string Name, double TargetMs, long TargetTs, double WasMs);

/// <summary>Blast cause from the CALLER scan of the `_00` shell: L8 +0x12DB0DC / +0x12DB19F / +0x12DB262 / other / no scan.</summary>
public enum BlastCause { Unknown, Chain, Slinger, Weapon, Other }

/// <summary>Owner of the `_00` shell (+0xB70), read in the `_01` hook.</summary>
public enum OwnerKind { Unknown, Main, Other }

/// <summary>Watching: every volley create is done or stopped; the run waits for its barrels to blow or go.</summary>
public enum RunState { Idle, LinkDue, Creating, WaitChild, Watching }

public enum OffClass { None, ForQuest, ForStart }

public enum ToggleResult { None, TurnedOn, TurnedOff }

/// <summary>One barrel blast as Plugin.cs read it (in the shell hook) and matched to the track table (in OnUpdate).</summary>
public sealed class BlastRead
{
    public BarrelKey Key;
    public string Label = "";
    public bool Tracked;
    public bool IsOwn;
    public bool? ByMain;               // its create's a3 was the main player (null: unknown or untracked)
    public long Frame;                 // OnUpdate frame f whose job phase ran the hook
    public long Ts;                    // Stopwatch time in the hook
    public bool OnUpdateThread;
    public int Epoch;
    public int QuestId;
    public BlastCause Cause;
    public long SiteRva = -1;          // raw L8 return site (offset from the exe base), -1 if none
    public OwnerKind Owner;
    public bool AllReadable;
    public Vector3 Pos;
    public Quaternion Quat;
    public uint BE4, BF0, C20, C08, F928;
    public float Health = float.NaN;
    public int St = -1;
    public bool SetupAtBlastOk;
    // for an own barrel whose flight did not end by arriving (it stopped in the air, never started, or still
    // flies), how its flight ended (Plugin, from TrackEntry.Flight); null when it arrived (on the ground) or it is not own
    public string? OwnUnlanded;
    // a barrel the hunter shot with the slinger (ShotRoot.Noted), how its shot ended, and, once it is read as placed (ShotRoot.AsPlaced),
    // the spots to try after Pos when the game finds no ground there
    public bool Shot;
    public int ShotEnd;
    public IReadOnlyList<Vector3> OtherSpots = Array.Empty<Vector3>();

    public string CauseText => ChainRules.CauseText(Cause, SiteRva);
}

/// <summary>Values Plugin.cs supplies for a root decision (R1, R2, R4).</summary>
public sealed class RootContext
{
    public bool ModReady;
    public bool QuestOk;
    public string QuestWhy = "";
    public int Epoch;
    public int QuestId;
    public long Frame;
    public long NowTs;
    public Vector3? PlayerPos;
    public bool WindDown;              // the quest-end wind-down is on (an own leftover is no root then)
    public IReadOnlyList<Vector3>? Monsters;   // the live large monsters' positions, read now; only with a candidate shot with the slinger (R12)
}

/// <summary>
/// a re-throw ChainLoop asks of Plugin (PlanRethrows / TakeRethrows): fly the standing member Key from where it stands to
/// Aim (the latest blast of the run near the spot, kept within SpotReachU of Spot, the homing spot now; Plugin lands it there
/// at the barrel's own height), arriving ArriveMs after the root's blast (ArriveTs, Stopwatch time). No = its re-throw number
/// (1..MaxRethrows); AskMs = when it was asked (ms after the root's blast); AimText says which blast it aims at. Plugin checks the
/// barrel and its read position and reports OnRethrowStarted or OnRethrowDropped.
/// </summary>
public readonly record struct RethrowRequest(BarrelKey Key, string Name, int Run, int No, Vector3 Spot, Vector3 Aim, double ArriveMs, long ArriveTs, string Joins,
                                             double AskMs, string AimText);

/// <summary>Values Plugin.cs supplies for a link decision (every gate input, read before the decision).</summary>
public sealed class LinkInputs
{
    public long Frame;
    public long NowTs;
    public bool ModReady;
    public bool QuestOk;
    public string QuestWhy = "";
    public int Epoch;
    public int QuestId;
    public bool ThreeMisses;           // L12, from HitJudge after step 10
    public bool StreamMissStop;        // StreamRules.MissStreakStop member blasts in a row settled MISS (HitJudge.StreakStop)
    public string StreakText = "";
    public bool ParentVtOk;            // L4: the parent's vtable still reads uGm017
    public string ParentVtText = "";
    public bool ParentSetupOk;         // L4 for k >= 2: the parent (child k-1) passed its +1 setup check (or the setup was seen at its blast read)
    public Vector3? PlayerPos;         // logged only (no L6 gate); null = not readable, logged as n/a
    public int OwnBlown, OwnStanding, Foreign, Maybe; // L8
    public int FreeEntries;            // L9
    public bool CreateKnown;           // L10
    public bool AddUnitKnown;
    public bool Foreground;
    public string ForegroundText = "";
    /// <summary>L11 BE4 rule: fresh +0xBE4 reads of every Standing or MaybeLive track entry (null = unreadable).</summary>
    public List<(string Label, uint? Be4)> Be4Reads = new();
    // Standing game (not own) barrels within StreamRules.NearSpotU of the spot
    // (an unreadable position counts), and own tracked unblown barrels that are not members of the active run (leftovers; logged only)
    public int GameStandingNear;
    public int OwnLeftovers;
    public int InFlight;               // L13
    public bool ForeignCreateRecent;
    public bool QueueEmpty;
    public double Fps;
    public double CensusUs;
}

/// <summary>The frozen create plan. Computed and validated before the first ADDUNIT_LOCK read; readonly afterwards.</summary>
public readonly struct ChainPlan
{
    public string Tag { get; }
    public int Run { get; }
    public int Link { get; }
    public Vector3 Pos { get; }
    public Quaternion Quat { get; }        // the quat to write (yaw-only of the root's stored quat)
    public Quaternion RootQuat { get; }    // the root's stored quat as read (never written)
    public float RootYawNorm { get; }
    public uint BE4 { get; }
    public uint BF0 { get; }               // the parent's +0xBF0, passed to create as a2 (0..ChainRules.MaxBf0)
    public uint C20 { get; }
    public uint C08 { get; }
    public BarrelKey ParentKey { get; }
    public string ParentLabel { get; }
    public long ParentBlastFrame { get; }
    public long ParentBlastTs { get; }
    public long PlanFrame { get; }
    public string Be4Note { get; }
    public string? Problem { get; }
    /// <summary>the run's wait W (ms after the parent's blast read); CallTimeProblem checks it again right before the call.</summary>
    public double WaitMs { get; init; }
    /// <summary>the flight of this create (Pos is then its start point, not the spot); null without the probe.</summary>
    public ArcLeg? Arc { get; init; }
    /// <summary>stream (S2 on): the parent (the root) is not re-checked before the call; a2 is its +0xBF0 read at its blast.</summary>
    public bool ParentFree { get; init; }

    public bool IsValid => Tag is not null && Problem is null;
    public uint PosXBits => BitConverter.SingleToUInt32Bits(Pos.X);
    public uint PosYBits => BitConverter.SingleToUInt32Bits(Pos.Y);
    public uint PosZBits => BitConverter.SingleToUInt32Bits(Pos.Z);
    public uint QxBits => BitConverter.SingleToUInt32Bits(Quat.X);
    public uint QyBits => BitConverter.SingleToUInt32Bits(Quat.Y);
    public uint QzBits => BitConverter.SingleToUInt32Bits(Quat.Z);
    public uint QwBits => BitConverter.SingleToUInt32Bits(Quat.W);

    public ChainPlan(string tag, int run, int link, Vector3 pos, Quaternion rootQuat, uint be4, uint bf0, uint c20, BarrelKey parentKey,
        string parentLabel, long parentBlastFrame, long parentBlastTs, long planFrame, string be4Note)
    {
        Tag = tag; Run = run; Link = link; Pos = pos;
        RootQuat = rootQuat;
        Quat = ChainRules.YawOnly(rootQuat);
        RootYawNorm = ChainRules.YawNorm(rootQuat);
        BE4 = be4; BF0 = bf0; C20 = c20; C08 = 2;
        ParentKey = parentKey; ParentLabel = parentLabel; ParentBlastFrame = parentBlastFrame; ParentBlastTs = parentBlastTs;
        PlanFrame = planFrame; Be4Note = be4Note;
        Problem = Validate(Pos, Quat, RootYawNorm, BE4, BF0, C20, C08, 0f, 0);
    }

    /// <summary>Finite values, |q| = 1 (1e-3), yaw norm >= 0.9, C20 a hunter slot 0..3 and BE4 one of that slot's two values
    /// (ChainRules.SlotPairProblem), BF0 0..15, dy 0, C08 2, offset 0.</summary>
    public static string? Validate(Vector3 pos, Quaternion q, float rootYawNorm, uint be4, uint bf0, uint c20, uint c08, float dy, int offset)
    {
        if (!ChainRules.IsFinite(pos) || pos.Length() > 1e6f)
            return $"position {ChainRules.V(pos)} is not finite or too large";
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
            return "the quat is not finite";
        var len = q.Length();
        if (Math.Abs(len - 1f) > 1e-3f)
            return $"the quat is not a unit quat (|q| {len:0.0000})";
        if (!(rootYawNorm >= ChainRules.MinYawNorm))
            return $"the root's yaw part norm {rootYawNorm:0.000} is under {ChainRules.MinYawNorm} (tilt over 52 deg)";
        if (ChainRules.SlotPairProblem(be4, c20) is { } sp)
            return sp;
        if (bf0 > ChainRules.MaxBf0)
            return $"BF0 0x{bf0:X} is not 0..{ChainRules.MaxBf0}";
        if (dy != 0f)
            return $"dy {dy:0.0} is not 0";
        if (c08 != 2)
            return $"C08 0x{c08:X} is not 2";
        if (offset != 0)
            return $"offset {offset} is not 0";
        return null;
    }
}

/// <summary>What ended a run (for the RUN end line; Plugin.cs adds HitJudge counts and frame times).</summary>
public sealed class EndedRun
{
    public int No;
    public string Reason = "";
    public bool DropAll;               // a "stop and drop all pointers" stop: no tail
    public int Links;
    public int Blasts;
    public long StartTs;
    public long LastBlastTs;
    public int PeakLive;
    public int SpacingMin = int.MaxValue;
    public long SpacingSum;
    public int SpacingN;
    public long EndFrame;
    // the run's wait W, how many links waited for room under the live cap, and the blast-to-blast gaps in ms
    public double WaitMs;
    public int CapWaitLinks;
    public double BlastGapMinMs = double.MaxValue;
    public double BlastGapSumMs;
    public int BlastGapN;
    // the run's children (k >= 2 blasts) set off by the cause site 0x12DB202, which no longer end the run
    public int Children202;
    // links that waited for the stand cap (StreamRules.MaxStanding)
    public int StandWaitLinks;
    // stream (arrival schedule): the longest blast-to-blast gap, and the RUN-end summary (blasts, how many blew in flight, the
    // longest gap); null outside the stream
    public double BlastGapMaxMs;
    public int InFlightBlasts;
    public string? StreamSummary;
    // why the launching stopped (the miss stop, the backstop, the quiet rule, a gate, ...); null outside the stream
    public string? StreamStopWhy;
}

public sealed class RootResult
{
    public bool Accepted;
    public int Run;
    public BlastRead? Root;
    public string? Overlap;
}

public sealed class LinkDecision
{
    public bool Go;
    public bool Wait;                  // no gate failed, but the wait W, the floor or the live cap is not met yet (the run stays LinkDue)
    public string? WaitText;
    public string? EndGate;            // "L7" etc.
    public string? EndText;            // "L7: crash guard 300 links"
    public List<string> Also = new();
    public OffClass Off;
    public string? OffReason;
    public ChainPlan Plan;
    public string Line = "";
    public int Live;
}

/// <summary>Pure rules shared by ChainLoop, HitJudge and Plugin.cs (copied from the ChainCore where noted).</summary>
public static class ChainRules
{
    public const float MinYawNorm = 0.9f;
    public const uint Bit928Summon = 0x400000;
    // the largest +0xBF0 passed to create as a2. +0xBF0 is a floor / region index (the play-test log: a game barrel with 2; the
    // game's own gimmick-from-gimmick creates pass their +0xBF0 unchecked); 0..15 are accepted, more refuses that root only (R11)
    public const uint MaxBf0 = 15;
    public const long SiteChain = 0x12DB0DC;
    public const long SiteSlinger = 0x12DB19F;
    public const long SiteWeapon = 0x12DB262;
    /// <summary>
    /// the cause site seen in the game test as "other 0x12DB202" (12 BLASTs: 5 roots, 7 children; source unknown, not
    /// the parent's explosion, not the player's weapon, also with no monster within the band of 2500 u). It stays BlastCause.Other (the BLAST text
    /// stays "other 0x12DB202"), but a child set off by it no longer ends the run (IsAllowedChildCause).
    /// </summary>
    public const long Site202 = 0x12DB202;

    public static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    public static string V(Vector3 v) => $"({v.X:0.0}, {v.Y:0.0}, {v.Z:0.0})";

    /// <summary>Tilt of a quat: acos(1 - 2(qx^2 + qz^2)) in degrees, after normalizing (CC TiltDeg).</summary>
    public static double TiltDeg(Quaternion q)
    {
        var len = q.Length();
        if (!(len > 0) || !float.IsFinite(len)) return double.NaN;
        double x = q.X / len, z = q.Z / len;
        var c = Math.Clamp(1.0 - 2.0 * (x * x + z * z), -1.0, 1.0);
        return Math.Acos(c) * 180.0 / Math.PI;
    }

    /// <summary>Yaw of the yaw part: 2 atan2(qy, qw) in degrees, in (-180, 180] (CC YawDeg).</summary>
    public static double YawDeg(Quaternion q)
    {
        var y = 2.0 * Math.Atan2(q.Y, q.W) * 180.0 / Math.PI;
        while (y > 180) y -= 360;
        while (y <= -180) y += 360;
        return y;
    }

    /// <summary>sqrt(qy^2 + qw^2) (>= 0.9 means a tilt of about 52 deg or less).</summary>
    public static float YawNorm(Quaternion q) => MathF.Sqrt(q.Y * q.Y + q.W * q.W);

    /// <summary>normalize(0, qy, 0, qw). NaN when the yaw part is zero.</summary>
    public static Quaternion YawOnly(Quaternion q)
    {
        var n = YawNorm(q);
        if (!(n > 0) || !float.IsFinite(n)) return new Quaternion(float.NaN, float.NaN, float.NaN, float.NaN);
        return new Quaternion(0f, q.Y / n, 0f, q.W / n);
    }

    // A placed Mega Barrel Bomb holds its hunter's slot in +0xC20 (0..3; seen: 0 alone, 1 as the second hunter of a multiplayer
    // quest) and one of that slot's two ID table values in +0xBE4: 0xD8 + 2 * slot or the next one (slot 0: 0xD8 / 0xD9, slot 1:
    // 0xDA / 0xDB). Own barrels take the root's slot and alternate between its two values.
    public const uint MaxSlot = 3;
    public const uint FirstBe4 = 0xD8;
    public const uint LastBe4 = FirstBe4 + 2 * MaxSlot + 1;   // 0xDF

    /// <summary>Null when c20 is a slot 0..MaxSlot and be4 is one of that slot's two values; else why not.</summary>
    public static string? SlotPairProblem(uint be4, uint c20)
    {
        if (c20 > MaxSlot) return $"+0xC20 is {unchecked((int)c20)}, not a hunter slot 0..{MaxSlot}";
        var lo = FirstBe4 + 2 * c20;
        if (be4 != lo && be4 != lo + 1) return $"+0xBE4 is 0x{be4:X}, not 0x{lo:X} or 0x{lo + 1:X} (slot {c20})";
        return null;
    }

    /// <summary>The other value of the same slot (0xD8 &lt;-&gt; 0xD9, 0xDA &lt;-&gt; 0xDB, ...); anything else is returned unchanged
    /// (and then fails validation).</summary>
    public static uint OppositeBe4(uint be4) => be4 is >= FirstBe4 and <= LastBe4 ? be4 ^ 1u : be4;


    /// <summary>The parent value checks (CC ValueProblem). Null when fine. +0xBF0 may be 0..MaxBf0; checkBf0 false leaves it out (R8: R11 refuses it on its own).</summary>
    public static string? ValueProblem(Vector3 pos, Quaternion q, uint be4, uint bf0, uint c20, uint c08, uint f928, bool checkBf0 = true)
    {
        if (!IsFinite(pos) || pos.Length() > 1e6f) return $"position {V(pos)} is not finite or is too large";
        var n2 = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
        if (!float.IsFinite(n2) || Math.Abs(n2 - 1f) > 0.02f) return $"the rotation is not a unit quaternion (norm^2 {n2:0.000})";
        if (SlotPairProblem(be4, c20) is { } sp) return sp;
        if (c08 != 2) return $"+0xC08 is 0x{c08:X}, not 2";
        if ((f928 & Bit928Summon) == 0) return $"+0x928 (0x{f928:X}) does not have 0x400000";
        if (checkBf0 && bf0 > MaxBf0) return $"+0xBF0 is 0x{bf0:X}, not 0..{MaxBf0} (it is passed to create as a2)";
        var yn = YawNorm(q);
        if (!(yn >= MinYawNorm)) return $"the rotation has a tilt over 52 deg (yaw part norm {yn:0.000})";
        return null;
    }

    public static BlastCause CauseOfSite(long rva) => rva switch
    {
        SiteChain => BlastCause.Chain,
        SiteSlinger => BlastCause.Slinger,
        SiteWeapon => BlastCause.Weapon,
        _ => BlastCause.Other,
    };

    public static string CauseText(BlastCause c, long site) => c switch
    {
        BlastCause.Chain => "0DC",
        BlastCause.Slinger => "19F",
        BlastCause.Weapon => "262",
        BlastCause.Other => $"other 0x{site:X}",
        _ => "unknown",
    };

    /// <summary>
    /// the causes a run's child (k >= 2) may be set off by without ending the run at L4: 0DC (another barrel's blast), 19F
    /// (Slinger), 262 (weapon), -, and the other site 0x12DB202. Any other
    /// site and Unknown (no scan, no L8) still end the run.
    /// </summary>
    public static bool IsAllowedChildCause(BlastCause c, long site) =>
        c is BlastCause.Chain or BlastCause.Slinger or BlastCause.Weapon || (c == BlastCause.Other && site == Site202);

    /// <summary>a child set off by the site 0x12DB202 (counted per run for the RUN line).</summary>
    public static bool Is202(BlastCause c, long site) => c == BlastCause.Other && site == Site202;

    /// <summary>
    /// The BE4 rule: child = opposite of the parent's BE4; if a Standing or MaybeLive entry holds it,
    /// the parent's own value is used; if both are held, or any fresh read failed, null with the reason.
    /// </summary>
    public static uint? ChooseBe4(uint parentBe4, IReadOnlyList<(string Label, uint? Be4)> standing, out string note, out string? problem)
    {
        problem = null;
        var opposite = OppositeBe4(parentBe4);
        var unreadable = standing.Where(s => s.Be4 is null).Select(s => s.Label).ToList();
        if (unreadable.Count > 0)
        {
            note = "";
            problem = $"BE4 unreadable ({string.Join(", ", unreadable.Take(4))})";
            return null;
        }
        var heldOpp = standing.Where(s => s.Be4 == opposite).Select(s => s.Label).ToList();
        if (heldOpp.Count == 0)
        {
            note = $"(opposite of the parent 0x{parentBe4:X})";
            return opposite;
        }
        var heldSame = standing.Where(s => s.Be4 == parentBe4).Select(s => s.Label).ToList();
        if (heldSame.Count == 0)
        {
            note = $"(copy of the parent 0x{parentBe4:X} (blown); 0x{opposite:X} is held by standing {string.Join(", ", heldOpp.Take(3))})";
            return parentBe4;
        }
        note = "";
        problem = $"BE4 both values standing (0x{opposite:X}: {string.Join(", ", heldOpp.Take(3))}; 0x{parentBe4:X}: {string.Join(", ", heldSame.Take(3))})";
        return null;
    }

    /// <summary>
    /// The one blast recognised as test data rather than a fault (a static rule, so Plugin.StepBlasts can
    /// apply it to every tracked own barrel whether or not its run is still active, and ChainLoop.OnMemberBlast uses the same tests).
    /// An own barrel's blast read in its own create frame (+0), before the game's +1 setup, after our 12 writes ended (blastTs strictly
    /// later than writesEndTs; a blast before that, or a barrel whose writes did not finish cleanly, which Plugin passes as
    /// long.MaxValue, is not this case), with nothing else wrong: all values readable, on the OnUpdate thread, cause 0DC/19F/262,
    /// owner main, the parent value checks pass (pos, quat, C20, C08, BE4, 928, BF0) and the blast is within 5 u of the planned spot.
    /// Only st and health may differ from a set-up barrel. Returns the values seen, or null.
    /// </summary>
    public static string? PreSetupText(BlastRead b, Vector3 spot, long createTs, long writesEndTs, long ticksPerSecond)
    {
        if (!b.IsOwn || b.Frame != b.Key.CreateFrame || b.SetupAtBlastOk || !b.AllReadable || !b.OnUpdateThread)
            return null;
        if (!(b.Ts > writesEndTs))
            return null;
        if (b.Cause is not (BlastCause.Chain or BlastCause.Slinger or BlastCause.Weapon) || b.Owner != OwnerKind.Main)
            return null;
        if (ValueProblem(b.Pos, b.Quat, b.BE4, b.BF0, b.C20, b.C08, b.F928) is not null)
            return null;
        var drift = Vector3.Distance(b.Pos, spot);
        if (!(drift <= ChainLoop.SpotDriftMax))
            return null;
        double Ms(long ticks) => ticksPerSecond > 0 ? ticks * 1000.0 / ticksPerSecond : double.NaN;
        return $"st {b.St} hp {b.Health:0.0} frames since create {b.Frame - b.Key.CreateFrame} ({Ms(b.Ts - createTs):0.0} ms after the create call, " +
               $"{Ms(b.Ts - writesEndTs):0.0} ms after our writes ended) cause {b.CauseText} owner main drift {drift:0.0}u BE4 0x{b.BE4:X} " +
               $"C08 0x{b.C08:X} C20 {unchecked((int)b.C20)} 928 0x{b.F928:X}";
    }

    /// <summary>
    /// the timing of a delayed create, checked again right before the call (Plugin.CallTimeProblem; it replaces the 
    /// "parent's blast frame + 1, 0-100 ms" check). The call must be in the frame the plan was made (GO), after the parent's blast
    /// frame + 1, at least the run's wait W and at most ParentMaxAgeMs after the parent's blast read, and at least FloorMs and
    /// MinFramesBetweenCreates after the last own create (framesSinceLastCreate -1 and msSinceLastCreate NaN = none yet). Null when fine.
    /// </summary>
    public static string? CreateTimingProblem(long frame, long planFrame, long parentBlastFrame, double msSinceParent, double waitMs,
        long framesSinceLastCreate, double msSinceLastCreate, bool parentFree = false)
    {
        if (frame != planFrame)
            return $"frame {frame} is not the frame of the plan ({planFrame})";
        if (frame < parentBlastFrame + 1)
            return $"frame {frame} is before the parent's blast frame + 1 ({parentBlastFrame + 1})";
        if (!(msSinceParent >= waitMs))
            return $"{msSinceParent:0.0} ms after the parent's blast read, under the wait {waitMs:0} ms";
        // stream (S2 on, parentFree): no age bound from the root's blast (the stream's own bound is the quiet rule in EvaluateLink)
        if (!parentFree && !(msSinceParent <= ChainLoop.ParentMaxAgeMs))
            return $"{msSinceParent:0.0} ms after the parent's blast read, over the bound {ChainLoop.ParentMaxAgeMs:0} ms";
        if (framesSinceLastCreate >= 0 && framesSinceLastCreate < ChainLoop.MinFramesBetweenCreates)
            return $"{framesSinceLastCreate} frames since the last create (floor {ChainLoop.MinFramesBetweenCreates})";
        if (!double.IsNaN(msSinceLastCreate) && !(msSinceLastCreate >= ChainLoop.FloorMs))
            return $"{msSinceLastCreate:0.0} ms since the last create (floor {ChainLoop.FloorMs:0} ms)";
        return null;
    }
}

/// <summary>The toggle, the chain-off reasons and the run state machine. OnUpdate thread only.</summary>
public sealed class ChainLoop
{
    // ---- F: limits (all const) ----
    public const double LinkMaxMs = 100;                 // L3: the first evaluation, at the parent's blast frame + 1
    // the wait W after the parent's blast read is fixed at 70 ms for every run (35, 70 and 105 ms were tried in play).
    // The list shape (WaitListMs, WaitForRun) is kept so the code paths stay the same.
    // What the play test showed: only link 1 waits for the root's late
    // explosion (child 1 set off by 0DC 150-154 ms after the root's blast). From link 2 on, 326 of 327 children blew 1 frame after
    // their create, set off by an OLDER barrel whose explosion is still active: a barrel's explosion sets off barrels from about
    // 150 ms to at least about 272 ms after its BLAST line. So the blast-to-blast gap is about W + 14..24 ms, not the ~140-150 ms the
    // notes expected: at W 70 the mean gap was ~90 ms (~11 blasts a second) and the peak live 7; at W 35 / 105 it was 59 / 119 ms
    // with peak live 11 / 5. With the game freeing a blown barrel ~0.53 s after its blast, live + 1 ~ 530 / 90 + 1 ~ 7 at W 70, under
    // the cap of 12; the cap wait (live + 1 > 12) stays as the guard it was. In-run fps at W 70 stayed around 100 for the longest run
    // (115 blasts, 10.4 s).
    private static readonly double[] DefaultWaits = { 70 };
    public static IReadOnlyList<double> WaitListMs => DefaultWaits;
    public const double FloorMs = 35;                    // safety floor between own creates (a WAIT, never an END)
    public const int MinFramesBetweenCreates = 2;        // safety floor in frames (was 5 frames and an END  L7)
    public const double ParentMaxAgeMs = 400;            // bound of every wait: the create must come within 400 ms of the parent's blast read
    public const int MaxLinksPerRun = 300;               // L7 crash guard (DoCreate repeats it)
    public const int MaxOwnCreatesPerStart = 3000;       // L7 crash guard (OFF forStart); DoCreate repeats it
    public const int MaxLive = 12;                       // L8: live + 1 <= 12
    public const int MaxLivePairs = 24;                  // L8 with pairs (two members per slot; LiveCap)
    public const double ChildWindowMs = 1000;
    public const float SpotDriftMax = 5f;                // L4
    public const double OverlapMs = 800;                 // (= HitJudge W)
    public const int MaxRootLinesPerQuest = 200;         // cap of ROOT refused lines

    // L5 (alone only) and L6 (the player's distance from the spot) are gone; the other gates keep their names and order
    private static readonly string[] GateOrder = { "L1", "L2", "L12", "L3", "L4", "L7", "L8", "L9", "L10", "L11", "L13" };

    private readonly Action<string, string> _log;
    private readonly long _tps;

    private readonly double[] _waits;

    /// <summary>
    /// waitListMs: null (Plugin.cs, always) = WaitListMs. The offline tests pass { 0 } to keep the older timing (create at the
    /// parent's blast frame + 1) in their older checks; a list that is empty or has a value outside 0..ParentMaxAgeMs is ignored.
    /// </summary>
    public ChainLoop(Action<string, string> log, long ticksPerSecond, double[]? waitListMs = null, bool arcProbe = false, bool volleyProbe = false,
        bool stream = false)
    {
        _log = log;
        _tps = ticksPerSecond;
        _waits = waitListMs is { Length: > 0 } wl && wl.All(w => w >= 0 && w <= ParentMaxAgeMs) ? (double[])wl.Clone() : DefaultWaits;
        Stream = stream;
        VolleyProbe = volleyProbe || stream;   // the stream is the volley's path (launch from the root, then watch) with its own rules
        ArcProbe = arcProbe && !VolleyProbe;   // one probe at a time (the volley wins)
    }

    // ---- stream ----
    /// <summary>the stream (production). Plugin passes true; it implies VolleyProbe (the shared launch-and-watch path).</summary>
    public bool Stream { get; }
    /// <summary>whether a member in flight is sped up after a near blast.</summary>
    public bool RetimeInFlight { get; set; } = StreamRules.RetimeInFlight;
    /// <summary>whether the links not launched yet are re-planned after a near blast.</summary>
    public bool ReplanPending { get; set; } = StreamRules.ReplanPending;
    /// <summary>whether an early stray pauses the launching.</summary>
    public bool EarlyPause { get; set; } = StreamRules.EarlyPause;
    /// <summary>whether the stop rule is also armed from the root's blast once a member is past its planned arrival (StreamRules.StopFromRoot).</summary>
    public bool StopFromRoot { get; set; } = StreamRules.StopFromRoot;
    /// <summary>whether the links not launched yet follow the actual blasts (StreamRules.Reanchor; on; the offline tests turn it off for their older checks).
    /// off by default with pairs (StreamRules.Reanchor and not StreamRules.Pairs; the reason at StreamRules.Reanchor).</summary>
    public bool Reanchor { get; set; } = StreamRules.Reanchor && !StreamRules.Pairs;
    /// <summary>pairs (StreamRules.Pairs; on; the offline tests turn it off for their older checks). Only with the stream.</summary>
    public bool Pairs { get; set; } = StreamRules.Pairs;
    private bool PairsOn => Stream && Pairs;
    /// <summary>the live cap in force (MaxLivePairs with pairs, else MaxLive); Plugin's last check before the call uses it too.</summary>
    public int LiveCap => PairsOn ? MaxLivePairs : MaxLive;
    /// <summary>whether the spot follows the nearest live large monster (StreamRules.Homing; on).</summary>
    public bool Homing { get; set; } = StreamRules.Homing;
    // ---- all five act with pairs only (the stream in use); the pairs-off stream of the older offline checks keeps its caps and
    //      roots; the offline tests turn them off one by one for their older pairs checks ----
    /// <summary>no count cap with the pairs stream (StreamRules.Uncapped): VolleyN = StreamRules.Unbounded, no L7 300, no create cap.</summary>
    public bool Uncapped { get; set; } = StreamRules.Uncapped;
    private bool UncappedOn => PairsOn && Uncapped;
    private bool LeftoverOn => PairsOn && LeftoverRoots;
    /// <summary>whether the count caps (300 links per run, 3000 own creates per start) apply: only without the stream's no-count-cap.</summary>
    public bool CountCaps => !UncappedOn;
    /// <summary>the refill of a member the game removed at its +1 setup (StreamRules.Refill; with pairs).</summary>
    public bool Refill { get; set; } = StreamRules.Refill;
    /// <summary>the re-throw of a member standing unblown (StreamRules.Rethrow; with pairs).</summary>
    public bool Rethrow { get; set; } = StreamRules.Rethrow;
    /// <summary>an own leftover blown with no run active is a root (StreamRules.LeftoverRoots; with the stream).</summary>
    public bool LeftoverRoots { get; set; } = StreamRules.LeftoverRoots;
    /// <summary>the spot rule (StreamRules.SpotStop; with pairs).</summary>
    public bool SpotStop { get; set; } = StreamRules.SpotStop;
    private readonly List<RefillPlan> _refills = new();   // pending replacements (at most MaxRefillQueue)
    private RefillPlan? _goRefill;                        // the replacement that just went (GO), for OnCreateResult
    private readonly List<RethrowRequest> _rethrows = new();   // asked of Plugin since the last TakeRethrows
    private readonly Folded _ev = new();                  // the member records folded away in this run
    private long _watchStartTs;                           // when the watching began (the 60-s backstop counts from it)
    private double _gapLastMs, _gapPrevMs, _gapMaxBeforeLast;   // the longest gap between blasts, kept as they come
    /// <summary>replacements made in the active run.</summary>
    public int Refills { get; private set; }
    /// <summary>replacements skipped (no 0.30-s flight could make the slot's plan, or the queue was full).</summary>
    public int RefillSkips { get; private set; }
    /// <summary>re-throws Plugin started in the active run, and of those how many blew afterwards.</summary>
    public int Rethrows { get; private set; }
    public int RethrowBlown { get; private set; }
    /// <summary>re-throws asked but not started (Plugin's checks).</summary>
    public int RethrowDropped { get; private set; }
    /// <summary>own leftovers of earlier runs blown during the active stream run (counted as its flame, not roots).</summary>
    public int LeftoverFlame { get; private set; }
    /// <summary>whether the active run's root is an own leftover.</summary>
    public bool RootIsLeftover { get; private set; }
    /// <summary>whether the active run's root was shot with the slinger (ShotRoot).</summary>
    public bool RootIsShot { get; private set; }
    /// <summary>member records folded away in the active run (TrimMembers). For tests.</summary>
    public int FoldedMembers => _ev.Made;
    /// <summary>the member records kept now, the run's blast positions kept now, the bans kept now. For tests (the bounds).</summary>
    public (int Records, int Dict, int Members, int Blasts, int Bans, int Refills, int Standing) RecordCounts =>
        (_streamOrder.Count, _streamMembers.Count, _members.Count, _runBlasts.Count, _bans.Count, _refills.Count, _volleyStanding.Count);
    /// <summary>The stream's barrels removed by the game at their +1 setup (StreamRules.RemovedAtSetup): not flown, not standing.</summary>
    public int StreamRemoved { get; private set; }
    private long _streamLastBlastTs;   // the last blast of the run (the root, then any member): the 1.2-s quiet rule counts from it
    /// <summary>The Stopwatch time of the run's last blast (the root or a member); the quiet rule counts from it.</summary>
    public long StreamLastBlastTs => _streamLastBlastTs;
    private string Mode => Stream ? "stream" : "volley probe";
    private string Kind => Stream ? "STREAM" : "VOLLEY";

    /// <summary>stream (arrival schedule): one made member of the active run, for the per-member log and the RUN-end summary.</summary>
    private sealed class StreamMember
    {
        public string Name = "";
        public string Label = "";
        public double ArriveMs = double.NaN;    // planned arrival after the root's blast
        public double LaunchMs = double.NaN;    // its create after the root's blast
        public double FlightS = double.NaN;
        public MemberPhase Phase = MemberPhase.Planned;
        public double ArrivedMs = double.NaN;   // when Plugin reported its arrival (after the root's blast)
        public double BlastMs = double.NaN;     // its blast read after the root's blast
        public string Outcome = "";             // "" while it stands
        public bool Lost;                       // lost before its blast (removed at setup, stopped before arriving, gone)
        public BarrelKey Key;                   // for the retime request
        public double DirDeg = double.NaN;      // its start bearing (the bearing ban when the game removes it at its +1 setup)
        public float Distance = float.NaN;      // its start distance from the spot
        public float BlastU = float.NaN;        // its blast's distance from the spot (the member line)
        public double RetimedFromMs = double.NaN;   // its planned arrival before it was sped up (NaN: not sped up)
        public double PullMs;                   // planned this much earlier than its plain plan (0: not re-anchored)
        public double PlainMs = double.NaN;     // the plain plan it had without any re-anchor (the plain step after the plain plan of the member it follows)
        public float HomeShiftU;                // its endpoint's largest homing shift (Plugin, OnMemberHomeShift)
        public string Role = "";                // "RELAY" / "SPREAD" with pairs, "" without
        public int Slot;                        // its arrival slot (pairs), 0 without
        public double EndDeg = double.NaN;      // its end bearing (where it lands, 150 u from the spot)
        public double AnchorDeg = double.NaN;   // a relay's anchor (the bearing it turned RelayStepDeg from; NaN for slot 1 and spreads)
        public bool SweepMoved;                 // a relay whose sweep was changed for a ban (the same end bearing)
        public Vector3 Landing = new(float.NaN, float.NaN, float.NaN);   // where it landed (the homing spot at its arrival + 150 u at EndDeg)
        public bool AnchorFromSpread;           // a relay anchored on the previous slot's spread (that slot's relay was lost; the PAIRS line)
        public int Link;                        // its link number k (a replacement: the removed member's)
        public bool Refill;                     // the replacement of a member the game removed at its +1 setup (its slot and role)
        public int RefillTry;                   // 0 for a regular member, 1..MaxRefillTries for a replacement
        public int Rethrows;                    // how often it was lifted and flown again
        public bool Rethrowing;                 // asked of Plugin or in its re-throw flight (until it arrives, blows or stops)
        public double RethrowArriveMs = double.NaN;   // the arrival of its latest re-throw (ArriveMs stays its slot's plan)
        // its FIRST arrival (ArrivedMs is the latest, after a re-throw). The slot, early and member rules judge
        // a re-thrown member as arrived since its first arrival (StoodSinceFirst), so the re-throw never blinds them
        public double FirstArrivedMs = double.NaN;
        public double RethrowRetryMs = double.NaN;    // after a transient hold, not asked again before this
        public int RethrowHolds;                      // transient holds (busy, flight hold, wind-down); only the first is logged

        /// <summary>launched and still on its way to the spot: made (before its +1 setup) or flying, not blown, not lost.
        /// not while re-thrown (an extra, its planned arrival is its old slot's).</summary>
        public bool OnWay => Phase is MemberPhase.Planned or MemberPhase.Flying && Outcome.Length == 0 && !Lost && !Rethrowing;

        /// <summary>
        /// stands unblown since its first arrival: arrived, or re-thrown after it (asked, flying again or back).
        /// The slot, early and member rules judge with this and FirstArrivedMs, as an arrived member is judged.
        /// </summary>
        public bool StoodSinceFirst => Outcome.Length == 0 && double.IsFinite(FirstArrivedMs) && (Phase == MemberPhase.Arrived || Rethrowing || Rethrows > 0);

        /// <summary>settled (blown, gone or removed): its record may be folded into the run's totals (TrimMembers).</summary>
        public bool Settled => Outcome.Length > 0;
    }

    /// <summary>a pending replacement of a member the game removed at its +1 setup.</summary>
    private sealed record RefillPlan(int K, int Slot, string Role, double ArriveMs, double PlainMs, double EndDeg, int Try, string Of);

    /// <summary>
    /// the totals of the member records folded away (TrimMembers), for the run's summaries: made, blown, blown in flight /
    /// on arrival, lost before their blast; with pairs the slot counts of StatsOf.
    /// </summary>
    private sealed class Folded
    {
        public int Made, Blasts, InFlight, OnArrival;
        public PairStats Pairs = new();
        public void Clear()
        {
            Made = Blasts = InFlight = OnArrival = 0;
            Pairs = new PairStats();
        }
    }

    /// <summary>the PAIRS line's counts over a set of member records (whole slots), added up over the folded ones.</summary>
    private sealed class PairStats
    {
        public int Slots, Single, Both, One, None, Lost, TurnsOther, SweepMoved, FromSpread;
        public double MinGap = double.PositiveInfinity;
        public void Add(PairStats o)
        {
            Slots += o.Slots; Single += o.Single; Both += o.Both; One += o.One; None += o.None; Lost += o.Lost;
            TurnsOther += o.TurnsOther; SweepMoved += o.SweepMoved; FromSpread += o.FromSpread;
            MinGap = Math.Min(MinGap, o.MinGap);
        }
    }

    // ---- the re-plan after near blasts, the early-stray pause and the bearing ban ----
    private double _lastNearMs = double.NaN;   // the latest member near blast of the run (ms after the root's blast), NaN before one
    private double _firstArrivalMs = double.NaN;   // the run's first member arrival (ms after the root's blast), NaN before one (arms the stop rule)
    private long _pauseUntilTs = long.MinValue;   // the early-stray pause: no launch before this Stopwatch time
    private readonly List<double> _bans = new();   // banned start bearings of the run (members removed at their +1 setup)
    // the blasts of the run with a readable position (the root, then each member blast; ms after the root's blast),
    // for the member rule (StreamRules.MemberStandStop). At most one per member (MaxLinksPerRun) plus the root
    private readonly List<(double Ms, Vector3 Pos)> _runBlasts = new();
    private readonly List<RetimeRequest> _retimes = new();   // speed-ups asked of Plugin (TakeRetimes)
    /// <summary>member near blasts of the active run (StreamRules.NearBlast).</summary>
    public int NearBlasts { get; private set; }
    /// <summary>members of the active run sped up after a near blast (asked of Plugin).</summary>
    public int Retimes { get; private set; }
    /// <summary>links of the active run planned earlier than the plain schedule after a near blast.</summary>
    public int Replans { get; private set; }
    /// <summary>early-stray pauses of the active run.</summary>
    public int Pauses { get; private set; }
    /// <summary>early strays of the active run (counted with the pause on or off).</summary>
    public int EarlyStrays { get; private set; }
    private bool _unreadableBlastLogged;   // a member blast read not all readable was logged in this run (once per run)
    /// <summary>the banned bearings of the active run (degrees). For tests and the log.</summary>
    public IReadOnlyList<double> Bans => _bans;
    /// <summary>the latest member near blast of the active run (ms after the root's blast), NaN before one.</summary>
    public double LastNearMs => _lastNearMs;
    /// <summary>the first member arrival of the active run (ms after the root's blast), NaN before one (arms the stop rule).</summary>
    public double FirstArrivalMs => _firstArrivalMs;

    // ---- the re-anchor and homing ----
    private double _anchorMs = double.NaN;   // the latest chain blast within ReanchorNearU of the spot (ms after the root's blast), NaN before one
    private double _anchorPullMs;      // its pull (StreamRules.AnchorPullMs), 0 before one
    private string _anchorName = "";   // its member
    private double _goPlainMs = double.NaN;   // the plain plan of the link that just went (for its member record)
    /// <summary>the active run's anchor (ms after the root's blast; NaN before one).</summary>
    public double AnchorMs => _anchorMs;
    /// <summary>the active run's anchor pull (ms): the links not launched yet are wanted this much earlier than plain.</summary>
    public double AnchorPullMs => _anchorPullMs;
    /// <summary>member blasts of the active run that counted as an anchor (chain, within ReanchorNearU, in flight or later).</summary>
    public int AnchorBlasts { get; private set; }
    /// <summary>member blasts of the active run within ReanchorNearU that did not count for their cause (not 0DC).</summary>
    public int AnchorOtherCause { get; private set; }
    /// <summary>links of the active run planned earlier than their plain plan by the re-anchor.</summary>
    public int Reanchored { get; private set; }
    /// <summary>the largest pull of one link of the active run (plain plan - re-anchored plan, ms).</summary>
    public double MaxPullMs { get; private set; }
    /// <summary>the largest member lead over its plain plan seen in the active run (plain plan - blast, ms; early strays not counted).</summary>
    public double MaxObservedLeadMs { get; private set; }
    /// <summary>the largest lead over its plain plan of a member blast that counted as an anchor.</summary>
    public double MaxCountedLeadMs { get; private set; }
    /// <summary>links of the active run launched without the pull the anchor wanted: the caps had no room for one more.</summary>
    public int PullNoRoom { get; private set; }
    /// <summary>links of the active run whose plan earlier than plain was moved later to keep a 0.6-s flight.</summary>
    public int PullFloored { get; private set; }
    /// <summary>the active run's 700-ms stop came from the in-flight arming (StopFromFlight).</summary>
    public bool StopArmedInFlight { get; private set; }
    /// <summary>whether the 700-ms stop rule is also armed from a near in-flight blast (StreamRules.StopFromFlight; the offline tests switch it).</summary>
    public bool StopFromFlight { get; set; } = StreamRules.StopFromFlight;

    /// <summary>the spot the members converge on (the root's spot moved by homing; Spot itself stays the root's).</summary>
    public Vector3 HomeSpot { get; private set; }
    private long _homeLastTs;          // the time of the last homing step (0 before one in this run)
    private bool _homeFrozen;          // a member was removed at its +1 setup after the spot moved: no more homing in this run (only with StreamRules.FreezeHomingOnRemoval)
    private readonly int[] _homeWhy = new int[Enum.GetValues<HomingWhy>().Length];   // frames per HomingWhy in this run
    /// <summary>frames of the active run with a homing step (any outcome).</summary>
    public int HomingFrames { get; private set; }
    /// <summary>the path length the spot moved in the active run (u).</summary>
    public float HomingMovedU { get; private set; }
    /// <summary>the largest horizontal offset of the spot from the root's spot in the active run (u).</summary>
    public float HomingMaxOffsetU { get; private set; }
    /// <summary>members of the active run whose endpoint was shifted by homing (1 u or more).</summary>
    public int HomingShifted { get; private set; }
    /// <summary>the largest endpoint shift of a member of the active run (u).</summary>
    public float HomingMaxShiftU { get; private set; }
    /// <summary>frames of the active run per HomingWhy (for tests and the HOMING line).</summary>
    public int HomingFramesWhy(HomingWhy w) => _homeWhy[(int)w];
    /// <summary>whether homing stopped for the active run (a member removed at its +1 setup after the spot moved).</summary>
    public bool HomingFrozen => _homeFrozen;

    /// <summary>
    /// one homing step (Plugin, every OnUpdate of an active stream run that is not busy): monsters are the positions of the
    /// live large monsters read within StreamRules.HomingFreshMs (StreamRules.HomingCandidate). HomeSpot moves toward the nearest
    /// (StreamRules.HomingStep). Nothing happens outside an active stream run, with Homing off (counted Off) or frozen (counted Frozen).
    /// </summary>
    public void StepHoming(long nowTs, IReadOnlyList<Vector3>? monsters)
    {
        if (!Stream || !RunActive)
            return;
        HomingFrames++;
        var dt = _homeLastTs == 0 ? 0 : (nowTs - _homeLastTs) / (double)_tps;
        _homeLastTs = nowTs;
        if (!Homing)
        {
            _homeWhy[(int)HomingWhy.Off]++;
            return;
        }
        if (_homeFrozen)
        {
            _homeWhy[(int)HomingWhy.Frozen]++;
            return;
        }
        var before = HomeSpot;
        // the nearest monster that passes the height and range gates, not the nearest of all (StreamRules.HomingTarget)
        var next = StreamRules.HomingStep(HomeSpot, Spot, StreamRules.HomingTarget(monsters, HomeSpot, Spot), dt, out var why);
        _homeWhy[(int)why]++;
        if (!ChainRules.IsFinite(next))
            return;
        HomeSpot = next;
        HomingMovedU += StreamRules.HorizDist(before, next);
        HomingMaxOffsetU = Math.Max(HomingMaxOffsetU, StreamRules.HorizDist(next, Spot));
    }

    /// <summary>Plugin shifted the endpoint of member key by u (its largest shift so far, horizontal); for the HOMING line.</summary>
    public void OnMemberHomeShift(BarrelKey key, float u)
    {
        if (!Stream || !RunActive || !_streamMembers.TryGetValue(key, out var m) || !float.IsFinite(u) || !(u >= 1f))
            return;
        if (m.HomeShiftU < 1f)
            HomingShifted++;
        m.HomeShiftU = Math.Max(m.HomeShiftU, u);
        HomingMaxShiftU = Math.Max(HomingMaxShiftU, u);
    }

    /// <summary>whether the flights of run may still follow HomeSpot (the run is the active stream run).</summary>
    public bool HomingLive(int run) => Stream && RunActive && run == RunNo;

    // the HOMING and REPLAN lines of a run (at its end)
    private void HomingAndReplanLines()
    {
        if (!Stream)
            return;
        var not = string.Join(", ", Enum.GetValues<HomingWhy>().Where(w => w != HomingWhy.Moved && _homeWhy[(int)w] > 0)
                                        .Select(w => $"{WhyText(w)} {_homeWhy[(int)w]}"));
        Log("HOMING", $"HOMING run {RunNo}: {(Homing ? "on" : "off")}; the spot moved {HomingMovedU:0} u in all, at most {HomingMaxOffsetU:0} u from the root's spot " +
                      $"(bound {StreamRules.HomingMaxOffsetU:0}), now {ChainRules.V(HomeSpot)}; frames homing {_homeWhy[(int)HomingWhy.Moved]} of {HomingFrames}" +
                      $"{(not.Length > 0 ? $", not homing: {not}" : "")}; members whose endpoint shifted {HomingShifted} (largest {HomingMaxShiftU:0} u)" +
                      $"{(_homeFrozen ? "; stopped for the run: a member was removed by the game at its +1 setup after the spot had moved" : "")}");
        Log("REPLAN", $"REPLAN run {RunNo}: re-anchor {(Reanchor ? "on" : "off")}; anchors {AnchorBlasts} (chain blasts within {StreamRules.ReanchorNearU:0} u; " +
                      $"{AnchorOtherCause} other-cause blast{(AnchorOtherCause == 1 ? "" : "s")} there not counted), latest " +
                      $"{(double.IsFinite(_anchorMs) ? $"{_anchorName} at +{_anchorMs:0} ms, pull {_anchorPullMs:0} ms" : "none")} (largest lead over the plain plan of an anchor " +
                      $"{MaxCountedLeadMs:0} ms, of any member blast {MaxObservedLeadMs:0} ms; dead band {StreamRules.ReanchorDeadbandMs:0} ms, pull at most {StreamRules.MaxPullMs:0} ms); " +
                      $"links planned earlier {Reanchored} (largest pull {MaxPullMs:0} ms), no room under the caps {PullNoRoom}, kept to a " +
                      $"{StreamRules.ReanchorMinFlightS:0.0}-s flight {PullFloored}; members in flight are not retimed" +
                      $"{(StopArmedInFlight ? "; the 700-ms stop was armed in flight" : "")}");
    }

    /// <summary>
    /// the PAIRS summary of a run (with pairs): the slots made, how many had both / one / no member blow (a member lost before
    /// its blast is counted apart), the relay turns used (planned RelayStepDeg; the largest from the previous slot's relay) and the
    /// partner gaps (planned SpreadOffsetDeg; the smallest), and which stop rule of the slots ended the launching.
    /// </summary>
    public string? PairsText()
    {
        if (!PairsOn)
            return null;
        // the folded slots' counts plus the ones still kept
        var st = new PairStats();
        st.Add(_ev.Pairs);
        st.Add(StatsOf(_streamOrder));
        var stopText = PairStopRule switch
        {
            "slot" => "; the launching was ended by the cascade-broken slot rule",
            "early" => "; the launching was ended by the early slot rule",
            "member" => "; the launching was ended by the member rule",
            "spot" => "; the launching was ended by the spot rule",
            _ => "",
        };
        return $"PAIRS run {RunNo}: slots {st.Slots} (made with both members {st.Slots - st.Single}, the relay only {st.Single}); both blew {st.Both}, one blew {st.One}, " +
               $"none blew {st.None} (members lost before their blast {st.Lost}); relay turn planned {StreamRules.RelayStepDeg:+0;-0} deg from its anchor " +
               $"(the previous slot's relay; its spread when that relay was lost: {st.FromSpread}; turns other than planned " +
               $"{st.TurnsOther}; relays whose sweep a ban changed {st.SweepMoved}), " +
               $"partner gap planned {StreamRules.SpreadOffsetDeg:0} deg (smallest {(double.IsFinite(st.MinGap) ? $"{st.MinGap:0}" : "n/a")} deg, at least " +
               $"{StreamRules.SpreadMinGapDeg:0}); slot step {StreamRules.SlotStepMs:0} ms; BE4 share at most {MaxBe4Shared} at a link (cap {StreamRules.TrackedCapFor(true)})" +
               $"{(UncappedOn ? $"; refills {Refills} (skipped {RefillSkips}), re-throws {Rethrows} (blew after {RethrowBlown}, not started {RethrowDropped})" : "")}" +
               stopText;
    }

    /// <summary>
    /// the PAIRS counts of the slots in ms (whole slots; a slot's members with a replacement or a re-throw are one slot): both
    /// / one / no member blew, made with the relay only, lost before their blast; the relays' turns other than planned, sweeps a ban
    /// changed, anchors on a spread; the smallest partner gap (the relay and spread not lost, else the first of each role).
    /// </summary>
    private static PairStats StatsOf(IEnumerable<StreamMember> ms)
    {
        var st = new PairStats();
        foreach (var g in ms.Where(m => m.Slot > 0).GroupBy(m => m.Slot))
        {
            st.Slots++;
            var list = g.ToList();
            st.Lost += list.Count(m => m.Lost && !double.IsFinite(m.BlastMs));
            var blew = list.Count(m => double.IsFinite(m.BlastMs));
            if (!list.Any(m => m.Role == "SPREAD"))
                st.Single++;
            if (blew >= 2)
                st.Both++;
            else if (blew == 1)
                st.One++;
            else
                st.None++;
            // a relay's turn is from its anchor (the previous slot's relay, or its spread when that relay was lost)
            foreach (var r in list.Where(m => m.Role == "RELAY" && !m.Refill))
            {
                var t = StreamRules.SignedTurnDeg(r.AnchorDeg, r.EndDeg);
                if (double.IsFinite(t) && Math.Abs(t - StreamRules.RelayStepDeg) > 0.5)
                    st.TurnsOther++;
                if (r.SweepMoved)
                    st.SweepMoved++;
                if (r.AnchorFromSpread)
                    st.FromSpread++;
            }
            var rl = list.FirstOrDefault(m => m.Role == "RELAY" && !m.Lost) ?? list.FirstOrDefault(m => m.Role == "RELAY");
            var sp = list.FirstOrDefault(m => m.Role == "SPREAD" && !m.Lost) ?? list.FirstOrDefault(m => m.Role == "SPREAD");
            if (rl is not null && sp is not null && ArcRules.TurnDeg(rl.EndDeg, sp.EndDeg) is var gap && double.IsFinite(gap))
                st.MinGap = Math.Min(st.MinGap, gap);
        }
        return st;
    }

    /// <summary>
    /// keeps the run's member records bounded. Over MaxMemberRecords, every record older than the newest KeepMemberRecords
    /// whose whole slot is settled (blown, gone or removed; not standing) is folded into _ev and dropped with its keys (_streamMembers,
    /// _members, _memberBlown). A slot with a member still standing, flying or in the newest records is kept, so the rules that look at
    /// the latest slots (the anchors, BrokenSlot, EarlySlot, MemberStood, the spot rule) see what they saw before. O(records) once per
    /// MaxMemberRecords - KeepMemberRecords creates.
    /// </summary>
    private void TrimMembers()
    {
        if (!Stream || _streamOrder.Count <= StreamRules.MaxMemberRecords)
            return;
        var firstKept = _streamOrder.Count - StreamRules.KeepMemberRecords;
        var keepSlots = new HashSet<int>();
        for (var i = 0; i < _streamOrder.Count; i++)
        {
            var m = _streamOrder[i];
            if (m.Slot > 0 && (i >= firstKept || !m.Settled || _volleyStanding.ContainsKey(m.Key)))
                keepSlots.Add(m.Slot);
        }
        var fold = new List<StreamMember>();
        var keep = new List<StreamMember>(_streamOrder.Count);
        for (var i = 0; i < _streamOrder.Count; i++)
        {
            var m = _streamOrder[i];
            var drop = i < firstKept && m.Settled && !_volleyStanding.ContainsKey(m.Key) && (m.Slot == 0 || !keepSlots.Contains(m.Slot));
            (drop ? fold : keep).Add(m);
        }
        if (fold.Count == 0)
            return;
        foreach (var m in fold)
        {
            _ev.Made++;
            if (double.IsFinite(m.BlastMs))
            {
                _ev.Blasts++;
                if (m.Phase == MemberPhase.Flying)
                    _ev.InFlight++;
                else if (m.Phase == MemberPhase.Arrived)
                    _ev.OnArrival++;
            }
            _streamMembers.Remove(m.Key);
            _members.Remove(m.Key);
            _memberBlown.Remove(m.Key);
        }
        _ev.Pairs.Add(StatsOf(fold));
        _streamOrder.Clear();
        _streamOrder.AddRange(keep);
    }

    // the run's blast positions, the last RunBlastWindowMs and at most MaxRunBlasts (every rule looks back at most 550 ms)
    private void AddRunBlast(double ms, Vector3 pos)
    {
        if (!double.IsFinite(ms) || !ChainRules.IsFinite(pos))
            return;
        _runBlasts.Add((ms, pos));
        var latest = _runBlasts.Max(b => b.Ms);
        var old = 0;
        while (old < _runBlasts.Count && (_runBlasts.Count - old > StreamRules.MaxRunBlasts || _runBlasts[old].Ms < latest - StreamRules.RunBlastWindowMs))
            old++;
        if (old > 0)
            _runBlasts.RemoveRange(0, old);
        // the latest blast within SpotReachU of the (homing) spot, kept apart from the 1.5-s window, so the spot
        // rule's L3 text prints the real gap (the decision still reads _runBlasts)
        if (StreamRules.WithinSpotReach(pos, HomeSpot) && !(ms <= _lastSpotReachMs))
            _lastSpotReachMs = ms;
    }

    private double _lastSpotReachMs = double.NaN;   // see AddRunBlast (cleared at the run start)

    /// <summary>the latest kept blast of the run within reach of point (3-D), ms after the root's blast; -infinity when none.</summary>
    private double LatestReachMs(Vector3 point, float reach)
    {
        var latest = double.NegativeInfinity;
        if (!ChainRules.IsFinite(point))
            return latest;
        foreach (var (bms, pos) in _runBlasts)
            if (bms > latest && ChainRules.IsFinite(pos) && Vector3.Distance(pos, point) <= reach)
                latest = bms;
        return latest;
    }

    /// <summary>
    /// the L3 text of a gap with no blast in reach. _runBlasts keeps 1.5 s only, so an infinite gap means "none
    /// in the run" only while the run is younger than the window; else "more than 1500 ms", or the real gap when it was kept apart.
    /// </summary>
    private static string GapText(double sinceMs, double nowMs, double keptLatestMs = double.NaN) =>
        double.IsFinite(sinceMs) ? $"{sinceMs:0} ms"
        : double.IsFinite(keptLatestMs) && nowMs >= keptLatestMs ? $"{nowMs - keptLatestMs:0} ms"
        : nowMs <= StreamRules.RunBlastWindowMs ? "the whole run"
        : $"more than {StreamRules.RunBlastWindowMs:0} ms (none in the kept window)";

    /// <summary>
    /// the replacement to evaluate before link k: the first queued one whose slot plan a launch now can make (raw flight
    /// MinFlightS..MaxFlightS); one that the 0.30-s flight cannot make any more is dropped (counted, one STREAM line); one still over
    /// MaxFlightS away waits in the queue (null: link k now).
    /// </summary>
    private RefillPlan? NextRefill(double msSinceRoot, double frameMs)
    {
        while (_refills.Count > 0)
        {
            var rf = _refills[0];
            var raw = StreamRules.RawFlightAt(rf.ArriveMs, msSinceRoot, frameMs);
            if (raw >= StreamRules.MinFlightS)
                return StreamRules.ScheduleWait(raw) ? null : rf;
            _refills.RemoveAt(0);
            RefillSkips++;
            Log(Kind, $"{Kind} run {RunNo}: the replacement S{rf.K}r{rf.Try} of {rf.Of} (slot {rf.Slot}, {rf.Role}) skipped: its slot's plan +{rf.ArriveMs:0} ms " +
                      $"would need a {(double.IsFinite(raw) ? $"{raw:0.000}-s" : "no")} flight from now, under the {StreamRules.MinFlightS:0.00}-s minimum");
        }
        return null;
    }

    // a bearing ban, the last MaxBans kept
    private void AddBan(double dirDeg)
    {
        _bans.Add(dirDeg);
        if (_bans.Count > StreamRules.MaxBans)
            _bans.RemoveRange(0, _bans.Count - StreamRules.MaxBans);
    }

    // the longest gap between blasts (the root at 0, then each member blast), kept as they come (StreamRules.LongestGapMs
    // over the whole run without keeping it): a blast read a little earlier than the one before it (the same frame) splits that gap
    private void NoteBlastGap(double bms)
    {
        if (!double.IsFinite(bms))
            return;
        if (bms >= _gapLastMs)
        {
            _gapMaxBeforeLast = Math.Max(_gapMaxBeforeLast, _gapLastMs - _gapPrevMs);
            _gapPrevMs = _gapLastMs;
            _gapLastMs = bms;
        }
        else if (bms >= _gapPrevMs)
        {
            _gapMaxBeforeLast = Math.Max(_gapMaxBeforeLast, bms - _gapPrevMs);
            _gapPrevMs = bms;
        }
    }

    private double LongestGapMs => Math.Max(_gapMaxBeforeLast, _gapLastMs - _gapPrevMs);

    private void PairsLine()
    {
        if (PairsText() is { } t)
            Log("PAIRS", t);
    }

    private static string WhyText(HomingWhy w) => w switch
    {
        HomingWhy.Close => $"within {StreamRules.HomingStopU:0} u",
        HomingWhy.AtBound => "at the bound",
        HomingWhy.NoMonster => "no live large monster",
        HomingWhy.Height => $"monster over {StreamRules.HomingMaxDyU:0} u above or below",
        HomingWhy.TooFar => $"monster beyond {StreamRules.HomingRangeU:0} u",
        HomingWhy.Frozen => "stopped (removed at setup)",
        HomingWhy.Off => "off",
        HomingWhy.Idle => "no time passed",
        _ => w.ToString(),
    };

    // the members on their way (planned arrival order)
    private IEnumerable<StreamMember> OnWayMembers() => _streamOrder.Where(m => m.OnWay && double.IsFinite(m.ArriveMs));

    /// <summary>
    /// the speed-ups ChainLoop asked for since the last call (Plugin applies each to the member's flight, after StepBlasts, and
    /// reports the arrival it gave with OnMemberRetimed). The offline tests read them too.
    /// </summary>
    public IReadOnlyList<RetimeRequest> TakeRetimes()
    {
        var list = _retimes.ToList();
        _retimes.Clear();
        return list;
    }

    /// <summary>Plugin sped up the flight of key; arrivalTs is its new arrival (Stopwatch time). The planned arrival follows it.</summary>
    public void OnMemberRetimed(BarrelKey key, long arrivalTs)
    {
        if (!Stream || !RunActive || !_streamMembers.TryGetValue(key, out var m) || m.Outcome.Length > 0)
            return;
        var a = Ms(arrivalTs - _volleyStartTs);
        if (double.IsFinite(a))
            m.ArriveMs = a;
    }

    /// <summary>
    /// Plugin did not apply a speed-up (a busy frame, a flight hold, the flight not flying or stopped, nothing left to gain).
    /// The planned arrival goes back to the flight's real arrival (arrivalTs, Stopwatch time; 0 when Plugin has none: back to
    /// r.WasMs); spedBefore says whether an earlier speed-up of this flight stands (else the "sped up" note goes). Log line only.
    /// </summary>
    public void OnMemberRetimeDropped(RetimeRequest r, long arrivalTs, bool spedBefore, string why)
    {
        if (!Stream || !RunActive || !_streamMembers.TryGetValue(r.Key, out var m) || m.Outcome.Length > 0)
            return;
        var a = arrivalTs != 0 ? Ms(arrivalTs - _volleyStartTs) : r.WasMs;
        if (double.IsFinite(a))
            m.ArriveMs = a;
        if (!spedBefore)
            m.RetimedFromMs = double.NaN;
        if (Retimes > 0)
            Retimes--;
        Log(Kind, $"{Kind} run {RunNo}: {m.Name} {m.Label} not sped up after all ({why}): planned arrival +{m.ArriveMs:0} ms");
    }

    /// <summary>
    /// a member lost before its blast (removed by the game at its +1 setup, its flight stopped before it arrived,
    /// or released without a blast). Counted once; the links not launched yet are planned after the last member not lost
    /// (StreamRules.NextArrivalMs), so the lost one leaves no 300-ms hole in the stream. Log text only besides that.
    /// </summary>
    private void MarkLost(BarrelKey key, string why)
    {
        if (!Stream || !_streamMembers.TryGetValue(key, out var m) || m.Lost)
            return;
        m.Lost = true;
        StreamLost++;
        Log(Kind, $"{Kind} run {RunNo}: {m.Name} {m.Label} lost before its blast ({why}); the links not launched yet are planned after the last member " +
                  $"not lost ({LastKept()?.Name ?? "none: from the first planned arrival"})");
    }

    // the last launched member that was not lost (null when none). a replacement launched after it
    // with a later plan counts instead (it fills a slot after the last regular member not lost); one with an earlier plan does not
    // (the schedule never steps back)
    private StreamMember? LastKept()
    {
        StreamMember? best = null;
        for (var i = _streamOrder.Count - 1; i >= 0; i--)
        {
            var m = _streamOrder[i];
            if (m.Lost)
                continue;
            if (best is null || (double.IsFinite(m.ArriveMs) && !(m.ArriveMs <= best.ArriveMs)))
                best = m;
            if (!m.Refill)
                break;
        }
        return best;
    }

    /// <summary>members of the active stream run lost before their blast (removed at setup, stopped before arriving, gone).</summary>
    public int StreamLost { get; private set; }

    private readonly Dictionary<BarrelKey, StreamMember> _streamMembers = new();
    private readonly List<StreamMember> _streamOrder = new();
    private ArcLeg? _goLeg;   // the leg of the link that just went (GO), for OnCreateResult
    // ---- pairs ----
    private double _relayEndDeg = double.NaN;   // the latest made relay's end bearing in this run (NaN before one)
    private double _goEndDeg = double.NaN;      // the end bearing of the link that just went
    private double _goAnchorDeg = double.NaN;   // the anchor of the relay that just went (NaN for slot 1 and spreads)
    private bool _pairLast;                     // the relay of the last slot was made: its spread is the last link
    private bool _pairLastByMiss;               // ... and that came from the miss stop
    /// <summary>
    /// the active run's launching was ended by the early slot rule (StreamRules.PairEarlyStop). only when that rule's
    /// L3 is the gate that ended it (not when it only held alongside an earlier gate).
    /// </summary>
    public bool PairEarlyStopped { get; private set; }
    /// <summary>the pair stop rule whose L3 ended the active run's launching: "slot", "early", "member" or "" (none of them).</summary>
    public string PairStopRule { get; private set; } = "";
    /// <summary>the most tracked unblown barrels sharing the two +0xBE4 values seen at a link of the active run (the BE4 share cap's count).</summary>
    public int MaxBe4Shared { get; private set; }
    /// <summary>the end bearing of the latest made relay of the active run (NaN before one). For tests.</summary>
    public double RelayEndDeg => _relayEndDeg;
    /// <summary>the stream members' pair records in launch order (name, role, slot, end bearing, planned arrival, launch). For tests.</summary>
    public IReadOnlyList<(string Name, string Role, int Slot, double EndDeg, double ArriveMs, double LaunchMs)> StreamPairs =>
        _streamOrder.Select(m => (m.Name, m.Role, m.Slot, m.EndDeg, m.ArriveMs, m.LaunchMs)).ToList();
    /// <summary>the pair members' starts in launch order (start bearing and distance, end bearing, a relay's anchor, whether a ban changed its sweep, lost). For tests.</summary>
    public IReadOnlyList<(string Name, string Role, int Slot, double DirDeg, float Distance, double EndDeg, double AnchorDeg, bool SweepMoved, bool Lost)> StreamStarts =>
        _streamOrder.Select(m => (m.Name, m.Role, m.Slot, m.DirDeg, m.Distance, m.EndDeg, m.AnchorDeg, m.SweepMoved, m.Lost)).ToList();
    // the link that just went is the last one (the miss stop or the backstop), for OnCreateResult; why the launching stopped
    private bool _goLast;
    private bool _goLastByMiss;
    private string _goAfter = "";   // the member the link that just went is planned after ("S4")
    private string? _streamStopWhy;

    // the name of the member a link is planned after (the last member not lost; "S(k-1)" when no member was lost)
    private static string AfterName(StreamMember? kept, int k) => kept?.Name ?? (k >= 2 ? "no member (every member before it was lost: planned at the first planned arrival instead)" : $"S{k - 1}");

    /// <summary>
    /// the hit judge's streak text of the active run ("streak 3/10 (pending 2)", member blasts only), set by Plugin
    /// (HitJudge.StreakText); written in each member's STREAM line at its blast read (its own verdict is not counted yet). Log only.
    /// </summary>
    public Func<string>? StreakSource { get; set; }

    /// <summary>the member number (1-based, in blast order) of the last member blast read (its hit-judge blast is k = this + 1).</summary>
    public int StreamBlastNo { get; private set; }
    /// <summary>the name and label of the last member blast read ("S4 own#4"), for the hit judge's tag.</summary>
    public string StreamBlastWho { get; private set; } = "";

    /// <summary>The stream members of the active run in launch order: (name, planned arrival ms, blast ms or NaN, outcome or "" while standing). For tests.</summary>
    public IReadOnlyList<(string Name, double ArriveMs, double BlastMs, string Outcome)> StreamMembers =>
        _streamOrder.Select(m => (m.Name, m.ArriveMs, m.BlastMs, m.Outcome)).ToList();

    /// <summary>the members' flight phases, first / latest arrival, re-throws and landing points. For tests.</summary>
    public IReadOnlyList<(string Name, MemberPhase Phase, double FirstArrivedMs, double ArrivedMs, int Rethrows, bool Rethrowing, Vector3 Landing)> StreamPhases =>
        _streamOrder.Select(m => (m.Name, m.Phase, m.FirstArrivedMs, m.ArrivedMs, m.Rethrows, m.Rethrowing, m.Landing)).ToList();

    /// <summary>the stand count the stand cap reads now (StreamStandCount). For tests.</summary>
    public int StandCountNow => Stream ? StreamStandCount() : 0;

    /// <summary>the stream members' plans in launch order (plain plan, pull, launch, flight, start distance). For tests.</summary>
    public IReadOnlyList<(string Name, double PlainMs, double ArriveMs, double PullMs, double LaunchMs, double FlightS, float Distance)> StreamPlans =>
        _streamOrder.Select(m => (m.Name, m.PlainMs, m.ArriveMs, m.PullMs, m.LaunchMs, m.FlightS, m.Distance)).ToList();

    /// <summary>
    /// Plugin reports a member's flight phase (Flying at its start, Arrived at s = 1, Stopped when its flight stops
    /// without a blast). The phase at the blast read says whether it blew in flight or after its arrival. nowTs is the Stopwatch time.
    /// </summary>
    public void OnMemberFlight(BarrelKey key, MemberPhase phase, long nowTs)
    {
        if (!Stream || !RunActive || !_streamMembers.TryGetValue(key, out var m) || m.Outcome.Length > 0)
            return;
        // a flight that stops before its arrival leaves the member away from the spot (lost for the schedule).
        // a re-throw that stops early leaves it where it is: no more re-throws, not lost (its slot was planned long before).
        // as an arrived member again (its first arrival kept), so the slot, early and member rules judge it and the stand
        // cap counts it
        if (phase == MemberPhase.Stopped && m.Rethrowing)
        {
            m.Rethrowing = false;
            m.Rethrows = StreamRules.MaxRethrows;
            m.Phase = MemberPhase.Arrived;
            if (double.IsFinite(m.FirstArrivedMs))
                m.ArrivedMs = m.FirstArrivedMs;
            Log(Kind, $"{Kind} run {RunNo}: {m.Name} {m.Label} re-throw stopped before its arrival; it stays where the flight stopped, judged as arrived " +
                      $"at +{m.FirstArrivedMs:0} ms (its first arrival) and counted standing; no more re-throws");
            return;
        }
        if (phase == MemberPhase.Stopped && m.Phase is MemberPhase.Planned or MemberPhase.Flying)
            MarkLost(key, "its flight stopped before it arrived");
        m.Phase = phase;
        if (phase == MemberPhase.Arrived)
        {
            m.ArrivedMs = Ms(nowTs - _volleyStartTs);
            if (!double.IsFinite(m.FirstArrivedMs))
                m.FirstArrivedMs = m.ArrivedMs;  // kept through its re-throws
            if (!double.IsFinite(_firstArrivalMs))
                _firstArrivalMs = m.ArrivedMs;   // arms the stop rule (StreamRules.StopNearMs)
            // its landing point for the member rule (the homing spot now; Plugin set its endpoint from it).
            // a re-thrown member's is its re-throw's target (OnRethrowStarted set it)
            if (m.Rethrowing)
                m.Rethrowing = false;
            else if (double.IsFinite(m.EndDeg) && ChainRules.IsFinite(HomeSpot))
                m.Landing = ArcRules.StartPoint(HomeSpot, m.EndDeg, StreamRules.TargetOffset);
        }
    }

    private void StreamMemberEnded(BarrelKey key, string outcome, double blastMs)
    {
        if (!Stream || !_streamMembers.TryGetValue(key, out var m) || m.Outcome.Length > 0)
            return;
        m.Outcome = outcome;
        m.BlastMs = blastMs;
        m.Rethrowing = false;
        if (double.IsFinite(blastMs))
        {
            NoteBlastGap(blastMs);
            if (m.Rethrows > 0)
                RethrowBlown++;
        }
        // a blast line names the miss streak so far (the verdicts settled before this blast; its own comes up to 800 ms later)
        var streak = double.IsFinite(blastMs) && StreakSource is { } src ? $"; member blast #{StreamBlastNo}, verdicts so far: {SafeStreak(src)}" : "";
        Log(Kind, $"{Kind} run {RunNo}: {m.Name} {m.Label} {MemberText(m)}{streak}");
    }

    private static string SafeStreak(Func<string> src)
    {
        try
        {
            return src();
        }
        catch (Exception e)
        {
            return $"n/a ({e.GetType().Name})";   // log text only: never breaks the run
        }
    }

    /// <summary>
    /// Pre-deploy the members of the active run that count for the stand cap: standing (made, not blown, gone or removed)
    /// and flying, about to fly (made, before its +1 setup) or arrived. A member whose flight stopped early is not counted here (the
    /// tracked cap still counts it).
    /// </summary>
    private int StreamStandCount() =>
        _volleyStanding.Keys.Count(k => _streamMembers.TryGetValue(k, out var m) && m.Phase is MemberPhase.Planned or MemberPhase.Flying or MemberPhase.Arrived);

    /// <summary>Pre-deploy a standing member that arrived more than BrokenAfterMs ago (the cascade is broken), or null.</summary>
    private StreamMember? BrokenMember(long nowTs)
    {
        var nowMs = Ms(nowTs - _volleyStartTs);
        foreach (var k in _volleyStanding.Keys)
            if (_streamMembers.TryGetValue(k, out var m) && m.Phase == MemberPhase.Arrived && m.Outcome.Length == 0 &&
                double.IsFinite(m.ArrivedMs) && StreamRules.CascadeBroken(nowMs - m.ArrivedMs))
                return m;
        return null;
    }

    /// <summary>
    /// the cascade-broken rule with pairs: a slot whose made members not lost all arrived and stood unblown for over
    /// BrokenAfterMs (one member blown, or one still on its way, keeps the slot alive); returns its first member, or null. A spread
    /// that stands while its relay blew is left to the other rules (it may still be set off by the next slot).
    /// </summary>
    private StreamMember? BrokenSlot(long nowTs)
    {
        var nowMs = Ms(nowTs - _volleyStartTs);
        foreach (var g in _streamOrder.Where(m => m.Slot > 0).GroupBy(m => m.Slot))
        {
            var kept = g.Where(m => !m.Lost).ToList();
            // a re-thrown member counts as arrived since its first arrival (StoodSinceFirst)
            if (kept.Count > 0 && kept.All(m => m.StoodSinceFirst && StreamRules.CascadeBroken(nowMs - m.FirstArrivedMs)))
                return kept[0];
        }
        return null;
    }

    /// <summary>
    /// the early slot rule (StreamRules.PairEarlyStop): the first slot whose made members not lost (at least one) all arrived
    /// and stand unblown, PairEarlyGraceMs past the slot's plan, with no blast of the run for PairEarlyGraceMs + 150 ms; or null.
    /// </summary>
    private StreamMember? EarlySlot(long nowTs)
    {
        var nowMs = Ms(nowTs - _volleyStartTs);
        var quietMs = Ms(nowTs - _streamLastBlastTs);
        foreach (var g in _streamOrder.Where(m => m.Slot > 0).GroupBy(m => m.Slot))
        {
            var kept = g.Where(m => !m.Lost).ToList();
            if (kept.Count == 0)
                continue;
            var allStand = kept.All(m => m.StoodSinceFirst);   // re-thrown members too
            if (StreamRules.PairEarlyStop(allStand, nowMs, kept.Min(m => m.ArriveMs), quietMs))
                return kept[0];
        }
        return null;
    }

    /// <summary>
    /// the member rule (StreamRules.MemberStandStop): the first member (launch order) that arrived, stands unblown and
    /// not lost, more than MemberStandMs ago, with no blast of the run (_runBlasts: the root and the member blasts with a readable
    /// position) within MemberReachU of its landing point in the last MemberQuietMs; null when none. sinceReachMs is the time since
    /// the latest blast within reach of it (+infinity when none). A member without a landing point (no end bearing) is not judged.
    /// </summary>
    private StreamMember? MemberStood(long nowTs, out double sinceReachMs)
    {
        sinceReachMs = double.PositiveInfinity;
        var nowMs = Ms(nowTs - _volleyStartTs);
        // the standing members only (bounded by the caps), in launch order as before
        foreach (var m in _streamOrder)
        {
            // a re-thrown member is judged as arrived since its first arrival, at its current landing point
            // (its re-throw's aim once re-thrown)
            if (m.Settled || m.Lost || !m.StoodSinceFirst || !ChainRules.IsFinite(m.Landing))
                continue;
            if (!(nowMs - m.FirstArrivedMs > StreamRules.MemberStandMs))
                continue;
            var latest = LatestReachMs(m.Landing, StreamRules.MemberReachU);
            var since = double.IsFinite(latest) ? nowMs - latest : double.PositiveInfinity;
            if (StreamRules.MemberStandStop(nowMs - m.FirstArrivedMs, since))
            {
                sinceReachMs = since;
                return m;
            }
        }
        return null;
    }

    /// <summary>
    /// the time since the latest blast of the run (_runBlasts: the root, the member blasts, the own leftovers it set off)
    /// within SpotReachU of the homing spot (3-D); +infinity when none is kept.
    /// </summary>
    private double SinceSpotBlastMs(double nowMs)
    {
        var latest = double.NegativeInfinity;
        foreach (var (bms, pos) in _runBlasts)
            if (bms > latest && StreamRules.WithinSpotReach(pos, HomeSpot))
                latest = bms;
        return double.IsFinite(latest) ? nowMs - latest : double.PositiveInfinity;
    }

    /// <summary>a launched member not blown and not lost (flying, arrived, re-thrown, or made and not set up yet).</summary>
    private bool AnyUnblownLaunched()
    {
        foreach (var m in _streamOrder)
            if (!m.Settled && !m.Lost)
                return true;
        return false;
    }

    // ---- the re-throw ----

    /// <summary>
    /// at most one re-throw per frame (Plugin, after step 11, on frames that are not busy). The first member (launch order)
    /// with pairs that arrived and stands unblown (not lost, not settled) over RethrowAfterMs, re-thrown fewer than MaxRethrows times,
    /// while the flame is live for it and more flame is coming (the launching goes on, or a member is on its way arriving at least
    /// RethrowMinS from now), is asked of Plugin, arriving with the member it joins (the earliest on its way arriving RethrowMinS..
    /// RethrowMaxS from now; else RethrowDefaultS from now). Nothing is asked while a request waits for Plugin.
    /// "live for it" = a blast of the run within MemberReachU of THAT member's landing point in the last SpotQuietMs
    /// (not any blast within SpotReachU of the spot: flame 700-900 u out on the far side would re-throw members it never
    /// reached). It is aimed at the latest blast of the run within SpotReachU of the spot in the last SpotQuietMs (else
    /// the latest blast that made it live), kept within SpotReachU of the spot (horizontally).
    /// A member held back by a transient hold is asked again RethrowHoldRetryMs later.
    /// </summary>
    public void PlanRethrows(long nowTs)
    {
        if (!PairsOn || !Rethrow || !RunActive || _rethrows.Count > 0 || Off != OffClass.None || !ToggleOn || !ChainRules.IsFinite(HomeSpot))
            return;
        var nowMs = Ms(nowTs - _volleyStartTs);
        StreamMember? joins = null;
        var launching = State != RunState.Watching;
        foreach (var w in _streamOrder)
        {
            if (!w.OnWay || !double.IsFinite(w.ArriveMs) || w.ArriveMs < nowMs + StreamRules.RethrowMinS * 1000)
                continue;
            if (joins is null || w.ArriveMs < joins.ArriveMs)
                joins = w;
        }
        if (!launching && joins is null)
            return;   // the launching is over and nothing more comes: the flame will not be there at the arrival
        // the latest blast of the run near the spot in the last SpotQuietMs (where the flame is now)
        var spotMs = double.NegativeInfinity;
        var spotPos = default(Vector3);
        foreach (var (bms, pos) in _runBlasts)
            if (bms > spotMs && nowMs - bms <= StreamRules.SpotQuietMs && StreamRules.WithinSpotReach(pos, HomeSpot))
                (spotMs, spotPos) = (bms, pos);
        foreach (var m in _streamOrder)
        {
            if (m.Settled || m.Lost || m.Rethrowing || m.Phase != MemberPhase.Arrived || !double.IsFinite(m.ArrivedMs) ||
                m.Rethrows >= StreamRules.MaxRethrows || !_volleyStanding.ContainsKey(m.Key) || !(nowMs - m.ArrivedMs > StreamRules.RethrowAfterMs) ||
                !ChainRules.IsFinite(m.Landing) || nowMs < m.RethrowRetryMs)
                continue;
            // the flame is live for this member: a blast of the run within MemberReachU of its landing point lately
            var reachMs = double.NegativeInfinity;
            var reachPos = default(Vector3);
            foreach (var (bms, pos) in _runBlasts)
                if (bms > reachMs && StreamRules.WithinMemberReach(pos, m.Landing))
                    (reachMs, reachPos) = (bms, pos);
            if (!(nowMs - reachMs <= StreamRules.SpotQuietMs))
                continue;
            var joinIn = joins is not null && joins.ArriveMs - nowMs <= StreamRules.RethrowMaxS * 1000 ? joins.ArriveMs - nowMs : StreamRules.RethrowDefaultS * 1000;
            var flightS = StreamRules.RethrowFlightS(joinIn);
            if (!double.IsFinite(flightS))
                continue;
            var (aimFrom, aimMs) = double.IsFinite(spotMs) ? (spotPos, spotMs) : (reachPos, reachMs);
            var aim = StreamRules.RethrowAim(aimFrom, HomeSpot);
            if (!ChainRules.IsFinite(aim))
                continue;
            var arriveMs = nowMs + flightS * 1000;
            m.Rethrowing = true;
            _rethrows.Add(new RethrowRequest(m.Key, m.Name, RunNo, m.Rethrows + 1, HomeSpot, aim, arriveMs, nowTs + (long)(flightS * _tps),
                joins is not null ? $"{joins.Name} {joins.Label} (planned +{joins.ArriveMs:0} ms)" : "the next member (none on its way within reach of the time)",
                nowMs,
                $"the latest blast {(double.IsFinite(spotMs) ? $"within {StreamRules.SpotReachU:0} u of the spot" : $"within {StreamRules.MemberReachU:0} u of its landing point")} " +
                $"(+{aimMs:0} ms at {ChainRules.V(aimFrom)}, {Vector3.Distance(aimFrom, HomeSpot):0} u from the spot" +
                $"{(StreamRules.HorizDist(aimFrom, HomeSpot) > StreamRules.SpotReachU ? $", kept within {StreamRules.SpotReachU:0} u of the spot" : "")}); " +
                $"live for it: a blast {Vector3.Distance(reachPos, m.Landing):0} u from its landing point {nowMs - reachMs:0} ms ago"));
            return;   // one per frame
        }
    }

    /// <summary>the re-throws asked since the last call (Plugin applies them right away, the offline tests read them).</summary>
    public IReadOnlyList<RethrowRequest> TakeRethrows()
    {
        var list = _rethrows.ToList();
        _rethrows.Clear();
        return list;
    }

    /// <summary>
    /// Plugin started the re-throw r of member key (its flight writes from the next frame): flying again; it lands at
    /// landing (for the member rule) about arrivalTs. Counted; one STREAM line.
    /// </summary>
    public void OnRethrowStarted(RethrowRequest r, long arrivalTs, Vector3 landing, double flightS)
    {
        if (!Stream || !RunActive || r.Run != RunNo || !_streamMembers.TryGetValue(r.Key, out var m) || m.Settled)
            return;
        m.Rethrows = Math.Min(StreamRules.MaxRethrows, m.Rethrows + 1);
        m.Rethrowing = true;
        m.Phase = MemberPhase.Flying;
        m.RethrowArriveMs = Ms(arrivalTs - _volleyStartTs);
        m.Landing = landing;
        Rethrows++;
        Log(Kind, $"{Kind} run {RunNo}: {m.Name} {m.Label} re-thrown ({m.Rethrows} of at most {StreamRules.MaxRethrows}): it stood unblown " +
                  $"{Ms(arrivalTs - _volleyStartTs) - flightS * 1000 - m.ArrivedMs:0} ms after its arrival while the flame was live for it; " +
                  $"flown again in {flightS:0.000} s to {ChainRules.V(landing)} (aimed at {r.AimText}), arriving about " +
                  $"+{m.RethrowArriveMs:0} ms with {r.Joins}; the slot and member rules judge it from its first arrival +{m.FirstArrivedMs:0} ms");
    }

    /// <summary>
    /// Plugin did not start the re-throw r (why); the member stands as it was. A barrel problem (transient false) ends
    /// its re-throws. a transient hold (busy, flight hold, wind-down, off the OnUpdate thread) only clears the ask
    /// (no re-throw counted), and it may be asked again RethrowHoldRetryMs later while the flame is live. Returns whether the
    /// caller's FLIGHT line is worth writing (a barrel problem, or the member's first hold).
    /// </summary>
    public bool OnRethrowDropped(RethrowRequest r, string why, bool transient = false)
    {
        if (!transient)
            RethrowDropped++;
        else
            RethrowHeld++;
        if (!Stream || !RunActive || r.Run != RunNo || !_streamMembers.TryGetValue(r.Key, out var m))
            return true;
        m.Rethrowing = false;
        if (transient)
        {
            m.RethrowRetryMs = r.AskMs + StreamRules.RethrowHoldRetryMs;
            if (++m.RethrowHolds > 1)
                return false;
            Log(Kind, $"{Kind} run {RunNo}: {m.Name} {m.Label} re-throw {r.No} held back ({why}); asked again from +{m.RethrowRetryMs:0} ms while the flame is live " +
                      $"(later holds of it are not logged)");
            return true;
        }
        m.Rethrows = StreamRules.MaxRethrows;
        Log(Kind, $"{Kind} run {RunNo}: {m.Name} {m.Label} not re-thrown ({why}); it stays where it stands");
        return true;
    }

    /// <summary>re-throws held back by a transient hold in the active run (asked again later).</summary>
    public int RethrowHeld { get; private set; }

    /// <summary>
    /// Pre-deploy the stream run ends once the launching is over (Watching) and no standing member flies, is about to
    /// fly (made, before its +1 setup) or arrived within the last BrokenAfterMs (it may still be set off by the blast before it; after
    /// that the cascade is broken for it); the barrels still standing then are left as ordinary tracked own barrels (no R3 hold; an
    /// own barrel is never a root, R4). Their STREAM lines say "still standing" now. The event sites (blast, gone, removed, watching)
    /// pass no time and end the run only when all are gone; Tick passes the time for the stream rule. The volley probe keeps its old
    /// rule (all gone).
    /// </summary>
    private void MaybeEndWatching(long frame, long? nowTs = null)
    {
        if (!RunActive || State != RunState.Watching)
            return;
        if (_volleyStanding.Count == 0)
        {
            End(VolleyOverText(), dropAll: false, frame);
            return;
        }
        if (!Stream || nowTs is not { } now)
            return;
        var nowMs = Ms(now - _volleyStartTs);
        if (_volleyStanding.Keys.Any(k => !_streamMembers.TryGetValue(k, out var m) || m.Phase is MemberPhase.Planned or MemberPhase.Flying ||
                                          (m.Phase == MemberPhase.Arrived && !StreamRules.CascadeBroken(nowMs - m.ArrivedMs))))
            return;
        var left = _volleyStanding.ToList();
        foreach (var (k, _) in left)
            StreamMemberEnded(k, "still standing when the run ended (left as an ordinary own barrel, no more writes)", double.NaN);
        StreamLeft = left.Count;
        End(VolleyOverText(), dropAll: false, frame);
    }

    /// <summary>Pre-deploy the members of the last ended stream run that were still standing when it ended (left as own barrels).</summary>
    public int StreamLeft { get; private set; }

    private static string MemberText(StreamMember m) =>
        $"planned arrival +{m.ArriveMs:0} ms{(double.IsFinite(m.RetimedFromMs) ? $" (sped up, was +{m.RetimedFromMs:0})" : "")} (launched +{m.LaunchMs:0} ms, flight {m.FlightS:0.000} s): " +
        (double.IsFinite(m.BlastMs)
            ? $"blew +{m.BlastMs:0} ms after the root's blast" +
              (float.IsFinite(m.BlastU) ? $" {m.BlastU:0} u from the spot{(StreamRules.NearBlast(m.BlastU) ? " (near)" : "")}" : "") +
              $" ({m.BlastMs - m.ArriveMs:+0;-0;0} ms from its planned arrival), {m.Outcome}"
            : m.Outcome.Length > 0 ? m.Outcome : "still standing") +
        // at the end, so the start of the line keeps its shape (log readers parse it)
        (m.PullMs >= 0.5 ? $"; re-anchored from +{m.PlainMs:0} ms (pulled {m.PullMs:0} ms)" : "") +
        (m.HomeShiftU >= 1f ? $"; endpoint shifted {m.HomeShiftU:0} u by homing" : "") +
        (m.Role.Length > 0 ? $"; {m.Role} of slot {m.Slot} (end bearing {m.EndDeg:0.0} deg)" : "") +
        (m.Refill ? $"; the replacement ({m.RefillTry} of at most {StreamRules.MaxRefillTries}) of a member removed by the game" : "") +
        (m.Rethrows > 0 ? $"; re-thrown {m.Rethrows} time{(m.Rethrows == 1 ? "" : "s")}" : "");

    /// <summary>The RUN-end summary of a stream run (null outside the stream), and one STREAM line with every member.</summary>
    private string? StreamSummaryAtEnd()
    {
        if (!Stream || !VolleyProbe)
            return null;
        // the folded records' totals plus the ones still kept; the longest gap kept as the blasts came (NoteBlastGap)
        var kept = _streamOrder.Where(m => double.IsFinite(m.BlastMs)).ToList();
        var blastN = _ev.Blasts + kept.Count;
        var made = _ev.Made + _streamOrder.Count;
        var inFlight = _ev.InFlight + kept.Count(m => m.Phase == MemberPhase.Flying);
        var arrived = _ev.OnArrival + kept.Count(m => m.Phase == MemberPhase.Arrived);
        var stood = made - blastN;
        var gap = LongestGapMs;
        var text = $"stream blasts {1 + blastN} (the root and {blastN} of {made} made), in flight {inFlight}, on arrival {arrived}, " +
                   $"other {blastN - inFlight - arrived}, stood {stood}, longest gap between blasts {gap:0} ms" +
                   $"; near blasts {NearBlasts}{(ReplanPending ? $", re-planned links {Replans}" : "")}{(RetimeInFlight ? $", sped up {Retimes}" : "")}" +
                   $", early strays {EarlyStrays}{(EarlyPause ? $", pauses {Pauses}" : "")}, banned bearings {_bans.Count}" +
                   $"{(Reanchor ? $", anchors {AnchorBlasts}, re-anchored links {Reanchored} (largest pull {MaxPullMs:0} ms)" : "")}" +
                   $"{(Homing ? $", homing moved {HomingMovedU:0} u (at most {HomingMaxOffsetU:0} u out){(_homeFrozen ? " then stopped" : "")}" : "")}" +
                   // the refills, re-throws, own leftovers set off, and the own creates of this start (a statistic, no cap)
                   $"{(UncappedOn ? $", refills {Refills} (skipped {RefillSkips}), re-throws {Rethrows} (blew after {RethrowBlown}){(RethrowHeld > 0 ? $", re-throws held back {RethrowHeld}" : "")}, own leftovers set off {LeftoverFlame}" +
                                    $"{(_placedFlame > 0 ? $", placed barrels' blasts near the spot {_placedFlame}" : "")}" +
                                    $"{(RootIsLeftover ? ", the root was an own leftover" : RootIsShot ? ", the root was shot with the slinger" : "")}, own creates this start {OwnCreatesThisStart}" : "")}";
        HomingAndReplanLines();   // one HOMING and one REPLAN line per run
        PairsLine();              // one PAIRS line per run (with pairs)
        // the last MemberLineListed members (a run with no count cap can have thousands; a capped run lists all, as before)
        if (_streamOrder.Count > 0)
        {
            var shown = UncappedOn ? _streamOrder.Skip(Math.Max(0, _streamOrder.Count - StreamRules.MemberLineListed)).ToList() : _streamOrder.ToList();
            var notListed = made - shown.Count;
            Log(Kind, $"{Kind} run {RunNo} members: " + string.Join("; ", shown.Select(m => $"{m.Name} +{m.ArriveMs:0}/" +
                (double.IsFinite(m.BlastMs) ? $"+{m.BlastMs:0} {m.Outcome}" : m.Outcome.Length > 0 ? m.Outcome : "still standing"))) +
                $" (planned arrival / blast, ms after the root's blast){(notListed > 0 ? $"; {notListed} earlier not listed" : "")}");
        }
        if (_cur is not null)
        {
            _cur.InFlightBlasts = inFlight;
            _cur.BlastGapMaxMs = gap;
        }
        return text;
    }

    /// <summary>the arc probe (two flights per root, then the run ends). Only older offline tests pass true; Plugin passes false.</summary>
    public bool ArcProbe { get; }
    private double _p1DirDeg = double.NaN;   // P1's direction in the current run (arc probe), NaN before P1 is planned

    // ---- volley probe ----
    /// <summary>the volley probe (VolleyN flights per root, then watching). Plugin passes true; the older offline tests false.</summary>
    public bool VolleyProbe { get; }
    /// <summary>The volley size of the current run (VolleyRules.NFor(RunNo)); 0 before the first root.</summary>
    public int VolleyN { get; private set; }
    public int VolleyMade { get; private set; }
    public int VolleyBlown { get; private set; }
    public int VolleyGone { get; private set; }
    private double _volleyBaseDeg = double.NaN;   // V1's direction in the current run, NaN before V1 is planned
    private long _volleyStartTs;                  // the root's blast read (the 60-s backstop counts from it)
    private string? _volleyStopText;              // why the creates stopped before VolleyN (null when all were made)
    private readonly Dictionary<BarrelKey, string> _volleyStanding = new();   // made, not blown, not released (key -> label)

    /// <summary>The volley barrels of the active run that are made and neither blown nor released.</summary>
    public IReadOnlyCollection<BarrelKey> VolleyStanding => _volleyStanding.Keys;

    // ---- toggle ----
    public bool ToggleOn { get; private set; }

    // ---- chain off ----
    public OffClass Off { get; private set; }
    public string? OffReason { get; private set; }
    public string? OffReasonText => Off == OffClass.None ? null : $"{(Off == OffClass.ForStart ? "forStart" : "forQuest")}: {OffReason}";

    // ---- run ----
    public RunState State { get; private set; } = RunState.Idle;
    public int RunNo { get; private set; }
    public int Link { get; private set; }                // k of LinkDue(k) / WaitChild(k)
    public Vector3 Spot { get; private set; }
    public Quaternion RootQuat { get; private set; }
    public BarrelKey RootKey { get; private set; }
    public BarrelKey ChildKey { get; private set; }
    public int ChildOwnNo { get; private set; }
    public long ChildCreateTs { get; private set; }
    /// <summary>when our 12 writes to the current child ended (DoCreate's t2); a blast before it is never the +0 case.</summary>
    public long ChildWritesTs { get; private set; } = long.MaxValue;
    public BlastRead? Parent { get; private set; }
    public int LinksThisRun { get; private set; }
    public int BlastsThisRun { get; private set; }
    public long LastCreateFrame { get; private set; } = long.MinValue;
    /// <summary>the Stopwatch time of the last own create that was made (long.MinValue before any); the floor is measured from it.</summary>
    public long LastCreateTs { get; private set; } = long.MinValue;
    public int OwnCreatesThisStart { get; private set; }
    /// <summary>
    /// the per-start own-create cap is reached. A link then ends the launching like any other normal stop (L3, no
    /// OFF; the barrels already out finish their flights) and no new root is accepted in this start (R1); Plugin stops the root scan and
    /// the status line says so. DoCreate's own cap check (OffStart) stays a backstop that this makes unreachable.
    /// never with the stream's no-count-cap (OwnCreatesThisStart is then a statistic only, saturating at int.MaxValue).
    /// </summary>
    public bool CreateCapReached => !UncappedOn && OwnCreatesThisStart >= MaxOwnCreatesPerStart;
    /// <summary>this run's wait W in ms (WaitForRun(RunNo)).</summary>
    public double RunWaitMs { get; private set; }
    /// <summary>the due link was evaluated and is waiting (W, floor or live cap); later evaluations are not the first one.</summary>
    public bool LinkWaiting { get; private set; }
    private long _waitFromFrame;
    private string? _waitKey;
    private bool _capWaitedThisLink;
    private bool _standWaitedThisLink;   // stream

    /// <summary>The wait W of run n (n >= 1): WaitListMs taken in turn (rotated 35, 70, 105; has the one value 70, so every run waits 70 ms).</summary>
    public static double WaitForRun(int runNo) => WaitFrom(DefaultWaits, runNo);

    private static double WaitFrom(double[] list, int runNo) => list[(Math.Max(runNo, 1) - 1) % list.Length];

    /// <summary>DoCreate's own floor: a create less than FloorMs after the last one. Null when fine.</summary>
    public static string? DoCreateFloorProblem(long lastCreateTs, long nowTs, long ticksPerSecond)
    {
        if (lastCreateTs == long.MinValue || ticksPerSecond <= 0)
            return null;
        var ms = (nowTs - lastCreateTs) * 1000.0 / ticksPerSecond;
        return ms >= FloorMs ? null : $"a create {ms:0.0} ms after the last one (floor {FloorMs:0} ms)";
    }
    private readonly HashSet<BarrelKey> _members = new();
    private readonly HashSet<BarrelKey> _memberBlown = new();
    private EndedRun? _cur;
    private long _prevRunLastBlastTs;
    private int _prevRunNo;
    // the tail of the last ended stream run: its members still standing at its end (bounded by the stand and
    // tracked caps), and the latest of its end and its tail's blasts (StreamRules.TailWindowMs counts from it)
    private readonly HashSet<BarrelKey> _tailKeys = new();
    private int _tailRun;
    private long _tailAnchorTs;
    private long _lastSeenTs;          // the latest time ChainLoop saw (Tick, a blast read, a root decision): the run's end time
    // the latest placed (not own) barrels' blasts seen as root candidates (a leftover set off by one is a root again)
    private readonly List<(long Ts, Vector3 Pos)> _placedBlasts = new();
    private const int MaxPlacedBlasts = 16;
    private int _placedFlame;          // placed barrels' blasts near the spot counted as the active run's flame
    /// <summary>own leftovers refused as roots because they were the last ended run's own tail (0DC in the window).</summary>
    public int TailRefused { get; private set; }
    private bool _r8Noted;   // the one UNEXPECTED line of an R8 refusal per start (no OFF) was written
    private bool _questCbSinceRoot;
    private int _rootLinesThisQuest;
    private readonly Queue<EndedRun> _ended = new();
    // children recognised as "set off at +0 before the game's +1 setup", with the values seen; cleared at quest enter
    private readonly Dictionary<BarrelKey, string> _preSetup = new();

    /// <summary>The recognised +0 pre-setup blast of this own child (the values seen), or null. Read by Plugin.StepOwnBarrels.</summary>
    public string? PreSetupBlastText(BarrelKey key) => _preSetup.TryGetValue(key, out var t) ? t : null;

    public bool RunActive => State != RunState.Idle;
    public bool IsMember(BarrelKey k) => RunActive && _members.Contains(k);
    public IReadOnlyCollection<BarrelKey> Members => _members;
    public bool CanAct => ToggleOn && Off == OffClass.None;

    private double Ms(long ticks) => ticks * 1000.0 / _tps;

    private void Log(string kind, string text)
    {
        try
        {
            _log(kind, text);
        }
        catch
        {
            // the log sink must never break the state machine
        }
    }

    // =====================================================================
    // the on/off
    // =====================================================================

    /// <summary>
    /// The on/off from the Enabled setting (Plugin passes it here every OnUpdate). A value that differs from ToggleOn is a change: ON or
    /// OFF, one TOGGLE line, and on OFF a running run ends ("switched off"; the flights already out finish). Returns what happened.
    /// </summary>
    public ToggleResult OnEnabled(bool enabled, long frame, string context)
    {
        if (enabled == ToggleOn)
            return ToggleResult.None;
        ToggleOn = enabled;
        Log("TOGGLE", $"TOGGLE Enabled -> {(ToggleOn ? "ON" : "OFF")} ({context}, run {RunNo} state {State}{(Off != OffClass.None ? $"; chain is off {OffReasonText}" : "")})");
        if (!ToggleOn && RunActive)
            End("switched off", dropAll: false, frame);
        return ToggleOn ? ToggleResult.TurnedOn : ToggleResult.TurnedOff;
    }

    // =====================================================================
    // chain off and quest / epoch stops
    // =====================================================================

    /// <summary>Fail-closed stop. ForStart is sticky; ForQuest is cleared by NewQuest. Ends any run (normal end, the toggle stays).</summary>
    public void ChainOff(OffClass cls, string reason, long frame)
    {
        if (cls == OffClass.None)
            return;
        if (Off == OffClass.ForStart || (Off == OffClass.ForQuest && cls == OffClass.ForQuest))
        {
            if (RunActive)
                End($"chain off ({reason})", dropAll: false, frame);
            return;
        }
        Off = cls;
        OffReason = reason;
        Log("OFF", $"OFF {(cls == OffClass.ForStart ? "forStart" : "forQuest")}: {reason}");
        if (RunActive)
            End($"chain off ({reason})", dropAll: false, frame);
    }

    /// <summary>Quest enter: clears a forQuest reason and the per-quest counters.</summary>
    public void NewQuest()
    {
        if (Off == OffClass.ForQuest)
        {
            Log("OFF", $"OFF forQuest cleared at quest enter (was: {OffReason})");
            Off = OffClass.None;
            OffReason = null;
        }
        _rootLinesThisQuest = 0;
        _preSetup.Clear();
    }

    /// <summary>Step-2 actions (any quest callback, quest state leaving 0x2, area busy / epoch change, player change).</summary>
    public void DropAll(string reason, long frame)
    {
        _questCbSinceRoot = true;
        // the +0 pre-setup records name barrel keys, and a drop-all stop drops every pointer
        _preSetup.Clear();
        if (RunActive)
            End(reason, dropAll: true, frame);
    }

    // =====================================================================
    // roots
    // =====================================================================

    /// <summary>
    /// The root candidates of this OnUpdate (blasts of barrels that are not members of the active run, read while the toggle was On).
    /// Checks R1-R12 for each; the single qualifying one is accepted. Every failure is one ROOT line.
    /// </summary>
    /// <summary>
    /// why the own leftover b is the last ended run's own tail (null when it is not): set off by another barrel's
    /// blast (0DC) within StreamRules.TailWindowMs of that run's end or of its last tail blast, and no placed barrel blew within
    /// TailPlacedReachU of it in that time. A member of that run still standing at its end, or an older leftover its last blasts reached:
    /// either way the cascade is our own (else it re-seeds the next run with no player action).
    /// </summary>
    private string? TailBlast(BlastRead b)
    {
        if (_tailRun == 0 || b.Cause != BlastCause.Chain)
            return null;
        var since = Ms(b.Ts - _tailAnchorTs);
        if (!(since <= StreamRules.TailWindowMs))
            return null;
        foreach (var (ts, pos) in _placedBlasts)
        {
            var ago = Ms(b.Ts - ts);
            if (ago >= 0 && ago <= StreamRules.TailWindowMs && (!b.AllReadable || !ChainRules.IsFinite(b.Pos) || Vector3.Distance(pos, b.Pos) <= StreamRules.TailPlacedReachU))
                return null;   // a placed barrel's blast came near it lately: its cascade (a root again)
        }
        return $"{(_tailKeys.Contains(b.Key) ? $"a member of run {_tailRun} still standing at its end" : "a leftover of an earlier run")}, cause {b.CauseText} " +
               $"{Math.Max(0, since):0} ms after that run's end or its last tail blast (within {StreamRules.TailWindowMs:0} ms), no placed barrel's blast near it";
    }

    public RootResult OnRootCandidates(IReadOnlyList<BlastRead> candidates, RootContext ctx)
    {
        var result = new RootResult();
        var qualifying = new List<BlastRead>();
        if (ctx.NowTs > _lastSeenTs)
            _lastSeenTs = ctx.NowTs;
        // the placed (tracked, not own) barrels' blasts of this frame first, so a leftover set off by one of them
        // in the same frame is a root again; the list keeps the last MaxPlacedBlasts
        foreach (var b in candidates)
        {
            if (!b.Tracked || b.IsOwn || !b.AllReadable || !ChainRules.IsFinite(b.Pos))
                continue;
            _placedBlasts.Add((b.Ts, b.Pos));
            if (_placedBlasts.Count > MaxPlacedBlasts)
                _placedBlasts.RemoveAt(0);
        }
        foreach (var read in candidates)
        {
            var b = read;
            // R1
            if (!(ToggleOn && ctx.ModReady && Off == OffClass.None))
            {
                RootLine($"ROOT refused (R1: toggle {(ToggleOn ? "on" : "off")}, mod {(ctx.ModReady ? "ready" : "not ready")}, chain off {OffReasonText ?? "no"}): {b.Label}");
                continue;
            }
            // R1: the own-create cap of this start is reached: no new roots until the game is started again.
            // only without the stream's no-count-cap (CreateCapReached is false then)
            if (CreateCapReached)
            {
                RootLine($"ROOT refused (R1: the own-create cap of {MaxOwnCreatesPerStart} for this game start is reached; no new roots until the game is " +
                         $"started again, no OFF): {b.Label}");
                continue;
            }
            // R2
            if (!ctx.QuestOk)
            {
                RootLine($"ROOT refused (R2: quest not ok: {ctx.QuestWhy}): {b.Label}");
                continue;
            }
            // R3
            if (RunActive)
            {
                // an own leftover (of an earlier run) set off while a stream run is active is that run's flame, not a root:
                // its blast counts for the quiet rule, the spot rule and the member rule (_runBlasts), it is no member (no verdict)
                if (LeftoverOn && b.IsOwn)
                {
                    LeftoverFlame++;
                    // its blast is kept for the member rule (_runBlasts, judged by distance where it is read); the quiet
                    // time (_streamLastBlastTs: the 1.2-s quiet rule, the early slot rule) moves only when it is within SpotReachU of the
                    // spot
                    var nearSpot = false;
                    if (b.AllReadable && ChainRules.IsFinite(b.Pos))
                    {
                        AddRunBlast(Ms(b.Ts - _volleyStartTs), b.Pos);
                        nearSpot = StreamRules.WithinSpotReach(b.Pos, HomeSpot);
                        if (nearSpot && b.Ts > _streamLastBlastTs)
                            _streamLastBlastTs = b.Ts;
                    }
                    RootLine($"ROOT not a root (R3: own leftover {b.Label} blew during run {RunNo}, cause {b.CauseText}" +
                             $"{(ChainRules.IsFinite(b.Pos) && ChainRules.IsFinite(HomeSpot) ? $", {Vector3.Distance(b.Pos, HomeSpot):0} u from the spot" : "")}; counted as the run's flame" +
                             $"{(nearSpot ? "" : $" for the member rule only (not within {StreamRules.SpotReachU:0} u of the spot: the quiet time is not moved)")}, " +
                             $"{LeftoverFlame} so far)");
                    continue;
                }
                // a placed (tracked, not own) barrel blown during a stream run within SpotReachU of the spot is flame for
                // the spot, member and quiet rules (_runBlasts, _streamLastBlastTs), as an own leftover is; no verdict, no root
                var placedFlame = LeftoverOn && Stream && b.Tracked && !b.IsOwn && b.AllReadable && StreamRules.WithinSpotReach(b.Pos, HomeSpot);
                if (placedFlame)
                {
                    _placedFlame++;
                    AddRunBlast(Ms(b.Ts - _volleyStartTs), b.Pos);
                    if (b.Ts > _streamLastBlastTs)
                        _streamLastBlastTs = b.Ts;
                    // a run from the slinger that has found no ground yet: a placed barrel stood on the ground, so the run goes on from there
                    if (!b.Shot && RootIsShot && State != RunState.Watching && StreamRemoved > 0 && NoMemberGotOff())
                    {
                        _otherSpots.Clear();
                        MoveShotSpot(b.Pos, ShotRoot.NoGroundStop, $"the placed barrel {b.Label} blew there");
                    }
                }
                // the run stays active while its volley stands (Watching), so a new root is refused until it is over
                if (Stream)
                    RootLine($"ROOT refused (R3: the stream of run {RunNo} is {(State == RunState.Watching ? "still standing" : "being launched")}: " +
                             $"{VolleyMade} {(UncappedOn ? "made" : $"of {VolleyN} made")}, {_volleyStanding.Count} standing; no new root until the stream is over): {b.Label} blew, cause {b.CauseText}" +
                             (placedFlame ? $"; a placed barrel {Vector3.Distance(b.Pos, HomeSpot):0} u from the spot: counted as the run's flame (no verdict), {_placedFlame} so far" : ""));
                else if (VolleyProbe)
                    RootLine($"ROOT refused (R3: the volley of run {RunNo} is {(State == RunState.Watching ? "still standing" : "being launched")}: " +
                             $"{VolleyMade} of {VolleyN} made, {_volleyStanding.Count} standing; no new root until the volley is over): {b.Label} blew, cause {b.CauseText}");
                else
                    RootLine($"ROOT ignored: run {RunNo} is active ({b.Label} blew, cause {b.CauseText})");
                continue;
            }
            // R4
            if (b.Epoch != ctx.Epoch || b.QuestId != ctx.QuestId)
            {
                RootLine($"ROOT refused (R4: epoch {b.Epoch} quest {b.QuestId}, now epoch {ctx.Epoch} quest {ctx.QuestId}): {b.Label}");
                continue;
            }
            if (!b.Tracked)
            {
                RootLine($"ROOT refused (R4: not tracked): {b.Label}");
                continue;
            }
            // a root is only a game barrel the player placed (tracked, not own). Our own barrels (children of this or an
            // earlier run, or left when the chain was switched off) never start a run, whatever set them off. In R5 refused the usual case (0DC);
            // now that R5 accepts every cause, this is checked on its own, before R5-R8, as a plain refusal (no OFF).
            // with the stream an own leftover blown with no run active is a root like a placed barrel
            // (R5-R11 as for it, but R7 / R8 never turn the chain off for it: we made it, so a late read says nothing about the
            // player's barrel); refused only during the quest-end wind-down (its flights are being stopped)
            var leftover = b.IsOwn && LeftoverOn && !ctx.WindDown;
            if (b.IsOwn && !leftover)
            {
                RootLine($"ROOT refused (R4: own barrel{(LeftoverOn && ctx.WindDown ? " during the quest-end wind-down" : "")}, cause {b.CauseText}): {b.Label}");
                // keep the signal of odd memory as a log line only (no game call depends on these values, so no OFF).
                // st and health are left out: an own child set off at +0, before the game's +1 setup, reads them unset (test data).
                if (b.AllReadable && ChainRules.ValueProblem(b.Pos, b.Quat, b.BE4, b.BF0, b.C20, b.C08, b.F928) is { } ownVp)
                    Log("UNEXPECTED", $"UNEXPECTED own barrel {b.Label} at its blast read (refused at R4, no OFF): {ownVp}");
                continue;
            }
            if (leftover && b.OwnUnlanded is { } unlanded)
            {
                // only a barrel whose flight ended by arriving (on the ground) is a leftover root. One whose flight
                // stopped early (a frame gap, busy, StopAllFlights, health unreadable) hangs where the writes stopped: its blast would put
                // the next run's spot in the air. A log line only, no OFF
                RootLine($"ROOT refused (R4: own leftover not on the ground: its flight {unlanded}; cause {b.CauseText}, no OFF): {b.Label}");
                continue;
            }
            if (leftover && TailBlast(b) is { } tailWhy)
            {
                // the last ended run's own cascade (0DC within TailWindowMs of its end or its last tail blast, no
                // placed barrel's blast near): that run's tail, not a root. A player hit, a monster attack, a placed barrel's cascade or
                // any later blast still starts a run. Log only, no OFF
                TailRefused++;
                if (b.Ts > _tailAnchorTs)
                    _tailAnchorTs = b.Ts;   // its blast may set off the next one of the tail: the window runs on from it
                RootLine($"ROOT refused (R4: own leftover set off by the cascade of run {_tailRun} that just ended ({tailWhy}); kept as run {_tailRun}'s tail " +
                         $"(not a new run), no OFF; {TailRefused} so far): {b.Label}");
                continue;
            }
            // R5: any cause starts a run: 19F (Slinger), 262 (weapon), another site (for example
            // 0x12DB202, first taken for a monster attack; its source is still unknown after the play tests), 0DC (another barrel's
            // blast) and no scan / no L8 (unknown). The cause is logged only.
            // R6: owner = the main player (the _00 shell's +0xB70). Kept: this is the barrel's owner, not who set it off (the
            // monster-caused blasts in play read "owner main"), so it is what says "the player placed it".
            // It protects no game call: DoCreate always passes the main player as a3, read fresh.
            if (b.Owner != OwnerKind.Main)
            {
                RootLine($"ROOT refused (R6: owner {b.Owner.ToString().ToLowerInvariant()}): {b.Label}");
                continue;
            }
            // R6b: a placed barrel must also have been made for the main player (the create's a3), a second check independent of
            // the shell owner, so that another hunter's barrel never starts a run and own barrels never take another hunter's slot.
            if (!b.IsOwn && b.ByMain != true)
            {
                RootLine($"ROOT refused (R6b: made for {(b.ByMain is null ? "an unknown hunter" : "another hunter")}): {b.Label}");
                continue;
            }
            // R7: never a root (link 1 must be at blast frame + 1 on this thread, L3). the OFF forQuest stays for a 19F/262
            // root  (only those reached R7 then); for the causes newly accepted by R5 (0DC, other, unknown) nothing says
            // off-thread or late is wrong, so it is a plain refusal and the chain stays on.
            // a barrel shot with the slinger blows in its own update, which the game runs on any of its threads: its values were read
            // there, by the thread that updates it, so only a late one is refused
            if ((!b.OnUpdateThread && !b.Shot) || ctx.Frame != b.Frame + 1)
            {
                var why = !b.OnUpdateThread && !b.Shot ? "off-thread" : $"late (blast frame {b.Frame}, now {ctx.Frame})";
                var offToo = (b.Cause is BlastCause.Slinger or BlastCause.Weapon) && !b.IsOwn && !b.Shot;   // never for an own leftover or a shot one
                RootLine($"ROOT refused (R7: {why} blast, cause {b.CauseText}{(offToo ? "" : ", no OFF")}): {b.Label}");
                if (offToo)
                    ChainOff(OffClass.ForQuest, $"late or off-thread blast ({why}) of root candidate {b.Label}", ctx.Frame);
                continue;
            }
            // R12. a barrel shot with the slinger: its own values, then the run's spot (where the ground probably is). From here on it is
            // read as a barrel the hunter had placed at that spot; R8 and R11 check that one
            if (b.Shot)
            {
                var sp = ShotRoot.ValueProblem(b);
                var spots = sp is null ? ShotRoot.Spots(b.Pos, b.ShotEnd, ctx.Monsters, ctx.PlayerPos, out sp) : new List<Vector3>();
                if (spots.Count == 0)
                {
                    RootLine($"ROOT refused (R12: shot with the slinger: {sp}, no OFF): {b.Label}");
                    continue;
                }
                b = ShotRoot.AsPlaced(b, spots);
            }
            // R8. The refusal always stays (these values feed the create's a2 and our writes). It never turns the chain off: a
            // game barrel set off in its create frame, before the game's +1 setup, reads st != 8 or health != 0, and some quests
            // give placed barrels other +0xBE4 / +0xC20 values; neither must turn the chain off until the game is restarted.
            var vp = !b.AllReadable ? "values not all readable at the blast read"
                : ChainRules.ValueProblem(b.Pos, b.Quat, b.BE4, b.BF0, b.C20, b.C08, b.F928, checkBf0: false)   // +0xBF0 is R11
                  ?? (b.Health != 0f ? $"health {b.Health} at the blast read, not 0" : b.St != 8 ? $"st {b.St} at the blast read, not 8" : null);
            if (vp is not null)
            {
                // A plain refusal: nothing is created from this barrel, so the chain stays on for the next ones. In some quests the
                // game gives a placed Mega Barrel Bomb other values (+0xBE4 0xDA / 0xDB with +0xC20 1); such a barrel only starts no
                // chain.
                RootLine($"ROOT refused (R8: {vp}, cause {b.CauseText}, no OFF): {b.Label}");
                // values other than a hunter slot or a barrel blown before its setup are unexpected: one line for the
                // SharpPluginLoader log per start (no OFF)
                if (!_r8Noted && !vp.Contains("hunter slot", StringComparison.Ordinal) && !vp.Contains("+0xBE4", StringComparison.Ordinal)
                    && !vp.StartsWith("health", StringComparison.Ordinal) && !vp.StartsWith("st ", StringComparison.Ordinal))
                {
                    _r8Noted = true;
                    Log("UNEXPECTED", $"UNEXPECTED root candidate {b.Label} refused (no OFF, the chain stays on): {vp}");
                }
                continue;
            }
            // R11. +0xBF0 is the create's a2 (a floor / region index; the game passes its own unchecked). 0..15 are accepted;
            // a larger value refuses only this root: one ROOT line, no UNEXPECTED, no OFF (a 2 here was an R8 UNEXPECTED with
            // OFF forStart). Checked after R8 (a plain refusal too).
            if (b.BF0 > ChainRules.MaxBf0)
            {
                RootLine($"ROOT refused (R11: +0xBF0 0x{b.BF0:X} is not 0..{ChainRules.MaxBf0} (it would be the create's a2), cause {b.CauseText}, no OFF): {b.Label}");
                continue;
            }
            qualifying.Add(b);
        }
        // R9. two placed barrels can blow in the same frame (one hit sets off both, or a blast reaches the other: 0DC). In 
        // R5 refused the 0DC one and the other was the root; keep that: when exactly one qualifying candidate has a cause other than
        // 0DC, it is the root and each 0DC one gets a plain refusal. That one may be a blast whose cause was not identified (no scan:
        // unknown). Otherwise (two non-0DC, e.g. one monster sweep over two barrels, or only 0DC ones) all are refused, as did
        // for two 19F. Only candidates that passed R4-R8 count here (a late R7 one or an R8 one is already out).
        // own leftovers in the same frame (one slinger shot or one cascade over several): a placed barrel is preferred (the
        // own ones are refused and become the run's flame); with own ones only, the first is the root and the others its flame.
        // a barrel shot with the slinger comes after a placed one and before an own one
        var sameFrameFlame = new List<BlastRead>();
        if (qualifying.Count > 1 && qualifying.Any(q => q.IsOwn || q.Shot))
        {
            var placed = qualifying.Where(q => !q.IsOwn && !q.Shot).ToList();
            var keep = placed.Count > 0 ? placed : new List<BlastRead> { qualifying.FirstOrDefault(q => q.Shot) ?? qualifying[0] };
            foreach (var q in qualifying.Where(q => !keep.Contains(q)))
            {
                sameFrameFlame.Add(q);
                RootLine($"ROOT refused (R9: {(q.Shot ? "shot with the slinger" : "own leftover")} in the same frame as {keep[0].Label}{(keep.Count == 1 ? ", the root candidate" : "")}; " +
                         $"its flame if a run starts): {q.Label}");
            }
            qualifying = keep;
        }
        if (qualifying.Count > 1)
        {
            var primary = qualifying.Where(q => q.Cause != BlastCause.Chain).ToList();
            if (primary.Count == 1)
            {
                foreach (var q in qualifying.Where(q => q.Cause == BlastCause.Chain))
                    RootLine($"ROOT refused (R9: cause 0DC in the same frame as {primary[0].Label} (cause {primary[0].CauseText}), which is the root candidate): {q.Label}");
                qualifying = primary;
            }
        }
        if (qualifying.Count > 1)
        {
            RootLine($"ROOT refused (R9: two candidates in frame {qualifying[0].Frame}: {string.Join(", ", qualifying.Select(q => q.Label))})");
            return result;
        }
        if (qualifying.Count == 0)
            return result;
        if (Off != OffClass.None)
        {
            // a later candidate of this frame turned the chain off (R7/R8) after this one had qualified; say so
            foreach (var q in qualifying)
                RootLine($"ROOT refused (OFF in the same frame: {OffReasonText}): {q.Label}");
            return result;
        }
        var r = qualifying[0];
        // accepted
        RunNo++;
        State = RunState.LinkDue;
        Link = 1;
        Spot = r.Pos;
        RootQuat = r.Quat;
        RootKey = r.Key;
        Parent = r;
        LinksThisRun = 0;
        BlastsThisRun = 1;
        _members.Clear();
        _memberBlown.Clear();
        _members.Add(r.Key);
        _memberBlown.Add(r.Key);
        _questCbSinceRoot = false;
        ChildKey = default;
        ChildOwnNo = 0;
        ChildWritesTs = long.MaxValue;
        _p1DirDeg = double.NaN;   // P1's direction is planned anew in every run
        if (VolleyProbe)
        {
            // a new volley (its size from the number of accepted roots of this start; one VOLLEY line at the switch to 4)
            VolleyN = UncappedOn ? StreamRules.Unbounded : Stream ? StreamRules.M : VolleyRules.NFor(RunNo);   // a stream of M for every root (no count cap)
            VolleyMade = VolleyBlown = VolleyGone = 0;
            // the refills, re-throws, folded records, gaps and leftovers start anew in every run
            _refills.Clear();
            _goRefill = null;
            _rethrows.Clear();
            _ev.Clear();
            _gapLastMs = _gapPrevMs = _gapMaxBeforeLast = 0;
            _watchStartTs = 0;
            Refills = RefillSkips = Rethrows = RethrowBlown = RethrowDropped = RethrowHeld = LeftoverFlame = 0;
            RootIsLeftover = r.IsOwn;
            RootIsShot = r.Shot;
            _otherSpots.Clear();
            _otherSpots.AddRange(r.OtherSpots);
            _spotTriesLeft = ShotRoot.FirstTries(r);
            StreamRemoved = 0;
            StreamLeft = 0;
            StreamLost = 0;
            // the re-plan, the early-stray pause and the bearing bans start anew in every run (the root is not a near blast)
            _lastNearMs = double.NaN;
            _firstArrivalMs = double.NaN;
            _pauseUntilTs = long.MinValue;
            _bans.Clear();
            _retimes.Clear();
            NearBlasts = Retimes = Replans = Pauses = EarlyStrays = 0;
            _unreadableBlastLogged = false;
            // the re-anchor and homing start anew in every run (the spot is the root's)
            _anchorMs = double.NaN;
            _anchorPullMs = 0;
            _anchorName = "";
            _goPlainMs = double.NaN;
            AnchorBlasts = AnchorOtherCause = Reanchored = PullNoRoom = PullFloored = 0;
            MaxPullMs = MaxObservedLeadMs = MaxCountedLeadMs = 0;
            StopArmedInFlight = false;
            HomeSpot = r.Pos;
            _homeLastTs = 0;
            _homeFrozen = false;
            Array.Clear(_homeWhy);
            HomingFrames = HomingShifted = 0;
            HomingMovedU = HomingMaxOffsetU = HomingMaxShiftU = 0;
            _streamLastBlastTs = r.Ts;
            _streamMembers.Clear();
            _streamOrder.Clear();
            _goLeg = null;
            // the pairs start anew in every run
            _relayEndDeg = double.NaN;
            _goEndDeg = double.NaN;
            _goAnchorDeg = double.NaN;
            _pairLast = _pairLastByMiss = false;
            PairEarlyStopped = false;
            PairStopRule = "";
            MaxBe4Shared = 0;
            _runBlasts.Clear();
            _lastSpotReachMs = double.NaN;
            _placedFlame = 0;
            if (ChainRules.IsFinite(r.Pos))
            {
                _runBlasts.Add((0, r.Pos));   // the root's blast (the member rule)
                _lastSpotReachMs = 0;         // the root's blast is at the spot
            }
            // own leftovers set off in the root's frame are its flame
            foreach (var q in sameFrameFlame)
            {
                if (!q.AllReadable || !ChainRules.IsFinite(q.Pos))
                    continue;
                AddRunBlast(Math.Max(0, Ms(q.Ts - r.Ts)), q.Pos);
                if (q.IsOwn)
                    LeftoverFlame++;
                else
                    _placedFlame++;
            }
            _volleyBaseDeg = double.NaN;
            _volleyStartTs = r.Ts;
            _volleyStopText = null;
            _streamStopWhy = null;
            _goLast = false;
            StreamBlastNo = 0;
            StreamBlastWho = "";
            _volleyStanding.Clear();
            if (!Stream && RunNo == VolleyRules.RootsAtFirstN + 1)
                Log("VOLLEY", $"VOLLEY size switches from {VolleyRules.FirstN} to {VolleyRules.LaterN} barrels from root {RunNo} " +
                              $"(the first {VolleyRules.RootsAtFirstN} accepted roots of this start had {VolleyRules.FirstN})");
        }
        RunWaitMs = WaitFrom(_waits, RunNo);
        ResetLinkWait();
        _cur = new EndedRun { No = RunNo, StartTs = r.Ts, LastBlastTs = r.Ts, Blasts = 1, WaitMs = RunWaitMs };
        string? overlap = null;
        if (_prevRunNo > 0 && _prevRunLastBlastTs != 0 && Ms(r.Ts - _prevRunLastBlastTs) < OverlapMs)
            overlap = $"overlap with run {_prevRunNo} (last blast {Ms(r.Ts - _prevRunLastBlastTs):0} ms ago)";
        var player = ctx.PlayerPos is { } pp ? $"{Vector3.Distance(pp, r.Pos):0} u" : "n/a";
        Log("ROOT", $"ROOT {RunNo} accepted: {r.Label} cause {r.CauseText} owner main spot {ChainRules.V(r.Pos)} yaw {ChainRules.YawDeg(r.Quat):0.0} " +
                    $"(tilt {ChainRules.TiltDeg(r.Quat):0.00}) BE4 0x{r.BE4:X} player {player} wait {RunWaitMs:0} ms{(overlap is not null ? $" [{overlap}]" : "")}" +
                    $"{(UncappedOn ? $" stream with no count cap{(PairsOn ? $" in pairs (slots of 2, every {StreamRules.SlotStepMs:0} ms)" : "")}" : Stream ? $" stream of up to {VolleyN}{(PairsOn ? $" in pairs ({VolleyN / 2} slots of 2, every {StreamRules.SlotStepMs:0} ms)" : "")}" : VolleyProbe ? $" volley of {VolleyN}" : "")}" +
                    $"{(r.IsOwn ? " [the root is an own leftover]" : "")}{(r.Shot ? $" [shot with the slinger: it {ShotRoot.EndText(r.ShotEnd)} and blew {candidates.First(c => c.Key == r.Key).Pos.Y - r.Pos.Y:0} u above the spot, where it is read as placed" +
                    $"{(r.OtherSpots.Count > 0 ? $"; other heights to try: {string.Join(", ", r.OtherSpots.Select(o => $"{o.Y:0}"))}" : "")}]" : "")}" +
                    $"{(sameFrameFlame.Count > 0 ? $" [{sameFrameFlame.Count} other barrel(s) in the same frame are its flame]" : "")}");
        result.Accepted = true;
        result.Run = RunNo;
        result.Root = r;
        result.Overlap = overlap;
        return result;
    }

    /// <summary>Root candidates read on an area-busy frame: one capped ROOT line (R2), like every other refusal.</summary>
    public void RootRefusedBusy(IEnumerable<string> labels) => RootLine($"ROOT refused (R2: area busy): {string.Join(", ", labels)}");

    private void RootLine(string text)
    {
        if (++_rootLinesThisQuest <= MaxRootLinesPerQuest)
            Log("ROOT", text + (_rootLinesThisQuest == MaxRootLinesPerQuest ? $"; limit of {MaxRootLinesPerQuest} ROOT lines for this quest reached" : ""));
    }

    // =====================================================================
    // the link decision
    // =====================================================================

    /// <summary>
    /// Evaluates every gate of LinkDue(k) and writes one LINK line. GO moves the run to Creating and returns the frozen plan;
    /// any failure ends the run (an OFF class is applied whatever gate is reported).
    /// </summary>
    public LinkDecision EvaluateLink(LinkInputs x)
    {
        var d = new LinkDecision();
        if (State != RunState.LinkDue || Parent is null)
        {
            d.EndGate = "L1";
            d.EndText = $"L1: run {RunNo} not in LinkDue (state {State})";
            return d;
        }
        var p = Parent;
        var k = Link;
        var fails = new Dictionary<string, string>();
        var failsMore = new List<(string Gate, string Text)>();   // a gate's later texts (several L3 stops), listed in "also"
        var off = OffClass.None;
        string? offReason = null;
        void Fail(string gate, string text, OffClass cls = OffClass.None, string? offText = null)
        {
            if (!fails.ContainsKey(gate))
                fails[gate] = text;
            else
                failsMore.Add((gate, text));
            if (cls > off)
            {
                off = cls;
                offReason = offText ?? text;
            }
        }

        // L1
        if (!(ToggleOn && x.ModReady && Off == OffClass.None))
            Fail("L1", $"toggle {(ToggleOn ? "on" : "off")}, mod {(x.ModReady ? "ready" : "not ready")}, chain off {OffReasonText ?? "no"}");
        // L2
        if (!x.QuestOk)
            Fail("L2", $"quest not ok: {x.QuestWhy}");
        else if (_questCbSinceRoot)
            Fail("L2", "a quest callback came since the root");
        else if (p.Epoch != x.Epoch || p.QuestId != x.QuestId)
            Fail("L2", $"parent epoch {p.Epoch} quest {p.QuestId}, now epoch {x.Epoch} quest {x.QuestId}");
        // L12. not the 3-miss rule (the root and the members); the miss stop (StreamRules.MissStreakStop member blasts
        // in a row settled MISS) does not end the link: this link becomes the last one (planned LastArrivalStepMs after the one before)
        if (x.ThreeMisses && !Stream)
            Fail("L12", "3 misses in a row");
        var missLast = Stream && k >= 2 && k < VolleyN && x.StreamMissStop;
        // L3. the first evaluation of a link is still at the parent's blast frame + 1, 0-100 ms after its blast read (the blast
        // was read in time); while the link waits (W, floor, live cap) the later evaluations need only a later frame. The age bound of
        // the wait (ParentMaxAgeMs) is checked below with the waits.
        var ms = Ms(x.NowTs - p.Ts);
        var firstEval = !LinkWaiting;
        if (!p.OnUpdateThread && !p.Shot)   // a barrel shot with the slinger blows on any thread (R7)
            Fail("L3", "the parent's blast was read off the OnUpdate thread", OffClass.ForQuest, $"late or off-thread blast (off-thread) of member {p.Label}");
        else if (firstEval && x.Frame != p.Frame + 1)
            Fail("L3", $"late blast (blast frame {p.Frame}, now {x.Frame})", OffClass.ForQuest, $"late or off-thread blast (late, blast frame {p.Frame}, now {x.Frame}) of member {p.Label}");
        else if (!firstEval && x.Frame <= _waitFromFrame)
            Fail("L3", $"frame {x.Frame} is not after the first evaluation's frame {_waitFromFrame}");
        else if (!(ms >= 0) || (firstEval && !(ms <= LinkMaxMs)))
            Fail("L3", $"{ms:0.0} ms after the parent's blast read (need 0..{LinkMaxMs:0} at the first evaluation)");
        else if (!p.AllReadable)
            Fail("L3", "the parent's values were not all readable at its blast read");
        // L4
        // link 2 (P2) comes right after P1 is made, so its parent is still the root: the expected parent is the root
        // for both links, and the child checks below (cause, owner, +0 / setup) apply only when the parent is a child (never in the probe)
        var parentIsChild = k >= 2 && !ArcProbe && !VolleyProbe;   // in the volley too, every parent is the root
        var expected = parentIsChild ? ChildKey : RootKey;
        if (p.Key != expected)
            Fail("L4", $"the parent {p.Key} is not the expected barrel {expected}");
        // a child set off by 0x12DB202 is allowed (ChainRules.IsAllowedChildCause); any other site and Unknown still end the run
        if (parentIsChild && !ChainRules.IsAllowedChildCause(p.Cause, p.SiteRva))
            Fail("L4", $"child cause {(p.Cause == BlastCause.Other ? $"Other 0x{p.SiteRva:X}" : "Unknown")}");
        if (parentIsChild && p.Owner != OwnerKind.Main)
            Fail("L4", $"child owner {p.Owner.ToString().ToLowerInvariant()}");
        // the recognised "own child set off at +0 before the game's +1 setup, no other anomaly" (OnMemberBlast) ends
        // the run with this reason and turns the chain off for this quest only; every other UNEXPECTED below stays OFF forStart
        var preSetup = parentIsChild && _preSetup.TryGetValue(p.Key, out var preText) ? preText : null;
        if (preSetup is not null)
            Fail("L4", "child blew at +0 before setup (test data)", OffClass.ForQuest, $"{p.Label} blew at +0 before setup (test data; {preSetup})");
        // a child that blew in its own create frame reaches LinkDue before step 12 judged its setup: never create from a parent whose setup was not seen
        else if (parentIsChild && !(p.SetupAtBlastOk || x.ParentSetupOk))
            Fail("L4", "child setup not seen (not at its blast read and no +1 check passed)");
        if (p.AllReadable && preSetup is null)
        {
            var vp = ChainRules.ValueProblem(p.Pos, p.Quat, p.BE4, p.BF0, p.C20, p.C08, p.F928)
                     ?? (p.Health != 0f ? $"health {p.Health} at the blast read, not 0" : p.St != 8 ? $"st {p.St} at the blast read, not 8" : null);
            if (vp is not null)
                Fail("L4", $"UNEXPECTED {vp}", OffClass.ForStart, $"UNEXPECTED value at the blast read of {p.Label}: {vp}");
            var drift = Vector3.Distance(p.Pos, Spot);
            if (!(drift <= SpotDriftMax))
                Fail("L4", $"spot drift {drift:0.0}u");
        }
        // from S2 on the root is not re-checked (the game frees it about 0.53 s after its blast, long before the stream
        // ends; a2 is its +0xBF0 read at its blast read and the root itself is never passed to the game)
        var parentFree = Stream && k >= 2;
        if (!x.ParentVtOk && !parentFree)
            Fail("L4", $"parent vtable {x.ParentVtText}");
        // L6 removed in the player's distance from the spot never stops a chain. The position value feeds
        // no game call and no write (only this log text and the DROP lines). The player POINTER is the create's a3, so its readability
        // is checked in Plugin.DoCreate and again in CallTimeProblem (PlayerA3Problem; a refusal with no OFF, not a distance check).
        float? playerDist = x.PlayerPos is { } pp ? Vector3.Distance(pp, Spot) : null;
        // L7. "spacing too short" is no longer an END: the wait W after the parent's blast and the floor between own creates
        // are WAITs (below, after every gate). The crash guards stay ENDs.
        var spacing = LastCreateFrame == long.MinValue ? -1 : x.Frame - LastCreateFrame;
        var sinceCreateMs = LastCreateTs == long.MinValue ? double.NaN : Ms(x.NowTs - LastCreateTs);
        var waits = new List<(string Kind, string Text)>();
        if (!(ms >= RunWaitMs))
            waits.Add(("W", $"W {RunWaitMs:0} ms, {ms:0.0} ms since the parent's blast"));
        if ((spacing >= 0 && spacing < MinFramesBetweenCreates) || (!double.IsNaN(sinceCreateMs) && !(sinceCreateMs >= FloorMs)))
            waits.Add(("floor", $"floor {FloorMs:0} ms and {MinFramesBetweenCreates} frames between creates, {sinceCreateMs:0.0} ms and {spacing} frames since the last create"));
        // the arrival schedule. S(k) is planned to arrive StreamRules.PlannedArrivalMs(k) after the root's blast (ms is the
        // time since the parent = the root); its flight is that minus now and one frame (the +1 setup), clamped to 0.30..0.90 s; when it
        // would be longer than 0.90 s the launch WAITs ("schedule"). Pre-deploy every launch also waits while this run's
        // members not blown (flying, arrived or stopped) + the Standing game barrels within 1000 u of the spot + 1 > 8 ("stand"; own
        // leftovers of earlier runs and maybe-live entries are not counted there, only named), and while every tracked unblown barrel
        // (the BE4 reads) + 1 > 16 ("tracked", the BE4-sharing bound). The WAITs are bounded by the quiet rule (S2..) or the 400 ms (S1)
        // the miss stop's last link is planned LastArrivalStepMs after the one before it (the backstop S(M) is a last one too).
        // "the one before it" is the last launched member not lost before its blast (removed at setup, stopped before
        // arriving, gone), so a lost member leaves no hole; with no losses this is StreamRules.PlannedArrivalMs / LastArrivalMs
        // pairs. A relay (odd link) of the last slot (the backstop) or decided by the miss stop is planned as a last one and its
        // spread follows it as the last link (_pairLast); a spread (even link) is planned at its own relay's plan (the member just made)
        var frameMs = StreamRules.FrameMs(x.Fps);
        // a pending replacement of a member the game removed at its +1 setup goes before link k (Link stays k): planned at
        // the removed member's plan, for its slot and role. One that cannot make it with the 0.30-s flight is skipped (one STREAM line);
        // one still too far (over 0.90 s) waits in the queue while link k is evaluated
        var rf = Stream && PairsOn && Refill && k >= 2 ? NextRefill(ms, frameMs) : null;
        if (rf is not null)
            missLast = false;
        var relayLink = PairsOn && (rf is not null ? rf.Role == "RELAY" : StreamRules.IsRelay(k));
        var spreadLink = PairsOn && !relayLink;
        // a spread's own relay is the slot's relay made last that is not a replacement (a replacement made in between does not
        // stand in for it); for a spread's replacement, the slot's relay (not lost first)
        var ownRelay = rf is not null
            ? (spreadLink ? _streamOrder.LastOrDefault(m => m.Slot == rf.Slot && m.Role == "RELAY" && !m.Lost) ?? _streamOrder.LastOrDefault(m => m.Slot == rf.Slot && m.Role == "RELAY") : null)
            : spreadLink && _streamOrder.FindLast(m => !m.Refill) is { } lastReg && lastReg.Slot == StreamRules.SlotOf(k) ? lastReg : null;
        var lastLink = rf is null && (missLast || (Stream && !UncappedOn && k >= VolleyN) || (relayLink && !UncappedOn && StreamRules.RelayOfLastSlot(k, VolleyN)) || (spreadLink && _pairLast));
        var kept = Stream ? LastKept() : null;
        var arriveMs = !Stream ? double.NaN
            : rf is not null ? rf.ArriveMs
            : ownRelay is not null ? ownRelay.ArriveMs
            : PairsOn ? StreamRules.NextSlotMs(k == 1 ? null : kept?.ArriveMs, lastLink)
            : StreamRules.NextArrivalMs(k == 1 ? null : kept?.ArriveMs, lastLink);
        // the plain plan, the schedule without any re-anchor (the plain step after the plain plan of the
        // member it follows; equal to arriveMs while nothing was pulled). a spread's is its relay's
        double? keptPlain = k == 1 ? null : kept is null ? null : double.IsFinite(kept.PlainMs) ? kept.PlainMs : kept.ArriveMs;
        var plainMs = !Stream ? double.NaN
            : rf is not null ? rf.PlainMs
            : ownRelay is not null ? (double.IsFinite(ownRelay.PlainMs) ? ownRelay.PlainMs : ownRelay.ArriveMs)
            : PairsOn ? StreamRules.NextSlotMs(keptPlain, lastLink)
            : StreamRules.NextArrivalMs(keptPlain, lastLink);
        var plainNoLoss = PairsOn
            ? (lastLink && StreamRules.SlotOf(k) >= 2 ? StreamRules.SlotArrivalMs(StreamRules.SlotOf(k) - 1) + StreamRules.LastArrivalStepMs : StreamRules.SlotArrivalMs(StreamRules.SlotOf(k)))
            : lastLink ? StreamRules.LastArrivalMs(k) : StreamRules.StepArrivalMs(k);
        var shifted = Stream && k >= 2 && StreamLost > 0 && ownRelay is null && rf is null && plainMs != plainNoLoss;
        // the re-plan. After a member near blast this link arrives at most ArrivalStepMs after the later of that blast and the
        // latest member still on its way (ReplanNextMs); a plan too close for MinFlightS is the arrival the clamped 0.30-s flight gives
        // (EffectiveArrivalMs), so the planned arrival is what a launch now really gives. Never later than the plain plan.
        // the re-anchor. Once a chain blast near the spot came more than 150 ms before its member's plain plan (the
        // anchor, StreamAfterMemberBlast), this link is wanted at its plain plan less the anchor's pull, at least 35 ms after the member
        // it follows. The plan
        // follows the latest anchor only: no pull is inherited from the member it follows (the plain step after a pulled member), so
        // with a smaller pull, or with no room under the live, stand and tracked caps for one more after this link
        // (StreamRules.PullHeadroom; counted in PullNoRoom), the link goes back toward (or to) its plain plan, later than the plain step
        // after that member. As the re-plan, a plan too close for MinFlightS is the arrival a launch now gives (EffectiveArrivalMs).
        // Never later than the plain plan
        var baseArriveMs = arriveMs;
        var replanned = false;
        var reanchored = false;
        var noRoom = false;
        var floored = false;
        var liveNow = x.OwnBlown + x.OwnStanding + x.Foreign + x.Maybe;
        var standRun = Stream ? StreamStandCount() : 0;
        var onWay = Stream ? OnWayMembers().ToList() : new List<StreamMember>();
        if (Stream && k >= 2 && ownRelay is null && rf is null)   // a spread copies its relay's plan (nothing to re-plan); a refill keeps its slot's
        {
            var latestOnWay = onWay.Count > 0 ? onWay.Max(m => m.ArriveMs) : (double?)null;
            var wantRe = baseArriveMs;
            if (Reanchor)
            {
                wantRe = plainMs;
                if (double.IsFinite(_anchorMs) && StreamRules.AnchoredArrivalMs(plainMs, _anchorPullMs, kept?.ArriveMs ?? double.NaN, lastLink) is var anchored &&
                    anchored < plainMs)
                {
                    if (StreamRules.PullHeadroom(liveNow, standRun, x.GameStandingNear, x.Be4Reads.Count))
                        wantRe = anchored;
                    else
                        noRoom = true;
                }
            }
            var wantRp = ReplanPending ? StreamRules.ReplanNextMs(baseArriveMs, latestOnWay, _lastNearMs, lastLink) : double.PositiveInfinity;
            var re = Math.Min(wantRe, wantRp);
            if (re > baseArriveMs)
                arriveMs = re;   // a pull of the member followed is not inherited (later, at most the plain plan)
            else if (re < baseArriveMs && StreamRules.EffectiveArrivalMs(re, ms, frameMs) is var eff && eff < baseArriveMs)
            {
                arriveMs = eff;
                replanned = wantRp < baseArriveMs && wantRp <= wantRe;
            }
            reanchored = Reanchor && !replanned && arriveMs < plainMs;
            // a plan earlier than the plain one never gives a flight shorter than ReanchorMinFlightS from now (its
            // start 1500 u out or more, out of the cascade's reach): later up to the plain plan when it would (a launch that waited
            // under a cap included)
            if (Reanchor && arriveMs < plainMs && StreamRules.PullFloorMs(ms, frameMs) is var floorMs && arriveMs < floorMs)
            {
                arriveMs = Math.Min(plainMs, floorMs);
                floored = true;
                reanchored = !replanned && arriveMs < plainMs;
            }
        }
        var pullMs = Stream && double.IsFinite(plainMs) && arriveMs < plainMs ? plainMs - arriveMs : 0;
        var rawFlightS = Stream ? StreamRules.RawFlightAt(arriveMs, ms, frameMs) : double.NaN;
        var flightS = Stream ? StreamRules.FlightFor(rawFlightS) : double.NaN;
        if (Stream && StreamRules.ScheduleWait(rawFlightS))
            waits.Add(("schedule", $"schedule: planned arrival +{arriveMs:0} ms, a launch now would fly {rawFlightS:0.000} s > {StreamRules.MaxFlightS:0.00} s"));
        // the early-stray pause (a member blown at its start right after its create; StreamAfterMemberBlast)
        if (Stream && x.NowTs < _pauseUntilTs)
            waits.Add(("pause", $"pause: a member blew at its start right after its create; no launch before +{Ms(_pauseUntilTs - _volleyStartTs):0} ms"));
        // the caps in force (doubled with pairs)
        if (Stream && StreamRules.StandCapWait(standRun, x.GameStandingNear, PairsOn))
            waits.Add(("stand", $"stand cap: {standRun} of this run's barrels + {x.GameStandingNear} game barrels within {StreamRules.NearSpotU:0} u + 1 > " +
                                $"{StreamRules.StandCapFor(PairsOn)} (own leftovers from earlier runs {x.OwnLeftovers}, not counted)"));
        // with pairs this is the BE4 share cap (16): the tracked unblown barrels that hold one of the root slot's two +0xBE4 values
        // (or whose value could not be read); other hunters' barrels hold other values and do not count
        var shared = PairsOn ? x.Be4Reads.Count(r => r.Be4 is not { } v || (v | 1u) == (p.BE4 | 1u)) : x.Be4Reads.Count;
        if (Stream && PairsOn)
            MaxBe4Shared = Math.Max(MaxBe4Shared, shared);
        if (Stream && StreamRules.TrackedCapWait(shared, PairsOn))
            waits.Add(("tracked", PairsOn
                ? $"BE4 share cap: {shared} tracked unblown barrels (own and game) sharing the root slot's two BE4 values + 1 > {StreamRules.TrackedCapFor(PairsOn)} " +
                  $"(own leftovers from earlier runs {x.OwnLeftovers}, counted)"
                : $"tracked cap: {x.Be4Reads.Count} tracked unblown barrels + 1 > {StreamRules.TrackedCapFor(PairsOn)} (own leftovers from earlier runs {x.OwnLeftovers})"));
        // pre-deploy a member that arrived and has stood unblown for over BrokenAfterMs means the
        // cascade is broken: no more launches in this run (no OFF; the barrels already out are watched). with pairs a slot is
        // broken (all its made members not lost arrived and stand over 350 ms; BrokenSlot); the early slot rule comes after it
        if (Stream && !PairsOn && BrokenMember(x.NowTs) is { } broken)
            Fail("L3", $"stream: {broken.Name} {broken.Label} arrived {Ms(x.NowTs - _volleyStartTs) - broken.ArrivedMs:0} ms ago and stands unblown " +
                       $"(cascade broken, over {StreamRules.BrokenAfterMs:0} ms); no more launches in this run");
        // which pair rule wrote L3 (PairEarlyStopped / PairStopRule are set below only when L3 is the end gate and
        // its text is that rule's: Fail keeps the first text of a gate)
        string? pairRule = null, pairText = null;
        if (PairsOn && BrokenSlot(x.NowTs) is { } bslot)
        {
            pairRule = "slot";
            pairText = $"stream: slot {bslot.Slot} ({string.Join(", ", _streamOrder.Where(m => m.Slot == bslot.Slot && !m.Lost).Select(m => $"{m.Name} {m.Label} {m.Role}"))}) " +
                       $"arrived and stands unblown, the first {Ms(x.NowTs - _volleyStartTs) - bslot.FirstArrivedMs:0} ms ago (cascade broken, over {StreamRules.BrokenAfterMs:0} ms); " +
                       $"no more launches in this run";
        }
        else if (PairsOn && EarlySlot(x.NowTs) is { } eslot)
        {
            pairRule = "early";
            pairText = $"stream: slot {eslot.Slot} ({string.Join(", ", _streamOrder.Where(m => m.Slot == eslot.Slot && !m.Lost).Select(m => $"{m.Name} {m.Label} {m.Role}"))}) " +
                       $"arrived and stands unblown {Ms(x.NowTs - _volleyStartTs) - eslot.ArriveMs:0} ms past its planned arrival +{eslot.ArriveMs:0} ms with no blast of the run " +
                       $"for {Ms(x.NowTs - _streamLastBlastTs):0} ms (the early slot rule: {StreamRules.PairEarlyGraceMs:0} ms past the plan, no blast for more than " +
                       $"{StreamRules.PairQuietMs:0} ms); no more launches in this run";
        }
        else if (PairsOn && MemberStood(x.NowTs, out var sinceReach) is { } mstood)
        {
            pairRule = "member";
            pairText = $"stream: {mstood.Name} {mstood.Label} {mstood.Role} of slot {mstood.Slot} arrived {Ms(x.NowTs - _volleyStartTs) - mstood.FirstArrivedMs:0} ms ago and stands " +
                       $"unblown{(mstood.Rethrows > 0 ? $" (re-thrown {mstood.Rethrows}x since)" : "")} with no blast of the run within {StreamRules.MemberReachU:0} u of its landing point for " +
                       $"{GapText(sinceReach, ms)} (the member rule: over {StreamRules.MemberStandMs:0} ms standing, no blast in reach " +
                       $"for more than {StreamRules.MemberQuietMs:0} ms); no more launches in this run";
        }
        else if (PairsOn && SpotStop && AnyUnblownLaunched() && SinceSpotBlastMs(ms) is var sinceSpot &&
                 StreamRules.SpotStopRule(true, ms, sinceSpot))
        {
            // the spot rule. No blast of the run within SpotReachU of the spot for over SpotQuietMs while a launched member is
            // not blown: the flame near the spot is gone, so no more launches (a member still flying may yet blow; it is watched)
            pairRule = "spot";
            pairText = $"stream: no blast of the run within {StreamRules.SpotReachU:0} u of the spot {ChainRules.V(HomeSpot)} for " +
                       $"{GapText(sinceSpot, ms, _lastSpotReachMs)} while a launched member is not blown (the spot rule: over " +
                       $"{StreamRules.SpotQuietMs:0} ms, from +{StreamRules.SpotArmMs:0} ms); the flame near the spot is gone, no more launches in this run";
        }
        if (pairText is not null)
            Fail("L3", pairText);
        var quietMs = Ms(x.NowTs - _streamLastBlastTs);
        // no count cap with the stream: the 300-link guard, the stream size and the own-create cap apply to the older modes only
        if (LinksThisRun >= MaxLinksPerRun && !UncappedOn)
            Fail("L7", $"crash guard {MaxLinksPerRun} links");
        // two links per run (OnCreateResult ends the run after P2); this is only a backstop
        if (ArcProbe && k > ArcRules.Legs)
            Fail("L7", $"arc probe: no link after P{ArcRules.Legs}");
        // VolleyN links per run (OnCreateResult goes to Watching after the last); this is only a backstop
        if (Stream && !UncappedOn && k > VolleyN)
            Fail("L7", $"stream: no link after S{VolleyN}");
        else if (VolleyProbe && k > VolleyN)
            Fail("L7", $"volley probe: no link after V{VolleyN}");
        // the per-start own-create cap is a normal end of the launching (L3, no OFF; the barrels already out are
        // watched and finish their flights) and no root is accepted after it (R1, CreateCapReached). DoCreate's OffStart stays a backstop.
        if (CreateCapReached)
            Fail("L3", $"the own-create cap: {OwnCreatesThisStart} own creates this start (cap {MaxOwnCreatesPerStart}); no more launches and no new roots " +
                       $"in this game start (no OFF; the barrels already out finish)");
        // the stop rule. After a near blast, nothing arrives within StopAfterMs of the latest one (no member on its way and not
        // this link, at the arrival a launch now gives): the cascade cannot go on, no more launches in this run (no OFF). Armed by a
        // member near blast at or after the run's first arrival (StreamRules.StopNearMs: not in the ramp-up), and
        // from the root's blast while no member near blast has happened, once a member launched in the run is past its planned arrival:
        // the root then counts as the latest near blast for this rule only (never for the re-plan). A member that arrived and stands unblown for less than BrokenAfterMs counts with its
        // arrival time (StreamRules.EarliestArrivalMs): it may still be set off, and the 350-ms cascade-broken rule above judges it.
        // it comes after the cascade-broken rule and the create cap, so when several L3 stops hold the LINK names them in that
        // order (Fail keeps the first text of a gate). the plans it compares (the members on their way, this link) are the
        // re-anchored ones, so it forecasts from where the actual blasts put the schedule. it is also armed
        // by a member near blast before the first arrival (in flight, the ramp-up included) once the earliest member not blown, not lost,
        // is past its planned arrival with no near blast since that plan (StreamRules.StopNearMs with unblownPastPlanMs)
        var earliestOnWay = onWay.Count > 0 ? onWay.Min(m => m.ArriveMs) : double.NaN;
        var freshArrivedMs = _streamOrder.Where(m => m.Phase == MemberPhase.Arrived && m.Outcome.Length == 0 && !m.Lost && double.IsFinite(m.ArrivedMs) &&
                                                     !StreamRules.CascadeBroken(ms - m.ArrivedMs))
                                         .Select(m => m.ArrivedMs).DefaultIfEmpty(double.NaN).Min();
        var earliestMs = StreamRules.EarliestArrivalMs(earliestOnWay, freshArrivedMs);
        var nextEffMs = Stream ? StreamRules.EffectiveArrivalMs(arriveMs, ms, frameMs) : double.NaN;
        var pastPlan = Stream ? _streamOrder.Where(m => double.IsFinite(m.ArriveMs) && m.ArriveMs < ms).OrderBy(m => m.ArriveMs).FirstOrDefault() : null;
        var unblownPast = Stream ? _streamOrder.Where(m => m.Outcome.Length == 0 && !m.Lost && double.IsFinite(m.ArriveMs) && m.ArriveMs < ms).OrderBy(m => m.ArriveMs).FirstOrDefault() : null;
        var stopNearMs = StreamRules.StopNearMs(_lastNearMs, _firstArrivalMs, pastPlan is not null, StopFromRoot, unblownPast?.ArriveMs ?? double.NaN, StopFromFlight);
        if (Stream && k >= 2 && StreamRules.ReplanStop(stopNearMs, earliestMs, nextEffMs))
        {
            var oldArmed = StreamRules.StopNearMs(_lastNearMs, _firstArrivalMs, pastPlan is not null, StopFromRoot);
            if (!double.IsFinite(oldArmed))
                StopArmedInFlight = true;
            var armedBy = double.IsFinite(StreamRules.StopNearMs(_lastNearMs, _firstArrivalMs))
                ? $"a member near blast after the first arrival +{_firstArrivalMs:0} ms"
                : double.IsFinite(oldArmed)
                    ? $"the root's blast, no member near blast yet, {pastPlan?.Name} is past its planned arrival +{pastPlan?.ArriveMs:0} ms"
                    : $"a member near blast in flight, {unblownPast?.Name} not blown and past its planned arrival +{unblownPast?.ArriveMs:0} ms with no near blast since";
            Fail("L3", $"stream: nothing arrives within {StreamRules.StopAfterMs:0} ms of the latest near blast (+{stopNearMs:0} ms, {armedBy}): " +
                       $"{(onWay.Count > 0 ? $"the earliest member on its way arrives +{earliestOnWay:0} ms" : "no member on its way")}" +
                       $"{(double.IsFinite(freshArrivedMs) ? $", a member standing since +{freshArrivedMs:0} ms" : ", no member arrived within the last " + $"{StreamRules.BrokenAfterMs:0} ms")}, S{k} " +
                       $"{(StreamRules.ScheduleWait(rawFlightS) ? "is planned" : "launched now would arrive")} +{nextEffMs:0} ms; no more launches in this run");
        }
        // L8
        var live = x.OwnBlown + x.OwnStanding + x.Foreign + x.Maybe;
        d.Live = live;
        // LiveCap (MaxLivePairs 24 with pairs, else MaxLive 12)
        var liveCap = LiveCap;
        if (x.OwnBlown + x.OwnStanding > liveCap)
            Fail("L8", $"own live {x.OwnBlown + x.OwnStanding} over {liveCap}", OffClass.ForStart, $"own live barrels {x.OwnBlown + x.OwnStanding} over {liveCap} at link {RunNo}.{k}");
        else if (live + 1 > liveCap)
        {
            // the cap waits for room (the game frees each blown barrel ~0.53 s after its blast); never a create while live >= 12
            waits.Add(("cap", $"live cap: {live} + 1 > {liveCap} (own {x.OwnBlown + x.OwnStanding}, foreign {x.Foreign}, maybe {x.Maybe})"));
        }
        // the bound of every wait. A delayed create never comes later than ParentMaxAgeMs after the parent's blast read (the game
        // frees a blown barrel ~0.53 s after its blast, and the parent is re-checked right before the call). Past it: END, with L8 when
        // the live cap is what we are waiting for, else L3.
        // from S2 on the bound is the quiet rule instead: no blast of the run (the root or a member) for QuietS ends the
        // launching (no OFF; the barrels already out are watched)
        if (parentFree)
        {
            if (StreamRules.QuietStop(quietMs, ms))
                Fail("L3", $"stream: no blast for {quietMs:0} ms (quiet limit {StreamRules.QuietS * 1000:0} ms, not before +{StreamRules.QuietNotBeforeSinceRootMs:0} ms); " +
                           $"no more launches in this run" +
                           $"{(waits.Count > 0 ? $" (was waiting: {string.Join("; ", waits.Select(w => w.Text))})" : "")}");
        }
        else if (!(ms <= ParentMaxAgeMs))
        {
            if (waits.Any(w => w.Kind == "cap"))
                Fail("L8", $"live {live} still at the cap of {liveCap} after waiting {ms:0} ms since the parent's blast (bound {ParentMaxAgeMs:0} ms; " +
                           $"own {x.OwnBlown + x.OwnStanding}, foreign {x.Foreign}, maybe {x.Maybe})");
            else
                Fail("L3", $"the parent's blast was read {ms:0.0} ms ago, over the bound of {ParentMaxAgeMs:0} ms" +
                           $"{(waits.Count > 0 ? $" (still waiting: {string.Join("; ", waits.Select(w => w.Text))})" : "")}");
        }
        // L9
        if (x.FreeEntries <= 0)
            Fail("L9", "track table full");
        // L10
        if (!x.CreateKnown || !x.AddUnitKnown)
            Fail("L10", $"create {(x.CreateKnown ? "known" : "unknown")}, AddUnit globals {(x.AddUnitKnown ? "known" : "unknown")}");
        if (!x.Foreground)
            Fail("L10", $"game window not in front ({x.ForegroundText})");
        // L11
        // the relaxed rule (alternating the root slot's two values, sharing allowed up to VolleyN standing); else the BE4 rule
        string be4Note;
        string? be4Problem;
        var be4 = Stream
            ? StreamRules.Be4(p.BE4, rf?.K ?? k, x.Be4Reads, out be4Note, out be4Problem, PairsOn)   // the count is the stand-cap WAIT above, never an L11 end
            : VolleyProbe
            ? VolleyRules.Be4(p.BE4, k, VolleyN, x.Be4Reads, out be4Note, out be4Problem)
            : ChainRules.ChooseBe4(p.BE4, x.Be4Reads, out be4Note, out be4Problem);
        // the plan position (the 12 writes put the barrel there) is the flight's start point, not the spot
        ArcLeg? arc = null;
        string? arcProblem = null;
        var pairEndDeg = double.NaN;   // the end bearing a pair member takes
        if (ArcProbe && k <= ArcRules.Legs)
            arc = ArcRules.Leg(k, Spot, x.Frame, _p1DirDeg, out arcProblem);
        else if (PairsOn && rf is not null)
        {
            // the replacement: a relay keeps the removed relay's end bearing (its sweep moves off the bans), a spread turns
            // from its slot's relay as any spread (off the bans, now with the removed one's start bearing)
            var slotRelayDeg = ownRelay?.EndDeg ?? double.NaN;
            arc = StreamRules.PairLeg(rf.K, VolleyN, HomeSpot, x.Frame, double.NaN, relayLink ? _relayEndDeg : slotRelayDeg, flightS, arriveMs, out arcProblem,
                out pairEndDeg, _bans, relayLink ? rf.EndDeg : double.NaN);
            if (arc is { } ra)
                arc = ra with { Name = $"S{rf.K}r{rf.Try}", Role = $"{ra.Role}; the replacement ({rf.Try} of at most {StreamRules.MaxRefillTries}) of {rf.Of}, removed by the game" };
            _goAnchorDeg = double.NaN;
        }
        else if (PairsOn && k <= VolleyN)
        {
            // a relay turns from its anchor (the previous slot's relay, or its spread when that relay was lost)
            var anchorDeg = _relayEndDeg;
            if (relayLink && StreamRules.SlotOf(k) >= 2)
            {
                var pj = StreamRules.SlotOf(k) - 1;
                var pr = _streamOrder.LastOrDefault(m => m.Slot == pj && m.Role == "RELAY");
                var ps = _streamOrder.LastOrDefault(m => m.Slot == pj && m.Role == "SPREAD");
                var a = StreamRules.RelayAnchorDeg(pr?.EndDeg ?? double.NaN, pr is null || pr.Lost, ps?.EndDeg ?? double.NaN, ps is null || ps.Lost);
                if (double.IsFinite(a))
                    anchorDeg = a;
            }
            _goAnchorDeg = relayLink && StreamRules.SlotOf(k) >= 2 ? anchorDeg : double.NaN;
            arc = StreamRules.PairLeg(k, VolleyN, HomeSpot, x.Frame, anchorDeg, _relayEndDeg, flightS, arriveMs, out arcProblem, out pairEndDeg, _bans);   // the pair member's spiral
        }
        else if (Stream && k <= VolleyN)
            arc = StreamRules.Leg(k, VolleyN, HomeSpot, x.Frame, _volleyBaseDeg, flightS, arriveMs, out arcProblem, _bans);   // the spiral of stream barrel k (+ the bearing bans; around the homing spot)
        else if (VolleyProbe && k <= VolleyN)
            arc = VolleyRules.Leg(k, VolleyN, Spot, x.Frame, _volleyBaseDeg, out arcProblem);   // the same, for the volley
        var planPos = arc is { } al ? al.Start : Spot;
        var plan = new ChainPlan(rf is not null ? $"r{RunNo}.{rf.K}r{rf.Try}" : $"r{RunNo}.{k}", RunNo, rf?.K ?? k, planPos, RootQuat, be4 ?? ChainRules.OppositeBe4(p.BE4), p.BF0, p.C20, p.Key, p.Label, p.Frame, p.Ts, x.Frame,
            be4Note) { WaitMs = RunWaitMs, Arc = arc, ParentFree = parentFree };
        if (be4Problem is not null)
        {
            // the rule is unchanged; the refusal says plainly why (P1 still standing while it flies, so one more
            // standing barrel holds the other BE4 value and P2 cannot be made; two leftovers stop P1 already)
            if (ArcProbe && arc is { } bl && be4Problem.StartsWith("BE4 both"))
                Fail("L11", $"{bl.Name} not made: another barrel is still standing (BE4 both in use) - place one barrel at a time ({be4Problem})");
            else if (VolleyProbe && be4Problem.StartsWith("volley:"))
                Fail("L11", $"V{k} not made: too many barrels standing for the volley of {VolleyN} ({be4Problem})");
            else
                Fail("L11", be4Problem);
        }
        else if (arcProblem is not null && Stream)
            Fail("L11", $"stream: {arcProblem}");
        else if (arcProblem is not null && VolleyProbe)
            Fail("L11", $"volley probe: {arcProblem}");
        else if (arcProblem is not null)
            Fail("L11", $"arc probe: {arcProblem}");
        else if (plan.Problem is not null)
            Fail("L11", $"plan {plan.Problem}");
        // L13. Pre-deploy for a stream link a game barrel create in flight or just run is a WAIT ("race", bounded by the quiet rule, for S1 by
        // ParentMaxAgeMs); DoCreate's CreateRaceNow / LastCallProblem re-check right before the call is unchanged. S1 waits too (it ended the
        // run before): a barrel shot with the slinger (SlingerMegaBarrel) is often made just when the shot sets off a placed one.
        if (x.InFlight != 0 || x.ForeignCreateRecent || !x.QueueEmpty)
        {
            var raceText = $"a game barrel create is in flight or just ran (in flight {x.InFlight}, foreign create this or previous frame {(x.ForeignCreateRecent ? "yes" : "no")}, queue {(x.QueueEmpty ? "empty" : "not empty")})";
            if (Stream)
                waits.Add(("race", raceText));
            else
                Fail("L13", raceText);
        }

        var first = GateOrder.FirstOrDefault(fails.ContainsKey);
        var sb = new StringBuilder();
        var playerText = playerDist is { } pd ? $"{pd:0} u" : "n/a";
        sb.Append($"LINK {RunNo}.{k} request f={x.Frame} (+{ms:0.0} ms after parent) parent {p.Label} {p.Key} cause {p.CauseText} player {playerText} ");
        sb.Append($"live {live} (own {x.OwnBlown + x.OwnStanding}, foreign {x.Foreign}, maybe {x.Maybe}) {x.StreakText} ");
        sb.Append($"spacing {(spacing >= 0 ? spacing.ToString() : "n/a")} frames fps {x.Fps:0} census {x.CensusUs:0} us BE4 0x{plan.BE4:X} {be4Note}");
        sb.Append($" wait {RunWaitMs:0} ms{(firstEval ? "" : $" (waited {x.Frame - _waitFromFrame} frames)")}");
        // the flight, and what had to change for it (written in every LINK line of the probe)
        if (arc is { } sleg && Stream)
            sb.Append($" stream {sleg.Text} ({(rf is not null ? $"{sleg.Name}, the replacement of {rf.Of} for slot {rf.Slot}, before S{k}" : UncappedOn ? $"S{k}, no count cap" : $"S{k} of up to {VolleyN}")}) [plan position = the start point, not the spot; own barrels may share BE4 while standing, " +
                      $"up to {StreamRules.StandCapFor(PairsOn)} of this run and game barrels near the spot standing and {StreamRules.TrackedCapFor(PairsOn)} tracked" +
                      $"{(PairsOn ? " sharing the two BE4 values (the BE4 share cap)" : "")} (waits)" +
                      $"{(ownRelay is not null ? $"; with its relay {ownRelay.Name} {ownRelay.Label} (same planned arrival)" : "")}" +
                      $"; flight from the schedule: planned arrival +{arriveMs:0} ms, raw flight {rawFlightS:0.000} s clamped to {StreamRules.MinFlightS:0.00}..{StreamRules.MaxFlightS:0.00}" +
                      $"{(k >= 2 ? $"; no wait for a blast; the parent stays the root but is not re-checked " +
                                   $"(the game may have freed it; a2 is its +0xBF0 read at its blast), so the L4 child checks do not apply; launching stops after " +
                                   $"{StreamRules.QuietS:0.0} s without a blast of the run (not before +{StreamRules.QuietNotBeforeSinceRootMs:0} ms)" : "")}" +
                      $"{(missLast && ownRelay is not null ? $"; the miss stop: {StreamRules.MissStopFor(PairsOn)} member blasts in a row missed ({x.StreakText}), so S{k} (its slot's spread) is the last" :
                          missLast ? $"; the miss stop: {StreamRules.MissStopFor(PairsOn)} member blasts in a row missed ({x.StreakText}), so S{k} is the last{(relayLink ? " slot's relay (its spread follows)" : "")}, planned " +
                                     $"{StreamRules.LastArrivalStepMs:0} ms after {AfterName(kept, k)}" :
                          spreadLink && lastLink ? $"; S{k} is the spread of the last slot (the last link)" :
                          relayLink && lastLink ? $"; the backstop: S{k} is the relay of the last slot (its spread follows), planned {StreamRules.LastArrivalStepMs:0} ms after {AfterName(kept, k)}" :
                          Stream && !UncappedOn && k >= VolleyN ? $"; the backstop: S{k} is the last, planned {StreamRules.LastArrivalStepMs:0} ms after {AfterName(kept, k)}" : "")}" +
                      $"{(shifted ? $"; schedule closed up: {StreamLost} member{(StreamLost == 1 ? "" : "s")} of this run lost before the blast, so S{k} is planned " +
                                    $"{(lastLink ? StreamRules.LastArrivalStepMs : PairsOn ? StreamRules.SlotStepMs : StreamRules.ArrivalStepMs):0} ms after {AfterName(kept, k)} (+{kept?.ArriveMs ?? double.NaN:0} ms), the last member not lost" : "")}" +
                      $"{(replanned ? $"; re-planned after the near blast at +{_lastNearMs:0} ms: +{arriveMs:0} instead of +{baseArriveMs:0} ms " +
                                      $"({onWay.Count} member{(onWay.Count == 1 ? "" : "s")} on {(onWay.Count == 1 ? "its" : "their")} way" +
                                      $"{(onWay.Count > 0 ? $", the latest +{onWay.Max(m => m.ArriveMs):0} ms" : "")})" : "")}" +
                      $"{(reanchored ? $"; re-anchored to the actual blasts: +{arriveMs:0} instead of +{baseArriveMs:0} ms (plain +{plainMs:0} ms; the anchor {_anchorName} " +
                                       $"blew +{_anchorMs:0} ms, pull {_anchorPullMs:0} ms)" : "")}" +
                      $"{(floored ? $"; kept to a {StreamRules.ReanchorMinFlightS:0.0}-s flight: +{arriveMs:0} ms (plain +{plainMs:0} ms)" : "")}" +
                      $"{(noRoom ? $"; not re-anchored: no room under the caps for one more (live {liveNow}, stand {standRun} + {x.GameStandingNear}, tracked {x.Be4Reads.Count})" : "")}" +
                      $"{(Homing && StreamRules.HorizDist(HomeSpot, Spot) >= 1f ? $"; homing: the spot is {StreamRules.HorizDist(HomeSpot, Spot):0} u from the root's at {ChainRules.V(HomeSpot)}" : "")}" +
                      $"{BanText(k, flightS)}]");
        else if (arc is { } vleg && VolleyProbe)
            sb.Append($" volley probe {vleg.Text} (V{k} of {VolleyN}) [adapted: plan position = the start point, not the spot; own barrels may share BE4 " +
                      $"while standing, up to {VolleyN}" +
                      $"{(k >= 2 ? $"; due right after V{k - 1} was made (no wait for a blast), parent stays the root, so the L4 child checks (cause, owner, setup) do not apply and L3's first-evaluation timing counts from V{k - 1}'s create frame" : "")}]");
        else if (arc is { } leg)
            sb.Append($" arc probe {leg.Text} [adapted: plan position = the start point, not the spot" +
                      $"{(k >= 2 ? "; due right after P1 was made (no wait for P1's blast), parent stays the root, so the L4 child checks (cause, owner, setup) do not apply and L3's first-evaluation timing counts from P1's create frame" : "")}]");
        if (first is null && waits.Count > 0)
        {
            // WAIT. Nothing failed, but W, the floor or the live cap is not met yet: the run stays LinkDue and the link is evaluated
            // again, with fresh inputs, at the next OnUpdate. One LINK line at the first WAIT and when a new reason appears (for example
            // the live cap after W); a reason that goes away writes nothing (the GO line comes next).
            var key = string.Join("+", waits.Select(w => w.Kind));
            d.Wait = true;
            d.WaitText = string.Join("; ", waits.Select(w => w.Text));
            var before = (_waitKey ?? "").Split('+');
            if (firstEval || waits.Any(w => !before.Contains(w.Kind)))
            {
                sb.Append($" -> WAIT ({d.WaitText})");
                d.Line = sb.ToString();
                Log("LINK", d.Line);
            }
            if (firstEval)
                _waitFromFrame = x.Frame;
            LinkWaiting = true;
            _waitKey = key;
            if (waits.Any(w => w.Kind == "cap") && !_capWaitedThisLink)
            {
                _capWaitedThisLink = true;
                if (_cur is not null)
                    _cur.CapWaitLinks++;
            }
            if (waits.Any(w => w.Kind is "stand" or "tracked") && !_standWaitedThisLink)
            {
                _standWaitedThisLink = true;   // links that waited for the stand cap (the RUN line)
                if (_cur is not null)
                    _cur.StandWaitLinks++;
            }
            d.Live = live;
            return d;
        }
        if (first is null)
        {
            sb.Append(" -> GO");
            d.Go = true;
            d.Plan = plan;
            _goLeg = arc;   // the member record is made from it when the create comes back made
            _goRefill = rf;   // a replacement (OnCreateResult makes its record and keeps Link)
            if (rf is not null)
                _refills.Remove(rf);
            _goLast = lastLink;   // the last link (the miss stop or the backstop)
            _goLastByMiss = rf is null && (missLast || (spreadLink && _pairLastByMiss));   // never a replacement   // the spread after a relay made last by the miss stop
            _goEndDeg = pairEndDeg;   // the end bearing it takes (its member record; a relay's becomes _relayEndDeg when made)
            _goAfter = AfterName(kept, k);   // the member it is planned after (for the watching text)
            if (replanned)
                Replans++;
            // its plain plan (for its member record: PlainMs, PullMs); the links that went without the wanted pull
            // (no room under the caps) or kept to a 0.6-s flight
            _goPlainMs = plainMs;
            if (noRoom)
                PullNoRoom++;
            if (floored)
                PullFloored++;
            if (VolleyProbe && arc is { Link: 1 } v1)
                _volleyBaseDeg = v1.DirDeg;   // V2..VN are spread from this
            else if (arc is { Link: 1 } p1)
                _p1DirDeg = p1.DirDeg;   // P2's direction is chosen at least 90 degrees from this
            State = RunState.Creating;
            ResetLinkWait();
            if (_cur is not null)
                _cur.PeakLive = Math.Max(_cur.PeakLive, live + 1);
        }
        else
        {
            d.EndGate = first;
            d.EndText = $"{first}: {fails[first]}";
            // a pair stop rule ended the launching only when its L3 is the end gate (its text the gate's first)
            if (first == "L3" && pairRule is not null && fails[first] == pairText)
            {
                PairStopRule = pairRule;
                PairEarlyStopped = pairRule == "early";
            }
            d.Also = GateOrder.Where(fails.ContainsKey)
                              .SelectMany(g => (g == first ? Enumerable.Empty<string>() : new[] { $"{g}: {fails[g]}" })
                                               .Concat(failsMore.Where(f => f.Gate == g).Select(f => $"{g}: {f.Text}")))
                              .ToList();
            sb.Append($" -> END ({d.EndText})");
            if (d.Also.Count > 0)
                sb.Append($" [also {string.Join("; ", d.Also)}]");
        }
        d.Off = off;
        d.OffReason = offReason;
        d.Line = sb.ToString();
        Log("LINK", d.Line);
        if (!d.Go)
        {
            // the run ends with the reported gate's reason, then the OFF class (if any) is applied. with no OFF
            // and at least one volley barrel made, only the creates stop; the run watches the barrels it made (R3 keeps refusing roots)
            if (RunActive && VolleyProbe && off == OffClass.None && VolleyMade > 0)
                EnterWatching($"the creates stopped at link {RunNo}.{k} ({d.EndText})", x.Frame);
            else if (RunActive)
                End(d.EndText!, dropAll: false, x.Frame);
            if (off != OffClass.None)
                ChainOff(off, offReason!, x.Frame);
        }
        return d;
    }

    /// <summary>
    /// After DoCreate. made = a uGm017 came back and its 12 fields were written. foreignDuring = a game barrel create ran during our call
    /// (the run ends after the writes). whyNot is the CREATE NOT made reason. writesEndTs = when the 12 writes ended (kept
    /// as ChildWritesTs for the +0 pre-setup rule; unused when not made).
    /// </summary>
    public void OnCreateResult(bool made, int ownNo, BarrelKey key, long frame, long createTs, long writesEndTs, string? whyNot, string? foreignDuring)
    {
        if (made)
        {
            if (OwnCreatesThisStart < int.MaxValue)
                OwnCreatesThisStart++;   // a statistic with the stream's no-count-cap; saturating
            if (OwnCreatesThisStart == MaxOwnCreatesPerStart && !UncappedOn)
                Log("CAP", $"CAP own-create cap of {MaxOwnCreatesPerStart} for this game start reached with own#{ownNo}: the launching ends at the next link (L3, " +
                           $"no OFF), the barrels already out finish, no new roots until the game is started again");
            var spacing = LastCreateFrame == long.MinValue ? -1 : frame - LastCreateFrame;
            LastCreateFrame = frame;
            LastCreateTs = createTs;   // the floor between own creates is measured from here
            if (State != RunState.Creating)
                return;
            if (LinksThisRun < int.MaxValue)
                LinksThisRun++;
            if (_cur is not null)
            {
                _cur.Links = LinksThisRun;
                if (spacing >= 0 && LinksThisRun >= 2)
                {
                    _cur.SpacingMin = Math.Min(_cur.SpacingMin, (int)Math.Min(spacing, int.MaxValue));
                    _cur.SpacingSum += spacing;
                    _cur.SpacingN++;
                }
            }
            ChildKey = key;
            ChildOwnNo = ownNo;
            ChildCreateTs = createTs;
            ChildWritesTs = writesEndTs;
            _members.Add(key);
            State = RunState.WaitChild;
            if (VolleyProbe)
            {
                // V(k+1) does not wait for any blast. After Vk the run goes straight to LinkDue(k+1) with the root
                // as its parent, as a waiting link (as P2 of the arc probe); after VN, or when a game create ran during our call, it watches
                _volleyStanding[key] = $"own#{ownNo}";
                VolleyMade++;
                if (Stream && !_streamMembers.ContainsKey(key))
                {
                    // the member record (planned arrival from its leg; the launch is its create time after the root's blast)
                    var m = new StreamMember
                    {
                        Name = _goLeg?.Name ?? $"S{Link}", Label = $"own#{ownNo}", ArriveMs = _goLeg?.ArriveMs ?? double.NaN,
                        FlightS = _goLeg?.FlightS ?? double.NaN, LaunchMs = Ms(createTs - _volleyStartTs),
                        Key = key, DirDeg = _goLeg?.DirDeg ?? double.NaN, Distance = _goLeg?.Distance ?? float.NaN,
                    };
                    // its plain plan (its own plan when not known) and how much earlier than it it was planned
                    m.PlainMs = double.IsFinite(_goPlainMs) ? _goPlainMs : m.ArriveMs;
                    m.PullMs = double.IsFinite(m.PlainMs) && double.IsFinite(m.ArriveMs) && m.ArriveMs < m.PlainMs ? m.PlainMs - m.ArriveMs : 0;
                    m.Link = _goRefill?.K ?? Link;
                    if (PairsOn && _goRefill is { } grf)
                    {
                        // a replacement takes the removed member's slot and role; it changes no bearing of the schedule
                        m.Role = grf.Role;
                        m.Slot = grf.Slot;
                        m.EndDeg = _goEndDeg;
                        m.Refill = true;
                        m.RefillTry = grf.Try;
                        m.AnchorDeg = double.NaN;
                        Refills++;
                    }
                    else if (PairsOn)
                    {
                        // its pair record; a relay's end bearing is what the next spread and the next slot's relay turn from
                        m.Role = StreamRules.RoleOf(Link);
                        m.Slot = StreamRules.SlotOf(Link);
                        m.EndDeg = _goEndDeg;
                        if (StreamRules.IsRelay(Link) && double.IsFinite(_goEndDeg))
                            _relayEndDeg = _goEndDeg;
                        // a relay's anchor, and whether a ban changed its sweep (the PAIRS line)
                        m.AnchorDeg = StreamRules.IsRelay(Link) ? _goAnchorDeg : double.NaN;
                        m.SweepMoved = StreamRules.IsRelay(Link) && _goLeg is { } gl && Math.Abs(gl.SweepDeg - StreamRules.SweepSizeFor(gl.FlightS)) > 0.01;
                        // whether a relay was anchored on the previous slot's spread (that slot's relay lost), kept for the PAIRS line
                        if (StreamRules.IsRelay(Link) && double.IsFinite(m.AnchorDeg))
                        {
                            var pj = m.Slot - 1;
                            m.AnchorFromSpread = _streamOrder.Any(p => p.Slot == pj && p.Role == "SPREAD" && Math.Abs(p.EndDeg - m.AnchorDeg) < 1e-9) &&
                                                 _streamOrder.Any(p => p.Slot == pj && p.Role == "RELAY" && p.Lost) &&
                                                 !_streamOrder.Any(p => p.Slot == pj && p.Role == "RELAY" && !p.Lost);
                        }
                    }
                    _streamMembers[key] = m;
                    _streamOrder.Add(m);
                    if (m.PullMs >= 0.5)
                    {
                        Reanchored++;
                        MaxPullMs = Math.Max(MaxPullMs, m.PullMs);
                    }
                }
                _goPlainMs = double.NaN;
                _goEndDeg = double.NaN;
                _goAnchorDeg = double.NaN;
                TrimMembers();   // the member records stay bounded however long the run goes
                if (Stream && _goRefill is { } made2)
                {
                    // a replacement does not take a link: link k is due again (as after any create, from this frame)
                    _goRefill = null;
                    _goLast = _goLastByMiss = false;
                    if (foreignDuring is not null)
                        EnterWatching($"a game barrel create ran during our call ({foreignDuring})", frame);
                    else
                    {
                        State = RunState.LinkDue;
                        ResetLinkWait();
                        LinkWaiting = true;
                        _waitFromFrame = frame;
                        Log("LINK", $"LINK {RunNo}.{Link} stream: own#{ownNo} (S{made2.K}r{made2.Try}) made at f={frame} as the replacement of {made2.Of} for slot {made2.Slot} " +
                                    $"({made2.Role}, planned arrival +{made2.ArriveMs:0} ms); S{Link} is due again");
                    }
                    return;
                }
                var lastMade = _goLast;
                var lastByMiss = _goLastByMiss;
                var after = _goAfter;
                _goLast = _goLastByMiss = false;
                // a relay made as the last slot's (the backstop or the miss stop) is followed by its spread, the last link
                var pairRelayLast = Stream && PairsOn && StreamRules.IsRelay(Link) && Link < VolleyN && (lastMade || lastByMiss) && foreignDuring is null;
                if (pairRelayLast)
                {
                    _pairLast = true;
                    _pairLastByMiss = lastByMiss;
                    lastMade = lastByMiss = false;
                }
                if (foreignDuring is not null)
                    EnterWatching($"a game barrel create ran during our call ({foreignDuring})", frame);
                else if (Stream && lastByMiss)
                    EnterWatching($"the miss stop: {StreamRules.MissStopFor(PairsOn)} member blasts in a row missed the monster; own#{ownNo} (S{Link}) was the last, " +
                                  (PairsOn && !StreamRules.IsRelay(Link) ? "its slot's spread (planned with its relay)" : $"planned {StreamRules.LastArrivalStepMs:0} ms after {after}"), frame);
                else if (Link < VolleyN && !lastMade)
                {
                    Link++;
                    State = RunState.LinkDue;
                    ResetLinkWait();
                    LinkWaiting = true;
                    _waitFromFrame = frame;
                    if (Stream && PairsOn)
                        Log("LINK", $"LINK {RunNo}.{Link} stream: {StreamRules.RoleOf(Link)} of slot {StreamRules.SlotOf(Link)}, due for its planned arrival " +
                                    $"+{(StreamRules.IsRelay(Link) ? StreamRules.NextSlotMs(LastKept()?.ArriveMs, StreamRules.RelayOfLastSlot(Link, VolleyN)) : _streamOrder[^1].ArriveMs):0} ms " +
                                    $"after the root's blast{(_pairLast ? " (the last link: the spread of the last slot)" : "")} (launched as early as the floors allow, its flight at most " +
                                    $"{StreamRules.MaxFlightS:0.00} s) after own#{ownNo} (S{Link - 1}) was made at f={frame}, without waiting for a blast; the parent stays the root {RootKey} (not re-checked)");
                    else if (Stream)
                        Log("LINK", $"LINK {RunNo}.{Link} stream: due for its planned arrival +{StreamRules.NextArrivalMs(LastKept()?.ArriveMs, Link >= VolleyN):0} ms after the root's blast " +
                                    $"(launched as early as the floors allow, its flight at most {StreamRules.MaxFlightS:0.00} s) after own#{ownNo} (S{Link - 1}) " +
                                    $"was made at f={frame}, without waiting for a blast; the parent stays the root {RootKey} (not re-checked)");
                    else
                        Log("LINK", $"LINK {RunNo}.{Link} volley probe: due right after own#{ownNo} (V{Link - 1}) was made at f={frame}, without waiting for a blast; " +
                                    $"the parent stays the root {RootKey}");
                }
                else
                    EnterWatching(Stream && PairsOn ? $"the backstop: all {VolleyN} stream barrels launched (own#{ownNo} was S{Link}, the spread of the last slot, planned with its relay)"
                                  : Stream ? $"the backstop: all {VolleyN} stream barrels launched (own#{ownNo} was S{Link}, planned {StreamRules.LastArrivalStepMs:0} ms after {after})"
                                         : $"all {VolleyN} volley barrels launched (own#{ownNo} was V{Link})", frame);
                return;
            }
            if (foreignDuring is not null)
            {
                End($"a game barrel create ran during our call ({foreignDuring})", dropAll: false, frame);
                return;
            }
            if (ArcProbe)
            {
                // P2 does not wait for P1's blast. After P1 the run goes straight to LinkDue(2) with the root as its
                // parent; it counts as a waiting link (later evaluations, L3 from this frame), so the W, floor and live-cap waits and
                // the 400-ms bound from the root's blast apply as to any waiting link. After P2 the run ends.
                if (Link < ArcRules.Legs)
                {
                    Link++;
                    State = RunState.LinkDue;
                    ResetLinkWait();
                    LinkWaiting = true;
                    _waitFromFrame = frame;
                    Log("LINK", $"LINK {RunNo}.{Link} arc probe: due right after own#{ownNo} (P{Link - 1}) was made at f={frame}, without waiting for its blast; " +
                                $"the parent stays the root {RootKey}");
                }
                else
                    End($"arc probe: P1 and P2 launched (own#{ownNo} was P{Link}); no further links", dropAll: false, frame);
            }
            return;
        }
        if (State == RunState.Creating && VolleyProbe && VolleyMade > 0)
            EnterWatching($"CREATE own#{ownNo} NOT made: {whyNot}", frame);   // the made ones are still watched
        else if (State == RunState.Creating)
            End($"CREATE own#{ownNo} NOT made: {whyNot}", dropAll: false, frame);
    }

    /// <summary>
    /// no more creates in this run; it stays active (R3 refuses roots) while any of its volley barrels stands.
    /// Ends at once when none stands any more.
    /// </summary>
    private void EnterWatching(string why, long frame)
    {
        if (!RunActive)
            return;
        State = RunState.Watching;
        ResetLinkWait();
        _watchStartTs = 0;   // set at the next Tick (the backstop counts from there)
        _refills.Clear();    // no replacement once the launching is over
        if (VolleyMade < VolleyN)   // always with no count cap (every stop is why the launching stopped)
            _volleyStopText = why;
        _streamStopWhy ??= why;   // why the launching stopped (the RUN summary)
        Log(Kind, $"{Kind} run {RunNo}: {why}; watching {_volleyStanding.Count} standing of {VolleyMade} made " +
                  $"({string.Join(", ", _volleyStanding.Values)}); no new root until they have blown or gone (backstop " +
                  $"{(Stream ? StreamRules.BackstopS : VolleyRules.BackstopS):0} s after {(UncappedOn ? "the watching began" : "the root's blast")})");
        MaybeEndWatching(frame);   // all gone, or (stream) none flies any more
    }

    private string VolleyOverText() => Stream
        ? $"stream over: {VolleyMade} {(UncappedOn ? "made with no count cap" : $"of {VolleyN} made")}, {VolleyBlown} blown, {VolleyGone} gone without a blast, {StreamRemoved} removed by the game at setup" +
          $"{(StreamLeft > 0 ? $", {StreamLeft} left standing" : "")}" +
          $"{(_volleyStopText is not null ? $" (launching stopped{(UncappedOn ? "" : " early")}: {_volleyStopText})" : "")}"
        : $"volley over: {VolleyMade} of {VolleyN} made, {VolleyBlown} blown, {VolleyGone} gone without a blast" +
          $"{(_volleyStopText is not null ? $" (the creates stopped early: {_volleyStopText})" : "")}";

    /// <summary>
    /// an own barrel of the active run whose +0x92C got bit 0x800 at its +1 setup (StreamRules.RemovedAtSetup): the game is
    /// removing it, so it does not count as standing any more (Plugin does not fly it, and its release without a blast is no surprise).
    /// The run ends when it was the last one standing and the launching is over. Returns true when it was a standing barrel of the run.
    /// </summary>
    public bool OnMemberRemovedByGame(BarrelKey key, string why, long frame)
    {
        if (!VolleyProbe || !RunActive || !_volleyStanding.TryGetValue(key, out var label))
            return false;
        _volleyStanding.Remove(key);
        StreamRemoved++;
        // its start bearing is banned (+-BanHalfDeg) for the rest of the run: a later member whose bearing falls in a ban takes
        // the next free golden-angle bearing, closer (StreamRules.BanMove; the start point was likely outside the play area)
        if (Stream && _streamMembers.TryGetValue(key, out var rm) && double.IsFinite(rm.DirDeg) && !_bans.Contains(rm.DirDeg))
        {
            AddBan(rm.DirDeg);   // the last MaxBans kept
            Log(Kind, $"{Kind} run {RunNo}: {rm.Name} {label} was removed at its start {rm.Distance:0} u from the spot at bearing {rm.DirDeg:0.0} deg: " +
                      $"bearings {ArcRules.NormDeg(rm.DirDeg - StreamRules.BanHalfDeg):0.0}..{ArcRules.NormDeg(rm.DirDeg + StreamRules.BanHalfDeg):0.0} deg are " +
                      $"banned for the rest of this run ({_bans.Count} ban{(_bans.Count == 1 ? "" : "s")}); " +
                      (PairsOn
                          ? $"a relay whose start falls there keeps its end bearing and changes its sweep, at its full distance; a spread takes the next " +
                            $"free end bearing at its full distance (at {StreamRules.BanDistanceFactor:0.0} of it only when every one is banned)" +
                            $"{(rm.Role == "RELAY" ? "; this relay is lost, so the next slot's relay turns from this slot's spread (when it is made and not lost)" : "")}"
                          : $"a member planned there takes the next free golden-angle bearing at {StreamRules.BanDistanceFactor:0.0} of its distance (not under " +
                            $"{StreamRules.MinStartDistance:0} u)"));
        }
        // (only with StreamRules.FreezeHomingOnRemoval, off) once the spot has moved, a member the game removed at its start (likely
        // outside the play area) stops homing for the rest of the run: the spot stays where it is (no jump back; the members in flight keep their shift), the bearing ban above
        // keeps the next starts away from that bearing
        if (Stream && Homing && StreamRules.FreezeHomingOnRemoval && !_homeFrozen && StreamRules.HorizDist(HomeSpot, Spot) >= StreamRules.HomingFreezeOffsetU)
        {
            _homeFrozen = true;
            Log("HOMING", $"HOMING run {RunNo}: {label} was removed by the game at its +1 setup while the spot was {StreamRules.HorizDist(HomeSpot, Spot):0} u from the root's; " +
                          $"homing stops for the rest of this run (the spot stays at {ChainRules.V(HomeSpot)})");
        }
        MarkLost(key, $"removed by the game at its +1 setup ({why})");
        StreamMemberEnded(key, $"removed by the game at its +1 setup ({why})", double.NaN);
        Log(Kind, $"{Kind} run {RunNo}: {label} {key} removed by the game at its +1 setup ({why}); not flown, not counted as standing; " +
                  $"{_volleyStanding.Count} still standing");
        // a root shot with the slinger: when the first members were all removed at their start and none got off, there is no ground near
        // the height of the spot. Then the next spot is tried, and after the last one no more are launched
        if (Stream && RootIsShot && State != RunState.Watching && NoMemberGotOff() && --_spotTriesLeft <= 0)
        {
            if (_otherSpots.Count == 0)
            {
                EnterWatching($"the first {StreamRemoved} barrels were all removed by the game at their start: no ground near the height of the spot " +
                              $"{ChainRules.V(HomeSpot)} (the root was shot with the slinger)", frame);
                return true;
            }
            var next = _otherSpots[0];
            _otherSpots.RemoveAt(0);
            MoveShotSpot(next, ShotRoot.SpotTries, "the first barrels were all removed by the game at their start");
        }
        // its replacement is planned for the same slot and role (at most MaxRefillTries per slot and role) while launching
        if (Stream && PairsOn && Refill && State != RunState.Watching && _streamMembers.TryGetValue(key, out var gm) && gm.Slot > 0 &&
            double.IsFinite(gm.ArriveMs) && gm.Link >= 1)
        {
            if (gm.RefillTry >= StreamRules.MaxRefillTries)
            {
                RefillSkips++;
                Log(Kind, $"{Kind} run {RunNo}: no replacement for {gm.Name} {label} ({gm.Role} of slot {gm.Slot}): it was already the replacement " +
                          $"{gm.RefillTry} of at most {StreamRules.MaxRefillTries}");
            }
            else
            {
                if (_refills.Count >= StreamRules.MaxRefillQueue)
                {
                    RefillSkips++;
                    Log(Kind, $"{Kind} run {RunNo}: the replacement of {_refills[0].Of} dropped (more than {StreamRules.MaxRefillQueue} waiting)");
                    _refills.RemoveAt(0);
                }
                var plan = new RefillPlan(gm.Link, gm.Slot, gm.Role, gm.ArriveMs, double.IsFinite(gm.PlainMs) ? gm.PlainMs : gm.ArriveMs, gm.EndDeg,
                    gm.RefillTry + 1, $"{gm.Name} {label}");
                _refills.Add(plan);
                Log(Kind, $"{Kind} run {RunNo}: the replacement S{plan.K}r{plan.Try} of {plan.Of} is planned for slot {plan.Slot} ({plan.Role}{(plan.Role == "RELAY" ? $", end bearing {plan.EndDeg:0.0} deg kept" : "")}), " +
                          $"arriving at the slot's plan +{plan.ArriveMs:0} ms with a shorter flight from an allowed bearing (skipped when the {StreamRules.MinFlightS:0.00}-s flight " +
                          $"cannot make it)");
            }
        }
        MaybeEndWatching(frame);   // all gone, or (stream) none flies any more
        return true;
    }

    private readonly List<Vector3> _otherSpots = new();   // a root shot with the slinger: the spots not tried yet (ShotRoot.Spots)
    private int _spotTriesLeft;                           // ... and how many more members the game may remove at the present one

    /// <summary>whether every member of the run so far was removed or lost before its flight (one just made does not count yet).</summary>
    private bool NoMemberGotOff() => _streamOrder.All(m => m.Lost || (m.Phase == MemberPhase.Planned && m.Outcome.Length == 0));

    /// <summary>
    /// moves the spot of a run whose root was shot with the slinger, before any of its members got off the ground. The next members are
    /// planned from there; the root counts as placed there (L4). The bans belong to starts at the old height and go.
    /// </summary>
    private void MoveShotSpot(Vector3 to, int tries, string why)
    {
        Log(Kind, $"{Kind} run {RunNo}: {why}; the spot moves from {ChainRules.V(HomeSpot)} to {ChainRules.V(to)} (the root was shot with the slinger)");
        Spot = HomeSpot = to;
        if (Parent is not null)
            Parent.Pos = to;
        _bans.Clear();
        _spotTriesLeft = tries;
    }

    /// <summary>
    /// a tracked own barrel was released (Plugin.Release, whatever the reason). When it is a standing barrel of the
    /// active volley it no longer counts; the run ends when it was the last one and the creates are done. Plugin decides on the UNEXPECTED.
    /// </summary>
    public void OnMemberGone(BarrelKey key, string why, long frame)
    {
        if (!VolleyProbe || !RunActive || !_volleyStanding.TryGetValue(key, out var label))
            return;
        _volleyStanding.Remove(key);
        VolleyGone++;
        MarkLost(key, $"gone without a blast ({why})");
        StreamMemberEnded(key, $"stood: gone without a blast ({why})", double.NaN);
        Log(Kind, $"{Kind} run {RunNo}: {label} {key} gone without a blast ({why}); {_volleyStanding.Count} still standing");
        MaybeEndWatching(frame);   // all gone, or (stream) none flies any more
    }

    /// <summary>
    /// A blast of a member of the active run (matched by key). Returns true when it is the current child (blast k+1 opens), or
    /// a stream member (its hit-judge blast is StreamBlastNo + 1).
    /// </summary>
    public bool OnMemberBlast(BlastRead b, long frame)
    {
        if (!RunActive || !_members.Contains(b.Key))
            return false;
        if (_memberBlown.Contains(b.Key))
        {
            Log("UNEXPECTED", $"UNEXPECTED blast claimed twice: {b.Label} {b.Key} (run {RunNo})");
            ChainOff(OffClass.ForStart, $"a blast claimed twice ({b.Label})", frame);
            return false;
        }
        _memberBlown.Add(b.Key);
        if (VolleyProbe)
        {
            // any blast of the run (a member) keeps the launching going (the quiet rule counts from the last one)
            if (b.Ts > _streamLastBlastTs)
                _streamLastBlastTs = b.Ts;
            // a volley barrel blew. No link follows (the volley is planned from the root); it is counted, and the
            // run ends when the creates are done and none stands any more
            var judge = false;
            if (_volleyStanding.Remove(b.Key))
            {
                VolleyBlown++;
                BlastsThisRun++;
                if (Stream && _streamMembers.TryGetValue(b.Key, out var sm))
                {
                    // this member blast is judged (hit / miss) as blast k = member blast number + 1 (the root is k = 1)
                    judge = true;
                    StreamBlastNo = VolleyBlown;
                    StreamBlastWho = $"{sm.Name} {sm.Label}";
                    // in flight / on arrival / other, from the phase Plugin reported before this blast read
                    var bms = Ms(b.Ts - _volleyStartTs);
                    // for the member rule (a readable position only; bounded by the links of a run)
                    if (b.AllReadable && ChainRules.IsFinite(b.Pos) && double.IsFinite(bms))
                        AddRunBlast(bms, b.Pos);   // a time window, not a count
                    var phaseAtBlast = sm.Phase;
                    sm.BlastU = b.AllReadable && ChainRules.IsFinite(b.Pos) ? Vector3.Distance(b.Pos, HomeSpot) : float.NaN;   // ; from the homing spot
                    StreamMemberEnded(b.Key, phaseAtBlast switch
                    {
                        MemberPhase.Flying => "in flight",
                        MemberPhase.Arrived => $"on arrival ({bms - sm.ArrivedMs:0} ms after it arrived)",
                        MemberPhase.Stopped => "after its flight stopped (not in flight)",
                        _ => "before its flight started",
                    }, bms);
                    StreamAfterMemberBlast(sm, phaseAtBlast, b, bms);   // the re-plan and the early-stray pause
                }
                if (_cur is not null)
                {
                    _cur.Blasts = BlastsThisRun;
                    var vgap = Ms(b.Ts - _cur.LastBlastTs);
                    if (double.IsFinite(vgap) && vgap >= 0)
                    {
                        _cur.BlastGapMaxMs = Math.Max(_cur.BlastGapMaxMs, vgap);
                        _cur.BlastGapMinMs = Math.Min(_cur.BlastGapMinMs, vgap);
                        _cur.BlastGapSumMs += vgap;
                        _cur.BlastGapN++;
                    }
                    _cur.LastBlastTs = b.Ts;
                }
            }
            MaybeEndWatching(frame);   // all gone, or (stream) none flies any more
            return judge;   // true for a stream member blast (Plugin opens its hit-judge blast StreamBlastNo + 1)
        }
        if (State != RunState.WaitChild || b.Key != ChildKey)
            return false;
        // the run's own child set off at +0, before the game's +1 setup, with no other anomaly (test data, not a fault).
        // Recorded here so L4 (this run) and the +1 check in Plugin.StepOwnBarrels give OFF forQuest instead of OFF forStart.
        if (PreSetupBlast(b) is { } pre)
        {
            if (_preSetup.Count >= 64)
                _preSetup.Clear();
            _preSetup[b.Key] = pre;
            Log("SETUP", $"SETUP {b.Label} {b.Key} blew at +0 before setup (test data): {pre}; link {RunNo}.{Link + 1} will end (L4), chain off for this quest");
        }
        Parent = b;
        Link++;
        BlastsThisRun++;
        if (_cur is not null)
        {
            _cur.Blasts = BlastsThisRun;
            // the blast-to-blast gap in ms (what W, the floor and the cap actually gave)
            var gap = Ms(b.Ts - _cur.LastBlastTs);
            if (double.IsFinite(gap) && gap >= 0)
            {
                _cur.BlastGapMaxMs = Math.Max(_cur.BlastGapMaxMs, gap);
                _cur.BlastGapMinMs = Math.Min(_cur.BlastGapMinMs, gap);
                _cur.BlastGapSumMs += gap;
                _cur.BlastGapN++;
            }
            _cur.LastBlastTs = b.Ts;
            // a child set off by 0x12DB202 (allowed by L4 now) is counted for the RUN line
            if (ChainRules.Is202(b.Cause, b.SiteRva))
                _cur.Children202++;
        }
        State = RunState.LinkDue;
        ResetLinkWait();
        return true;
    }

    // the LINK text of a bearing moved by a ban ("" when not). "" with pairs (no golden angle; PairLeg's
    // role text, in the leg's text, says how a ban moved a pair member)
    private string BanText(int k, double flightS)
    {
        if (!Stream || PairsOn || k < 2 || _bans.Count == 0 || !double.IsFinite(_volleyBaseDeg))
            return "";
        var dir = StreamRules.DirDeg(_volleyBaseDeg, k);
        if (!StreamRules.BanMove(dir, StreamRules.DistanceFor(flightS), _bans, out var nd, out var ndist, out var steps))
            return "";
        return steps > 0
            ? $"; bearing {dir:0.0} deg is banned (a member was removed at its start there): moved {steps} golden-angle step{(steps == 1 ? "" : "s")} to {nd:0.0} deg, start {ndist:0} u"
            : $"; bearing {dir:0.0} deg is banned and every bearing tried is too: kept, start {ndist:0} u";
    }

    /// <summary>
    /// after a stream member's blast read (b, bms ms after the root's blast; phase = its flight phase at the blast).
    /// (1) Early stray: blown within StreamRules.EarlyBlastFrames of its create and not near the spot (the play-test log, runs 10 / 14: the
    /// monster's attack area set members off at their start point one frame after their create): counted (EarlyStrays); with EarlyPause
    /// on the launching pauses StreamRules.EarlyPauseMs (a "pause" WAIT; the quiet rule still bounds it). A blast read
    /// not all readable is neither (one line per run). (2) Near blast: within StreamRules.NearBlastU of the
    /// spot, from a member whose flight had started (one before its flight is at its start point, 800 u or more out). It is the anchor
    /// of the re-plan (EvaluateLink: ReplanNextMs and the stop rule), and the earliest member on its way, when it would arrive more
    /// than RetimeAfterMs after it, is sped up to arrive RetimeAfterMs after it (a RetimeRequest for Plugin; its planned arrival here is
    /// the estimate from the plan until Plugin reports the real one). The root's blast is not a near blast (S1 at +350 ms is the plan).
    /// </summary>
    private void StreamAfterMemberBlast(StreamMember sm, MemberPhase phase, BlastRead b, double bms)
    {
        var frames = b.Frame - b.Key.CreateFrame;
        // a blast read whose values are not all readable (or whose position is not finite) is neither an early stray nor a
        // near blast (one line per run)
        if (!b.AllReadable || !ChainRules.IsFinite(b.Pos))
        {
            if (!_unreadableBlastLogged)
            {
                _unreadableBlastLogged = true;
                Log(Kind, $"{Kind} run {RunNo}: {sm.Name} {sm.Label}'s blast read is not all readable: its position is not used (neither a near blast nor an early stray; " +
                          "logged once per run)");
            }
            return;
        }
        if (StreamRules.EarlyStray(frames, b.Pos, HomeSpot))   // from the homing spot (the root's spot while homing has not moved it)
        {
            EarlyStrays++;
            if (!EarlyPause)
            {
                Log(Kind, $"{Kind} run {RunNo}: {sm.Name} {sm.Label} blew {frames} frame{(frames == 1 ? "" : "s")} after its create, {sm.BlastU:0} u from the spot " +
                          $"(at its start, cause {b.CauseText}): an early stray, no pause (the pause is off)");
                return;
            }
            var until = b.Ts + (long)(StreamRules.EarlyPauseMs * _tps / 1000.0);
            if (until > _pauseUntilTs)
                _pauseUntilTs = until;
            Pauses++;
            Log(Kind, $"{Kind} run {RunNo}: {sm.Name} {sm.Label} blew {frames} frame{(frames == 1 ? "" : "s")} after its create, {sm.BlastU:0} u from the spot " +
                      $"(at its start, cause {b.CauseText}): launching pauses {StreamRules.EarlyPauseMs:0} ms (no launch before +{Ms(_pauseUntilTs - _volleyStartTs):0} ms)");
            return;
        }
        // the re-anchor's anchor. A member that blew in flight, on arrival or after its flight stopped (not before
        // its flight started: that one is at its start point, as an early stray), set off by another barrel (0DC) within
        // ReanchorNearU of the spot, shows when the cascade at the spot burns (StreamRules.ReanchorCounts: a monster attack, the
        // Slinger or a weapon do not, nor a blast farther out near its own start). The latest such blast is the anchor, its pull from
        // its member's plain plan (StreamRules.AnchorPullMs); it replaces the one before (nothing adds up)
        if (phase != MemberPhase.Planned && double.IsFinite(bms) && double.IsFinite(sm.PlainMs))
        {
            var observed = sm.PlainMs - bms;
            MaxObservedLeadMs = Math.Max(MaxObservedLeadMs, observed);
            if (StreamRules.ReanchorCounts(b.Pos, HomeSpot, b.Cause))
            {
                AnchorBlasts++;
                MaxCountedLeadMs = Math.Max(MaxCountedLeadMs, observed);
                if (!(bms < _anchorMs))
                {
                    _anchorMs = bms;
                    _anchorPullMs = StreamRules.AnchorPullMs(sm.PlainMs, bms);
                    _anchorName = sm.Name;
                }
            }
            else if (StreamRules.ReanchorCounts(b.Pos, HomeSpot, BlastCause.Chain))
                AnchorOtherCause++;
        }
        if (phase == MemberPhase.Planned || !StreamRules.NearBlast(b.Pos, HomeSpot) || !double.IsFinite(bms))
            return;
        NearBlasts++;
        if (!(bms <= _lastNearMs))
            _lastNearMs = bms;
        var first = OnWayMembers().OrderBy(m => m.ArriveMs).FirstOrDefault();
        if (first is null || !StreamRules.RetimeAsk(RetimeInFlight, first.ArriveMs, _lastNearMs))
            return;
        if (first.Phase != MemberPhase.Flying)
        {
            Log(Kind, $"{Kind} run {RunNo}: near blast of {sm.Name} at +{bms:0} ms; {first.Name} {first.Label} (planned +{first.ArriveMs:0} ms) is not flying yet, not sped up");
            return;
        }
        var target = _lastNearMs + StreamRules.RetimeAfterMs;
        var oldRemain = first.ArriveMs - bms;
        var newRemain = StreamRules.RetimeRemainMs(oldRemain, target - bms);
        if (!(newRemain < oldRemain))
            return;
        var was = first.ArriveMs;
        first.RetimedFromMs = double.IsFinite(first.RetimedFromMs) ? first.RetimedFromMs : was;
        first.ArriveMs = bms + newRemain;   // the estimate; Plugin reports the arrival it gave (OnMemberRetimed)
        Retimes++;
        _retimes.Add(new RetimeRequest(first.Key, first.Name, target, _volleyStartTs + (long)(target * _tps / 1000.0), was));
        Log(Kind, $"{Kind} run {RunNo}: near blast of {sm.Name} {sm.Label} at +{bms:0} ms ({sm.BlastU:0} u from the spot): {first.Name} {first.Label} on its way, " +
                  $"planned +{was:0} ms, more than {StreamRules.RetimeAfterMs:0} ms later: sped up to arrive about +{first.ArriveMs:0} ms " +
                  $"(wanted +{target:0}; the rest of its flight {oldRemain:0} -> {newRemain:0} ms, at most {StreamRules.MaxSpeedUp:0}x faster, at least " +
                  $"{StreamRules.MinRemainMs:0} ms left)");
    }

    private void ResetLinkWait()
    {
        LinkWaiting = false;
        _waitFromFrame = 0;
        _waitKey = null;
        _capWaitedThisLink = false;
        _standWaitedThisLink = false;
    }

    /// <summary>
    /// the one case recognised as test data rather than a fault, for the run's current child (the rule itself is
    /// ChainRules.PreSetupText). The blast must come after our 12 writes ended. A wrong vtable
    /// at the create means the child never became a member; with a readback difference or an old value that differed, the child is a
    /// member only until the OffStart at the end of DoCreate ends the run, so its blast is never handled as a member. Returns the values
    /// seen, or null.
    /// </summary>
    private string? PreSetupBlast(BlastRead b) => ChainRules.PreSetupText(b, Spot, ChildCreateTs, ChildWritesTs, _tps);

    /// <summary>
    /// step 11 is skipped while a quest callback waits (as steps 12-14 are; no reads). A due link can no longer meet its
    /// blast frame + 1, so it ends here with L2 and no OFF, the same end the gates would give ("a quest callback is pending"); the callback
    /// itself is acted on at the next OnUpdate, step 2.
    /// </summary>
    public void LinkSkippedForCallback(long frame)
    {
        if (State != RunState.LinkDue)
            return;
        Log("LINK", $"LINK {RunNo}.{Link} not evaluated f={frame}: a quest callback is pending (step 11 skipped, no reads) -> END (L2: a quest callback is pending)");
        End("L2: quest not ok: a quest callback is pending (step 11 skipped)", dropAll: false, frame);
    }

    /// <summary>Per OnUpdate: the child window.</summary>
    public void Tick(long frame, long nowTs)
    {
        if (nowTs > _lastSeenTs)
            _lastSeenTs = nowTs;   // the run's end time
        // the 60-s watching backstop counts from the first Tick of the watching (a run with no count cap may launch for longer)
        if (State == RunState.Watching && _watchStartTs == 0)
            _watchStartTs = nowTs;
        var watchFromTs = UncappedOn && _watchStartTs != 0 ? _watchStartTs : _volleyStartTs;
        if (State == RunState.WaitChild && Ms(nowTs - ChildCreateTs) > ChildWindowMs)
            End($"child own#{ChildOwnNo} not set off within {ChildWindowMs:0} ms (created with wait {RunWaitMs:0} ms)", dropAll: false, frame);
        // backstop: a waiting link is evaluated at every OnUpdate (step 11) and ends itself at ParentMaxAgeMs. If step 11 did not
        // run for it (it is skipped only on busy frames, which drop everything, and while a quest callback waits, which ends the link),
        // the run still never waits longer than the bound plus 50 ms.
        // from S2 on the bound is the quiet rule (EvaluateLink); its backstop is the quiet time plus 50 ms
        else if (Stream && State == RunState.LinkDue && Link >= 2 && Ms(nowTs - _streamLastBlastTs) > StreamRules.QuietS * 1000 + 50 &&
                 Ms(nowTs - _volleyStartTs) > StreamRules.QuietNotBeforeSinceRootMs + 50)
            EnterWatching($"L3: stream link {RunNo}.{Link} was not evaluated within {StreamRules.QuietS * 1000 + 50:0} ms of the run's last blast", frame);
        else if (State == RunState.LinkDue && LinkWaiting && Parent is { } p && Ms(nowTs - p.Ts) > ParentMaxAgeMs + 50 && !(Stream && Link >= 2))
        {
            var why = $"L3: the waiting link {RunNo}.{Link} was not evaluated within {ParentMaxAgeMs + 50:0} ms of the parent's blast";
            if (VolleyProbe && VolleyMade > 0)
                EnterWatching($"the creates stopped ({why})", frame);   // the made ones are still watched
            else
                End(why, dropAll: false, frame);
        }
        // the watching ends 60 s after the root's blast (a backstop; no OFF, the barrels are left as they are)
        else if (Stream && State == RunState.Watching && Ms(nowTs - watchFromTs) > StreamRules.BackstopS * 1000)
            End($"stream: watching ended after {StreamRules.BackstopS:0} s{(UncappedOn ? " of watching" : "")} (backstop, no OFF; {_volleyStanding.Count} of {VolleyMade} still standing: " +
                $"{string.Join(", ", _volleyStanding.Values)})", dropAll: false, frame);
        // not for the stream (its backstop is the one above; with no count cap a run launched over 60 s would otherwise end at
        // the first Tick of its watching, its members still in flight, found by the 5000-member test)
        else if (VolleyProbe && !Stream && State == RunState.Watching && Ms(nowTs - _volleyStartTs) > VolleyRules.BackstopS * 1000)
            End($"volley probe: watching ended after {VolleyRules.BackstopS:0} s (backstop, no OFF; {_volleyStanding.Count} of {VolleyMade} still standing: " +
                $"{string.Join(", ", _volleyStanding.Values)})", dropAll: false, frame);
        // pre-deploy a stream run ends as soon as none of its standing members flies, is about to fly or arrived within
        // the last BrokenAfterMs (Plugin reports the arrival or the stop of a flight after this Tick, so the end comes at a later Tick); the
        // 60-s backstop above stays only a backstop
        else if (Stream && State == RunState.Watching)
            MaybeEndWatching(frame, nowTs);
    }

    /// <summary>Ends the active run (normal end, or a drop-all stop with no tail). Queues the EndedRun for the RUN end line.</summary>
    public void End(string reason, bool dropAll, long frame)
    {
        if (!RunActive)
            return;
        var summary = StreamSummaryAtEnd();   // before _cur and the member records are dropped
        var e = _cur ?? new EndedRun { No = RunNo };
        e.StreamSummary = summary;
        e.StreamStopWhy = Stream && VolleyProbe ? _streamStopWhy ?? $"the run ended while launching ({reason})" : null;
        e.Reason = reason;
        e.DropAll = dropAll;
        e.Links = LinksThisRun;
        e.Blasts = BlastsThisRun;
        e.EndFrame = frame;
        _ended.Enqueue(e);
        _prevRunNo = RunNo;
        _prevRunLastBlastTs = e.LastBlastTs;
        // this run's tail (its members not blown now) and when it ended, for the leftover-root check
        _tailKeys.Clear();
        _tailRun = 0;
        if (Stream && VolleyProbe && !dropAll)
        {
            _tailRun = RunNo;
            foreach (var k in _volleyStanding.Keys)
                _tailKeys.Add(k);
            foreach (var m in _streamOrder)
                if (!double.IsFinite(m.BlastMs))
                    _tailKeys.Add(m.Key);
            _tailAnchorTs = Math.Max(_lastSeenTs, e.LastBlastTs);
        }
        State = RunState.Idle;
        ResetLinkWait();
        Parent = null;
        _members.Clear();
        _memberBlown.Clear();
        _volleyStanding.Clear();   // the watching ends with the run (switched off, chain off, drop-all, backstop or all gone)
        _streamMembers.Clear();
        _goLeg = null;
        _goRefill = null;
        _refills.Clear();
        _rethrows.Clear();    // a re-throw not taken by Plugin is not asked any more
        _cur = null;
    }

    public bool TryTakeEnded(out EndedRun e) => _ended.TryDequeue(out e!);

    /// <summary>
    /// DoCreate's own hard checks, independent of the gates above: a second create in this frame, own creates this start
    /// at the cap, links in this run at the cap. Plugin.cs keeps its own counters and turns the chain off forStart on any answer.
    /// caps = false (the stream with no count cap) checks only the second create in one frame.
    /// </summary>
    public static string? DoCreateCapProblem(long lastCreateFrame, long frame, int ownCreatesThisStart, int linksThisRun, bool caps = true)
    {
        if (lastCreateFrame == frame)
            return $"a second create in frame {frame}";
        if (!caps)
            return null;
        if (ownCreatesThisStart >= MaxOwnCreatesPerStart)
            return $"own creates this start {ownCreatesThisStart} (cap {MaxOwnCreatesPerStart})";
        if (linksThisRun >= MaxLinksPerRun)
            return $"links in this run {linksThisRun} (cap {MaxLinksPerRun})";
        return null;
    }
}
