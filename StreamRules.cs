// StreamRules.cs - Mutually Multiplying Mega Barrels: the plain numbers and rules of the stream.
//
// WHAT THIS FILE IS
//   On an accepted root the plugin launches a stream of own barrels at the root's spot. They come in slots of two: the RELAY of a
//   slot arrives from a bearing next to the previous slot's relay (it carries the flame on), the SPREAD from a bearing well away
//   from its relay. Each starts at a distance from the spot that grows with its flight time, flies on an inward spiral with a
//   parabolic height, tumbles and spins while it flies, and is set upright on arrival. The spot slowly follows the nearest large
//   monster (homing). A member the game removes at its +1 setup is replaced (refill); a member left standing while blasts are still
//   coming near it may be thrown again (re-throw). Launching stops when the member blasts keep missing the monster, when the cascade
//   breaks (members standing unblown, no blast near the spot), when nothing has blown for a while, or when a gate ends the run.
//   A barrel whose +0x92C gets bit 0x800 at its +1 setup is being removed by the game: it does not fly and is not counted as
//   standing, and its release without a blast is no surprise.
//   No game reads, no game calls, no SharpPluginLoader types: ChainLoop and Plugin act on these values.

using System.Numerics;

namespace MultiplyingMegaBarrels;

/// <summary>the flight phase of a member as Plugin reports it to ChainLoop (OnMemberFlight), for the per-member log.</summary>
public enum MemberPhase { Planned, Flying, Arrived, Stopped }

/// <summary>
/// what one homing step did (StreamRules.HomingStep; ChainLoop adds Frozen and Off). Moved = the spot moved; the rest are the
/// reasons it did not: Close (within HomingStopU of the monster), AtBound (at HomingMaxOffsetU from the root's spot), NoMonster (no
/// fresh live large monster), Height (the monster more than HomingMaxDyU above or below), TooFar (beyond HomingRangeU), Frozen (a member
/// was removed by the game at its +1 setup after the spot had moved), Off (the switch), Idle (no time passed).
/// </summary>
public enum HomingWhy { Moved, Close, AtBound, NoMonster, Height, TooFar, Frozen, Off, Idle }

public static class StreamRules
{
    public const int M = 120;                        // the per-root backstop
    public const int MissStreakStop = 10;            // this many member blasts in a row settled MISS: the miss stop (the last member, then no more)
    public const double FirstArrivalMs = 350;        // S1's planned arrival after the root's blast
    public const double ArrivalStepMs = 150;         // each next barrel's planned arrival this much later
    public const double LastArrivalStepMs = 30;      // the last one (S(M)) arrives only this much after S(M-1), so it dives into that blast
    public const double MinFlightS = 0.30;           // the flight time is clamped to 0.30..0.90 s
    public const double MaxFlightS = 0.90;           // longer than this: the launch WAITs ("schedule") until it fits
    public const double DefaultFrameMs = 1000.0 / 60;   // the +1 setup frame when the fps is not known
    public const double QuietS = 1.2;                // no blast of the run for this long: no more launches in this run
    public const double QuietNotBeforeMs = 500;      // ... but not before S1's planned arrival + 0.5 s
    public const int MaxStanding = 8;                // this run's members not blown + game barrels near the spot + the next one <= 8 (a WAIT)
    public const float NearSpotU = 1000f;            // a Standing game barrel within this of the spot counts for the stand cap
    public const int MaxTracked = 16;                // every tracked unblown barrel + the next one <= 16 (a WAIT; the BE4-sharing bound)
    // ---- pairs ----
    // static readonly as the other switches
    public static readonly bool Pairs = true;
    public const double SlotStepMs = 200;            // slot j arrives FirstArrivalMs + (j - 1) x 200 ms
    public const double RelayStepDeg = -60;          // the relay's end bearing turns this much from the previous slot's relay's (against its + sweep)
    public const double RelayMaxTurnDeg = 100;       // unused (the turn is always RelayStepDeg)
    public const double SpreadOffsetDeg = 90;        // the spread's end bearing is this much from its relay's ...
    public const double SpreadMinGapDeg = 30;        // ... never within this of it (a banned bearing moves, keeping this gap)
    // 12: in the model a normal run peaks at 10 members not blown (launched included), the same runs go on with 12 as with 16,
    // and 12 bounds what a break leaves standing
    public const int MaxStandingPairs = 12;          // the stand cap with pairs
    // the BE4 share cap. Every tracked unblown barrel (own and game, earlier runs' leftovers included) shares the two +0xBE4
    // two values of the root's hunter slot (Be4); the next launch waits while that count + 1 > 16. 16 from play: at most 9 stood at once with nothing
    // wrong; a normal pair run peaks at 10 (the model), so 16 leaves room for 6 leftovers before it waits
    public const int MaxTrackedPairs = 16;           // the BE4 share cap with pairs
    // own barrels left standing by earlier runs, between two runs (Plugin.StepTidy). A run never has more than 12 barrels of its own
    // standing (MaxStandingPairs), so with 16 - 12 = 4 left over the next run still has all of its room
    public const int MaxLeftover = 4;
    // right after a run a few more may stay: the hunter may be shooting at one already, and one the game is taking away starts no run
    public const int MaxJustLeft = 8;
    public const double JustLeftMs = 1000;
    public const float FarLeftoverU = 3000f;         // the ones farther than this from the hunter are taken away first
    public const double PairEarlyGraceMs = 100;      // the early slot rule: both members of a slot this long past their plan, unblown ...
    // ... and no blast of the run for more than this. The play logs have 0DC blasts after up to 495 ms of silence;
    // 250 ms would have stopped three runs (at S52, S16 and S18) that went on
    public const double PairQuietMs = 550;
    // the member rule (pairs). A member that arrived and stands unblown more than MemberStandMs ago with no blast of the run
    // (the root or a member, any cause) within MemberReachU of its landing point (3-D) in the last MemberQuietMs: launching stops. A
    // slot half blown (the relay stands, the spread blew far out) is not left to the stand cap any more. Replayed on the three logs it
    // fires before a later chain blast only where a monster's blast revived the cascade
    public const double MemberStandMs = 550;
    public const double MemberQuietMs = 550;
    public const float MemberReachU = 700f;
    // ---- ----
    // static readonly as the other switches (one line to turn off; the offline tests turn them off for their older checks)
    public static readonly bool Uncapped = true;     // (1) no count cap: no 120 per root, no 3000 per game start, no 300 links per run
    public static readonly bool Refill = true;       // (2) a member removed by the game at its +1 setup is replaced for its slot and role
    public static readonly bool Rethrow = true;      // (3) a member that arrived and stands unblown is flown again into the flame
    public static readonly bool LeftoverRoots = true;   // (4) an own leftover blown with no run active is a root like a placed barrel
    public static readonly bool SpotStop = true;     // (5) the spot rule: no blast near the spot for over 550 ms stops the launching at once
    /// <summary>VolleyN of an uncapped stream (no count cap; never reached: a link number is an int, so it saturates there).</summary>
    public const int Unbounded = int.MaxValue;
    // (1) the bounded per-run records: over MaxMemberRecords member records, the settled ones (blown, gone, removed, every member of
    // their slot settled) beyond the newest KeepMemberRecords are folded into the run's totals (PAIRS, RUN, STREAM members lines)
    public const int MaxMemberRecords = 160;
    public const int KeepMemberRecords = 96;
    public const int MemberLineListed = 40;          // the STREAM members line lists the last this many members (then "N earlier not listed")
    public const double RunBlastWindowMs = 1500;     // the run's blast positions kept this long (every rule looks back at most 550 ms) ...
    public const int MaxRunBlasts = 256;             // ... and at most this many
    public const int MaxBans = 12;                   // the most recent bearing bans kept (12 x 60 deg covers the circle)
    // (2) the refill: a replacement for the removed member's slot and role, planned at that slot's plan (its flight shortened), from
    // an allowed bearing (the bans); skipped when it cannot make it with the 0.30-s flight (the start then stays >= 800 u out: DistanceFor)
    public const int MaxRefillTries = 2;             // a replacement that is itself removed is replaced at most this many times per slot and role
    public const int MaxRefillQueue = 8;             // pending replacements at most (the oldest is dropped)
    // (3) the re-throw: a member standing unblown this long after its arrival, while a blast of the run came within SpotReachU of the
    // spot in the last SpotQuietMs (the flame is live) and a member is still on its way or the launching goes on, is lifted from where
    // it stands and flown again (an arc, no spiral, no homing) to TargetOffset from the spot at the bearing of the member it joins,
    // arriving with it (RethrowMinS..RethrowMaxS from now). At most MaxRethrows per barrel and one per frame
    public const double RethrowAfterMs = 300;        // before the cascade-broken slot rule (350 ms)
    public const int MaxRethrows = 2;
    public const double RethrowMinS = 0.4, RethrowMaxS = 0.6, RethrowDefaultS = 0.5;
    public const float RethrowMaxDyU = 300f;         // a barrel standing more than this above or below the spot is not re-thrown (a ledge)
    public const float RethrowMaxStartU = 2500f;     // ... nor one farther than this from the spot (horizontally)
    // a re-thrown barrel is aimed at the latest blast of the run near the spot (RethrowAim), so it lands where the flame is;
    // RethrowOffsetDeg (an offset from the end bearing of the member it joins) is not used
    public const double RethrowOffsetDeg = 45;
    // it is re-thrown only when a blast of the run came within MemberReachU of ITS landing point in the last
    // SpotQuietMs (not any blast within SpotReachU of the spot). after a transient hold (busy, flight hold, wind-down)
    // it may be asked again this long after (no re-throw counted)
    public const double RethrowHoldRetryMs = 50;
    // an own leftover of the run that just ended, set off by another barrel's blast (0DC) within TailWindowMs of that
    // run's end or of its last tail blast, is that run's tail (its own cascade), not a root: else, with no monster near, the runs
    // re-seed each other and the miss stop ends nothing. A placed (not own) barrel's blast within TailPlacedReachU of it in the last
    // TailWindowMs makes it a root again (the placed barrel's cascade)
    public const double TailWindowMs = 700;
    public const float TailPlacedReachU = 900f;
    // (5) the spot rule: once the run is past SpotArmMs, no blast of the run (the root, a member, an own leftover it set off) within
    // SpotReachU of the (homing) spot (3-D) for more than SpotQuietMs while a launched member is unblown (not lost) ends the launching.
    // Replayed on the play logs: 700 u would cut healthy runs (their relays blow 600-1000 u out); 800 u and 900 u cut none of them
    // (900 keeps a margin). SpotArmMs 1300: before it the ramp-up (members blowing 1000-2000 u out in flight) would cut a normal run
    // (one replay at +928, where a member lit the spot at +1158)
    public const float SpotReachU = 900f;
    public const double SpotQuietMs = 550;
    public const double SpotArmMs = 1300;
    // (1) the log: per run at most this many lines of each per-link / per-member kind (LINK, STREAM, CREATE, FLIGHT, ARRIVE, SETUP,
    // RELEASE, BLAST, VERDICT, ...); the rest are counted and named in one LOG line at the run's end (RUN / PAIRS / HOMING / REPLAN
    // lines are never held back)
    public const int MaxRunLinesPerKind = 600;

    /// <summary>
    /// the spot rule (5). unblownLaunched = a launched member not blown and not lost; msSinceSpotBlast = the time since the
    /// latest blast of the run within SpotReachU of the spot (+infinity or NaN when none). Fires only from SpotArmMs after the root's blast.
    /// </summary>
    public static bool SpotStopRule(bool unblownLaunched, double msSinceRoot, double msSinceSpotBlast) =>
        unblownLaunched && msSinceRoot >= SpotArmMs && !(msSinceSpotBlast <= SpotQuietMs);

    /// <summary>whether a blast at blastPos is within SpotReachU of the spot (3-D); false when either is not finite.</summary>
    public static bool WithinSpotReach(Vector3 blastPos, Vector3 spot) =>
        ChainRules.IsFinite(blastPos) && ChainRules.IsFinite(spot) && Vector3.Distance(blastPos, spot) <= SpotReachU;

    /// <summary>
    /// the re-throw's flight time (s) for a wanted arrival (ms from now): within RethrowMinS..RethrowMaxS; NaN (no re-throw)
    /// when the wanted arrival is not finite or not positive.
    /// </summary>
    public static double RethrowFlightS(double wantMsFromNow) =>
        !(wantMsFromNow > 0) || !double.IsFinite(wantMsFromNow) ? double.NaN : Math.Clamp(wantMsFromNow / 1000.0, RethrowMinS, RethrowMaxS);

    /// <summary>
    /// where a re-throw is aimed: the blast position blastPos, moved horizontally toward the spot so that it is
    /// at most SpotReachU from it (its height is the blast's; RethrowLeg lands the barrel at its own height). NaN when either is not finite.
    /// </summary>
    public static Vector3 RethrowAim(Vector3 blastPos, Vector3 spot)
    {
        if (!ChainRules.IsFinite(blastPos) || !ChainRules.IsFinite(spot))
            return new Vector3(float.NaN, float.NaN, float.NaN);
        var d = HorizDist(blastPos, spot);
        if (d <= SpotReachU)
            return blastPos;
        var k = SpotReachU / d;
        return new Vector3(spot.X + (blastPos.X - spot.X) * k, blastPos.Y, spot.Z + (blastPos.Z - spot.Z) * k);
    }

    /// <summary>
    /// the re-throw's leg: from where the barrel stands (start) to the aim (RethrowAim, the latest blast near the
    /// spot) at the barrel's own height (so the first point is where it stands: ArcRules.ArcPoint
    /// keeps the target's height), an arc with PeakFor(flightS), tumbling. Null with the problem when a value is not finite, the barrel
    /// stands over RethrowMaxDyU above or below the spot, farther than RethrowMaxStartU from it, or the aim is farther than SpotReachU
    /// from it (horizontally; RethrowAim keeps it within).
    /// </summary>
    public static ArcLeg? RethrowLeg(string name, int link, Vector3 start, Vector3 spot, Vector3 aim, double flightS, double arriveMs, string role, out string? problem)
    {
        problem = null;
        if (!ChainRules.IsFinite(start) || !ChainRules.IsFinite(spot) || !ChainRules.IsFinite(aim) || !double.IsFinite(flightS))
        {
            problem = "a value is not finite";
            return null;
        }
        if (Math.Abs(start.Y - spot.Y) > RethrowMaxDyU)
        {
            problem = $"it stands {start.Y - spot.Y:+0;-0} u above or below the spot (over {RethrowMaxDyU:0})";
            return null;
        }
        if (HorizDist(start, spot) > RethrowMaxStartU)
        {
            problem = $"it stands {HorizDist(start, spot):0} u from the spot (over {RethrowMaxStartU:0})";
            return null;
        }
        if (HorizDist(aim, spot) > SpotReachU + 1f)
        {
            problem = $"its aim is {HorizDist(aim, spot):0} u from the spot (over {SpotReachU:0})";
            return null;
        }
        var target = new Vector3(aim.X, start.Y, aim.Z);
        var dist = HorizDist(start, target);
        var dir = ArcRules.NormDeg(Math.Atan2(start.Z - target.Z, start.X - target.X) * 180.0 / Math.PI);
        return new ArcLeg(name, link, start, target, dist, dir, flightS, PeakFor(flightS), null, 0, true, arriveMs, role);
    }

    // a relay always turns RelayStepDeg from its anchor (its end bearing is what keeps the relay in reach of the slot before);
    // a banned start moves by the sweep instead: these changes of the planned sweep are tried in order (the first whose start bearing
    // is in no ban and whose sweep stays within RelayMinSweepDeg..RelayMaxSweepDeg is taken), at the full start distance. Other end
    // bearings (-80 / -40 / -100 ...) are mostly rejected by the same ban, and two adjacent bans could lock the turn at 0
    /// <summary>the changes of a relay's planned sweep tried in order when its start bearing is banned ([0] = none).</summary>
    public static readonly double[] RelaySweepTriesDeg = { 0, 20, -20, 40, -40, 60, -60, 80, -80, 100, 120 };
    public const double RelayMinSweepDeg = 30, RelayMaxSweepDeg = 270;   // a moved relay's sweep stays within these
    /// <summary>the spread's offsets from SpreadOffsetDeg tried in order (those that keep SpreadMinGapDeg from the relay).</summary>
    public static readonly double[] SpreadTriesDeg = { 0, 20, -20, 40, -40, 60, -60, 80, -80, 100, -100, 120, -120, 140, -140, 160, -160 };
    public const double BrokenAfterMs = 350;         // a member arrived and standing unblown for longer: the cascade is broken, launching stops (200 -> 350)
    public const float SpeedUps = 2500f;             // start distance = flight x 2500 u/s ...
    public const float MinStartDistance = 800f;      // ... clamped to 800..2000 u
    public const float StartDistance = 2000f;        // u (20 m): the largest start distance
    public const float TargetOffset = 150f;          // u: barrel i lands 150 u from the spot (its end bearing)
    public const double ScaleLowS = 0.3, ScaleHighS = 0.8;   // the sweep and the peak scale between these flight times
    public const double SweepLowDeg = 60, SweepDeg = 150;    // the bearing sweep at 0.3 s and at 0.8 s or longer
    public const float PeakLowH = 250f, PeakH = 600f;        // the peak (above the start / target line) at 0.3 s and at 0.8 s or longer
    public const double GoldenDeg = 137.50776405003785;   // 360 * (1 - 1 / golden ratio)
    public const double TumbleTurnsPerS = 2.5;       // full turns per second about the horizontal axis
    public const double YawTurns = 0.25;             // the slow yaw over the flight (90 deg)
    public const double SpinTurnsPerS = 1.5;         // full turns per second about the barrel's own long axis
    // the re-plan after near blasts
    public const float NearBlastU = 700f;            // a member blast within this of the spot is a near blast
    // both ways of making a member arrive earlier are OFF.
    // In the 23-run replay an earlier arrival can wait over 350 ms for its ignition and the cascade-broken rule ends the run (run 5: the
    // re-anchor put S16 in the slot of the stray S15, +2450 instead of +2600, standing 392 ms; 24 of 53 blasts, 50 with the re-anchor off).
    // static readonly, not const: a const false would make the guarded code unreachable (CS0162 is an error here). One line each to turn on
    // both stay OFF. ReplanPending is superseded by Reanchor (below)
    public static readonly bool RetimeInFlight = false;   // the speed-up of the earliest member in flight after a near blast
    public static readonly bool ReplanPending = false;    // the re-plan of the links not launched yet (ReplanNextMs); superseded by Reanchor
    public const double RetimeAfterMs = 200;         // the earliest member in flight is sped up to arrive this long after the latest near blast ...
    public const double MaxSpeedUp = 2.0;            // ... the rest of its flight at most this many times faster ...
    public const double MinRemainMs = 100;           // ... and never with less than this left
    public const double StopAfterMs = 700;           // nothing arrives within this of the latest near blast: launching stops (L3, no OFF). First set at
                                                     // 300; 700 because the play-test log has 52 gaps of 326..655 ms between near blasts after the first
                                                     // arrival in runs that went on (13 of 23 runs, most at about +2.2 s), while the 3 broken runs had
                                                     // 264..430 ms to their first stood member: no single gap separates them
    public const int EarlyBlastFrames = 3;           // a member blown within this many frames of its create away from the spot (an early stray) ...
    public const double EarlyPauseMs = 400;          // ... pauses the launching this long when EarlyPause is on
    // the early-stray pause is OFF. In the monster-effect case (the play-test log runs
    // 10 / 14: the 0x12DB202 effect lasted about 1.1-1.4 s) the pauses let only 3-4 strays happen, so the miss stop no longer comes
    // first; the later plans have passed meanwhile, the launches clamp to 0.30 s at the 35-ms floor and up to 8 members arrive long
    // after any blast and stand. Off, an early stray is only logged and counted. Static readonly, as RetimeInFlight; one line to turn on
    public static readonly bool EarlyPause = false;
    // the stop rule can also be armed from the root's blast (the root counts as the latest near blast for the stop rule
    // only, never for the re-plan) while no member near blast has happened, once a member launched in the run is past its planned
    // arrival (not in the normal ramp-up), so a stream whose members all blow away from the spot stops (StopNearMs with memberPastPlan).
    // OFF: in the 23-run replay it ends run 14 at link 8 (7 blasts, 0 left standing instead of 8) but also run 10, which left
    // nothing standing (7 of its 13 blasts, all early strays 800-2000 u out; the miss stop ended it at S13). The other 13 clean runs keep every blast. One line to turn on
    public static readonly bool StopFromRoot = false;
    public const double BanHalfDeg = 30;             // a bearing removed at setup bans this much either side for the rest of the run
    public const double BanDistanceFactor = 0.6;     // ... and the member moved to the next free golden-angle bearing starts at this of its distance
    public const int BanTries = 16;                  // golden-angle steps tried for a free bearing
    // the re-anchor of the schedule to the actual blasts. In the play-test log every chain (0DC) member blast within 800 u of the
    // spot came less than 150 ms before its plan (in steady state 50..140 ms: the normal catch in flight), so ReanchorDeadbandMs
    // leaves those runs as they were (23 replays: made, blown and left standing unchanged). A wider form (any cause, 1300 u, an
    // integrating lead) took ramp-up blasts near a member's own start as a lead and shortened most replays. The chain blasts near the
    // spot (596..772 u) came 150..200 ms before their plan, the ones farther out (960..1310 u, near their starts) 370..780 ms.
    // static readonly as the other switches (one line to turn off)
    // OFF with pairs (ChainLoop's property default is Reanchor && !Pairs). It never pulled a link in the play-test log (the largest
    // anchor lead was 129..148 ms, inside the 150-ms dead band), and with pairs the lead is set by the geometry instead: the relay turns
    // against its sweep, so a relay lit early is lit farther out on its path and the lead settles (about 130 ms in the model);
    // pulling the next slot earlier would shorten the slot step and move the blasts outward (a runaway)
    public static readonly bool Reanchor = true;
    public const double ReanchorDeadbandMs = 150;    // a chain blast this much (or less) before its member's plain plan pulls nothing
    public const double MaxPullMs = 300;             // the anchor pulls the links not launched yet at most this much earlier than their plain plan
    public const double ReanchorMinStepMs = 35;      // a re-anchored link is planned at least this long after the member it follows (the create floor)
    public const double ReanchorMinFlightS = 0.6;    // a plan earlier than the plain one never gives a flight shorter than this from now (start >= 1500 u)
    // only a chain blast within ReanchorNearU of the spot counts (3-D): the cascade at the spot. 800 u, not NearBlastU 700: the play-test log's
    // in-flight blasts at the spot reach ~800 u (742..772 u seen). A member blown farther out (near its own
    // start, 13..20 m) tells how far the cascade or a monster reaches, not when the spot burns
    public const float ReanchorNearU = 800f;
    // the 700-ms stop rule is also armed from a near blast before the run's first arrival (the ramp-up in flight)
    // once a member not blown is past its planned arrival with no near blast since its plan (StopNearMs). In a broken run seen in play every
    // member before the first stander blew in flight, so the first arrival was the first stander and the rule never armed. OFF:
    // in the ramp-up it fires on normal runs. Replay run 1:
    // S2 blew +376 ms 661 u out (near), S3..S5 763..1252 u out (in flight, beyond NearBlastU 700), S6 (plan +1100) blew +1297 at the
    // spot; at ~+1101 S6 is unblown past its plan with no near blast since +376, so "nothing arrives within 700 ms of +376" stops the
    // run at link 13 (44 -> 12 blasts). In the 23 replays it is armed in 19 and makes 17 worse (most stop at link 12..13). It cannot
    // help the broken run either: there the first stander S10 arrives +1700, within 700 ms of the latest near blast (S8 ~+1204), so
    // it counts as a fresh arrival and the 350-ms cascade-broken rule (~+2050) comes first. One line to turn on
    public static readonly bool StopFromFlight = false;
    // homing. The spot the members converge on follows the nearest live large monster; reads only (SPL's
    // monster list as HitJudge reads it), no game call. static readonly as the other switches
    public static readonly bool Homing = true;
    public const float HomingSpeedUps = 300f;        // the spot moves at most this fast (horizontally)
    public const float HomingMaxOffsetU = 1500f;     // never more than this from the root's spot (horizontally)
    public const float HomingStopU = 200f;           // it stops approaching this near the monster (horizontally)
    public const float HomingMaxDyU = 200f;          // no homing while the monster is more than this above or below the root's spot (cliffs, ledges)
    public const float HomingRangeU = 3000f;         // a monster farther than this from the spot (horizontally; HitJudge.Band) is not followed
    public const double HomingFreshMs = 500;         // a monster position read longer ago than this is not used
    public const double HomingMaxDtS = 0.1;          // one frame moves the spot at most this many seconds' worth (a hitch makes no jump)
    public const float HomingFreezeOffsetU = 50f;    // a member removed by the game at its +1 setup once the spot is this far from the root's: homing stops for the run ...
    // ... only when this is true. Off: in play the first removal froze homing in 14 of 17 runs, the monster walked off and the run
    // ended by the spot rule; a removal now only bans its bearing, homing goes on
    public static readonly bool FreezeHomingOnRemoval = false;
    public const int MaxHomingLines = 10000;         // HOMING member lines per start
    public const double BackstopS = 60;              // the watching of a run ends 60 s after the root's blast (no OFF)
    public const uint RemovedBit = 0x800;            // +0x92C bit 11 newly set at the +1 setup: the game is removing the barrel
    // pre-deploy the per-start caps last about 300 roots of 16 barrels (about 4 FLIGHT and 2 ARRIVE lines per barrel)
    public const int MaxFlightLines = 20000;         // FLIGHT lines (planned, start, stop, quat notes) per start (+ the per-frame ones: under the kind cap 40000)
    public const int MaxFlightFrameLines = 300;      // FLIGHT per-frame lines per start (the first FrameLinesPerFlight of each flight, moves)
    public const int FrameLinesPerFlight = 2;
    public const int MaxArriveLines = 10000;         // ARRIVE lines per start
    public const float BasisTolerance = 0.01f;       // a float in +0x190..+0x258 "equals" a rotation entry within this

    /// <summary>The base angle of a stream: [0, 360) from the frame of S1's plan.</summary>
    public static double BaseDeg(long frame) => ArcRules.NormDeg(ArcRules.Unit(frame, 0x53545245414DUL) * 360.0);

    /// <summary>The start bearing of barrel i (1..M): base + (i - 1) * the golden angle.</summary>
    public static double DirDeg(double baseDeg, int i) => ArcRules.NormDeg(baseDeg + (i - 1) * GoldenDeg);

    /// <summary>
    /// S(k+1)'s planned arrival after the root's blast (ms): FirstArrivalMs + k * ArrivalStepMs, k = i - 1. the backstop member
    /// (i = M) is planned as a last one (LastArrivalMs). A stream that ends for another reason than the miss stop or the backstop (the
    /// quiet rule, the cascade-broken stop, a cap or a gate) has no such last one: nothing else changes.
    /// </summary>
    public static double PlannedArrivalMs(int i) => i >= M && M >= 2 ? LastArrivalMs(M) : StepArrivalMs(i);

    /// <summary>The plain schedule: FirstArrivalMs + (i - 1) * ArrivalStepMs.</summary>
    public static double StepArrivalMs(int i) => FirstArrivalMs + (i - 1) * ArrivalStepMs;

    /// <summary>a last member S(i), i >= 2: planned LastArrivalStepMs after S(i-1)'s plain planned arrival (it dives into that blast).</summary>
    public static double LastArrivalMs(int i) => StepArrivalMs(i - 1) + LastArrivalStepMs;

    /// <summary>
    /// pre-deploy the planned arrival of the next link from the planned arrival of the last launched member that was
    /// not lost before its blast (removed at its +1 setup, its flight stopped before it arrived, or gone without a blast): that + 150 ms,
    /// or + 30 ms for a last link; FirstArrivalMs when there is none (S1, or every member before it was lost). With no member lost this
    /// equals StepArrivalMs(k) (LastArrivalMs(k) for a last link); a lost member leaves no 300-ms hole (S5 lost: S6 150 ms after S4).
    /// </summary>
    public static double NextArrivalMs(double? keptArriveMs, bool last) =>
        keptArriveMs is { } a && double.IsFinite(a) ? a + (last ? LastArrivalStepMs : ArrivalStepMs) : FirstArrivalMs;

    // ---- pairs ----

    /// <summary>the arrival slot of link k (1-based): (k + 1) / 2 (S1 and S2 are slot 1).</summary>
    public static int SlotOf(int k) => (k + 1) / 2;

    /// <summary>whether link k is its slot's relay (odd) or its spread (even).</summary>
    public static bool IsRelay(int k) => k % 2 == 1;

    /// <summary>"RELAY" or "SPREAD" for link k.</summary>
    public static string RoleOf(int k) => IsRelay(k) ? "RELAY" : "SPREAD";

    /// <summary>the plain planned arrival of slot j (no member lost): FirstArrivalMs + (j - 1) x SlotStepMs.</summary>
    public static double SlotArrivalMs(int j) => FirstArrivalMs + (Math.Max(j, 1) - 1) * SlotStepMs;

    /// <summary>
    /// the planned arrival of the next slot (its relay) from the planned arrival of the last launched member not lost before its
    /// blast (the previous slot's spread or relay: both share their slot's plan): that + SlotStepMs, or + LastArrivalStepMs for the last
    /// slot; FirstArrivalMs when there is none. With no member lost this is SlotArrivalMs(j) (the last slot: SlotArrivalMs(j - 1) + 30).
    /// </summary>
    public static double NextSlotMs(double? keptArriveMs, bool last) =>
        keptArriveMs is { } a && double.IsFinite(a) ? a + (last ? LastArrivalStepMs : SlotStepMs) : FirstArrivalMs;

    /// <summary>the relay of the stream's last slot (the backstop): k + 1 >= n, so its spread is link n.</summary>
    public static bool RelayOfLastSlot(int k, int n) => IsRelay(k) && k + 1 >= n;

    /// <summary>member blasts in a row settled MISS for the miss stop: MissStreakStop, x 2 with pairs (10 slots of two).</summary>
    public static int MissStopFor(bool pairs) => pairs ? 2 * MissStreakStop : MissStreakStop;

    /// <summary>the stand cap (MaxStanding, MaxStandingPairs with pairs).</summary>
    public static int StandCapFor(bool pairs) => pairs ? MaxStandingPairs : MaxStanding;

    /// <summary>the tracked cap (MaxTracked, MaxTrackedPairs with pairs).</summary>
    public static int TrackedCapFor(bool pairs) => pairs ? MaxTrackedPairs : MaxTracked;

    /// <summary>the stand-cap wait with the cap for pairs or not.</summary>
    public static bool StandCapWait(int members, int gameNear, bool pairs) => members + gameNear + 1 > StandCapFor(pairs);

    /// <summary>the tracked-cap wait with the cap for pairs or not.</summary>
    public static bool TrackedCapWait(int trackedUnblown, bool pairs) => trackedUnblown + 1 > TrackedCapFor(pairs);

    /// <summary>the signed turn from a to b in degrees, -180..180 (+ counter-clockwise, as the sweep); NaN when either is not finite.</summary>
    public static double SignedTurnDeg(double a, double b) =>
        double.IsFinite(a) && double.IsFinite(b) ? ((b - a) % 360 + 540) % 360 - 180 : double.NaN;

    /// <summary>
    /// the end bearing a pair member takes: the candidates anchor + tries[i] in order (those allowed), the first whose START
    /// bearing (end - sweepDeg; the bans are start bearings: a start point the game removed) is in no ban. tried = its index (0: the
    /// planned bearing), -1 when every allowed candidate is banned (then the first allowed one is kept); NaN when none is allowed.
    /// </summary>
    public static double ChooseEndDeg(double anchorDeg, IReadOnlyList<double> tries, Func<double, bool> allowed, double sweepDeg,
        IReadOnlyCollection<double>? bans, out int tried)
    {
        tried = -1;
        var keep = double.NaN;
        if (!double.IsFinite(anchorDeg) || !double.IsFinite(sweepDeg))
            return keep;
        for (var i = 0; i < tries.Count; i++)
        {
            var end = ArcRules.NormDeg(anchorDeg + tries[i]);
            if (!allowed(end))
                continue;
            if (!double.IsFinite(keep))
                keep = end;
            if (!Banned(ArcRules.NormDeg(end - sweepDeg), bans))
            {
                tried = i;
                return end;
            }
        }
        return keep;
    }

    /// <summary>
    /// the relay's end bearing: anchorDeg (the previous slot's relay's end bearing, or its spread's when that relay
    /// was lost before its blast: RelayAnchorDeg) turned by RelayStepDeg, always (a ban moves the relay's start by its sweep instead,
    /// RelaySweepDeg). Slot 1 (anchorDeg NaN) ends at the base bearing baseDeg.
    /// </summary>
    public static double RelayEndDeg(double anchorDeg, double baseDeg) =>
        ArcRules.NormDeg(double.IsFinite(anchorDeg) ? anchorDeg + RelayStepDeg : baseDeg);

    /// <summary>
    /// the anchor of the next slot's relay: the previous slot's relay's end bearing, or, when that relay was lost
    /// before its blast (removed by the game at its +1 setup, its flight stopped, gone) and the slot's spread was not, the spread's
    /// end bearing (the member that really came in there; turning from the lost relay would leave a 150-deg gap to the next relay).
    /// NaN when neither is finite.
    /// </summary>
    public static double RelayAnchorDeg(double prevRelayEndDeg, bool prevRelayLost, double prevSpreadEndDeg, bool prevSpreadLost) =>
        prevRelayLost && !prevSpreadLost && double.IsFinite(prevSpreadEndDeg) ? prevSpreadEndDeg
        : double.IsFinite(prevRelayEndDeg) ? prevRelayEndDeg
        : double.IsFinite(prevSpreadEndDeg) ? prevSpreadEndDeg : double.NaN;

    /// <summary>
    /// the relay's sweep for its end bearing endDeg: the planned sweep plannedSweepDeg changed by the first of
    /// RelaySweepTriesDeg that keeps it within RelayMinSweepDeg..RelayMaxSweepDeg and puts its start bearing (end - sweep) in no ban.
    /// tried = the index taken (0: the planned sweep), -1 when every sweep tried is banned (then the planned sweep is kept: the start
    /// stays at its full distance in the ban, and the next relay turns on as planned, so nothing locks).
    /// </summary>
    public static double RelaySweepDeg(double endDeg, double plannedSweepDeg, IReadOnlyCollection<double>? bans, out int tried)
    {
        tried = -1;
        if (!double.IsFinite(endDeg) || !double.IsFinite(plannedSweepDeg))
            return plannedSweepDeg;
        for (var i = 0; i < RelaySweepTriesDeg.Length; i++)
        {
            var sweep = plannedSweepDeg + RelaySweepTriesDeg[i];
            if (sweep < RelayMinSweepDeg - 1e-9 || sweep > RelayMaxSweepDeg + 1e-9)
                continue;
            if (!Banned(ArcRules.NormDeg(endDeg - sweep), bans))
            {
                tried = i;
                return sweep;
            }
        }
        return plannedSweepDeg;
    }

    /// <summary>
    /// the spread's end bearing: its relay's end bearing + SpreadOffsetDeg, moved by the first of SpreadTriesDeg whose start
    /// bearing is in no ban, never within SpreadMinGapDeg of the relay's end bearing.
    /// </summary>
    public static double SpreadEndDeg(double relayEndDeg, double sweepDeg, IReadOnlyCollection<double>? bans, out int tried) =>
        ChooseEndDeg(relayEndDeg + SpreadOffsetDeg, SpreadTriesDeg, e => ArcRules.TurnDeg(e, relayEndDeg) >= SpreadMinGapDeg - 1e-9, sweepDeg, bans, out tried);

    /// <summary>
    /// the early slot rule: a slot whose made members all arrived (none blown, none lost) is past its planned arrival
    /// (slotPlanMs) by PairEarlyGraceMs and no blast of the run (the root or a member) came for more than PairQuietMs (msSinceLastBlast;
    /// 550 ms, the play logs have chain blasts after up to 495 ms of silence).
    /// </summary>
    public static bool PairEarlyStop(bool allArrivedUnblown, double msSinceRoot, double slotPlanMs, double msSinceLastBlast) =>
        allArrivedUnblown && double.IsFinite(slotPlanMs) && msSinceRoot >= slotPlanMs + PairEarlyGraceMs && msSinceLastBlast > PairQuietMs;

    /// <summary>
    /// the member rule (pairs). A member that arrived msSinceArrival ago and stands unblown (none blown, not lost)
    /// stops the launching once that is more than MemberStandMs and no blast of the run (the root or a member, any cause) came within
    /// MemberReachU of its landing point (3-D) in the last MemberQuietMs: msSinceReachBlast is the time since the latest such blast
    /// (+infinity or NaN when none).
    /// </summary>
    public static bool MemberStandStop(double msSinceArrival, double msSinceReachBlast) =>
        double.IsFinite(msSinceArrival) && msSinceArrival > MemberStandMs && !(msSinceReachBlast <= MemberQuietMs);

    /// <summary>whether a blast at blastPos is within MemberReachU of a landing point (3-D); false when either is not finite.</summary>
    public static bool WithinMemberReach(Vector3 blastPos, Vector3 landing) =>
        ChainRules.IsFinite(blastPos) && ChainRules.IsFinite(landing) && Vector3.Distance(blastPos, landing) <= MemberReachU;

    /// <summary>
    /// the flight of pair member k of n (slot (k + 1) / 2; the odd link is the RELAY, the even one the SPREAD) for the spot,
    /// planned in frame, with flight time flightS (clamped) and planned arrival arriveMs (the slot's). anchorDeg is the relay's anchor
    /// (RelayAnchorDeg: the previous slot's relay's end bearing, or its spread's when that relay was lost; NaN for slot 1: the base
    /// bearing from the frame), relayEndDeg its own relay's end bearing (the spread; NaN for a relay). Both sweep + (counter-clockwise)
    /// to their end bearing (SweepSizeFor; start bearing = end - sweep). a relay always ends RelayStepDeg from its anchor;
    /// a banned start moves by the sweep (RelaySweepDeg) at the full start distance, and stays in the ban at the planned sweep when every
    /// sweep tried is banned. A spread takes the first allowed end bearing whose start is in no ban (SpreadEndDeg) at the full distance;
    /// only when all are banned does it keep the planned one at BanDistanceFactor of its distance (not under MinStartDistance). endDeg is
    /// the end bearing taken. Null with the problem as Leg, and for a spread without its relay's bearing or a relay of slot 2.. without
    /// an anchor.
    /// n may be Unbounded (the stream with no count cap). fixedEndDeg (finite, a relay only): the end bearing is this instead of
    /// the anchor's turn (the refill of a relay keeps the removed relay's end bearing; its sweep still moves off a ban).
    /// </summary>
    public static ArcLeg? PairLeg(int k, int n, Vector3 spot, long frame, double anchorDeg, double relayEndDeg, double flightS, double arriveMs,
        out string? problem, out double endDeg, IReadOnlyCollection<double>? bans = null, double fixedEndDeg = double.NaN)
    {
        flightS = FlightFor(flightS);
        problem = null;
        endDeg = double.NaN;
        if (n < 1 || (n > M && n != Unbounded))
        {
            problem = $"stream size {n} is not 1..{M}";
            return null;
        }
        if (k < 1 || k > n)
        {
            problem = $"link {k} has no flight (the stream has {n})";
            return null;
        }
        if (!ChainRules.IsFinite(spot))
        {
            problem = $"the spot {ChainRules.V(spot)} is not finite";
            return null;
        }
        var relay = IsRelay(k);
        var j = SlotOf(k);
        if (relay && j >= 2 && !double.IsFinite(anchorDeg) && !double.IsFinite(fixedEndDeg))
        {
            problem = $"S{k} (relay of slot {j}) needs the previous slot's relay or spread bearing (not planned in this run)";
            return null;
        }
        if (!relay && !double.IsFinite(relayEndDeg))
        {
            problem = $"S{k} (spread of slot {j}) needs its relay's bearing (S{k - 1} was not planned in this run)";
            return null;
        }
        var planned = SweepSizeFor(flightS);
        var sweep = planned;
        var dist = DistanceFor(flightS);
        int tried;
        if (relay)
        {
            endDeg = double.IsFinite(fixedEndDeg) ? ArcRules.NormDeg(fixedEndDeg) : RelayEndDeg(j >= 2 ? anchorDeg : double.NaN, BaseDeg(frame));   // a refill keeps it
            sweep = RelaySweepDeg(endDeg, planned, bans, out tried);   // the full distance, moved or not
        }
        else
        {
            endDeg = SpreadEndDeg(relayEndDeg, planned, bans, out tried);
            if (tried < 0)
                dist = Math.Max(MinStartDistance, (float)(dist * BanDistanceFactor));   // every allowed bearing banned: the planned one, closer
        }
        if (!double.IsFinite(endDeg) || !double.IsFinite(sweep))
        {
            problem = $"S{k}: no end bearing";
            return null;
        }
        var dir = ArcRules.NormDeg(endDeg - sweep);
        var start = ArcRules.StartPoint(spot, dir, dist);
        var target = ArcRules.StartPoint(spot, endDeg, TargetOffset);
        if (!ChainRules.IsFinite(start) || !ChainRules.IsFinite(target))
        {
            problem = $"the start point {ChainRules.V(start)} or the target {ChainRules.V(target)} is not finite";
            return null;
        }
        var moved = tried == 0 ? ""
            : relay ? tried > 0 ? $"; the planned start bearing {ArcRules.NormDeg(endDeg - planned):0.0} deg was banned: sweep {sweep:0} deg instead of {planned:0} " +
                                  $"(the same end bearing), start {dist:0} u out"
                                : $"; every relay sweep tried puts the start in a ban: the planned sweep kept, start {dist:0} u out"
            : tried > 0 ? $"; the planned start bearing was banned: moved to the next free end bearing, start {dist:0} u out"
                        : $"; every allowed start bearing is banned: the planned one kept, {dist:0} u out";
        var role = relay
            ? j >= 2 ? double.IsFinite(anchorDeg)
                         ? $"RELAY of slot {j}: end bearing {endDeg:0.0} deg, turned {SignedTurnDeg(anchorDeg, endDeg):+0;-0;0} deg from its anchor{moved}"
                         // a refill has no anchor (NaN); it keeps the removed member's end bearing
                         : $"RELAY of slot {j}: end bearing {endDeg:0.0} deg, kept from the removed member it replaces{moved}"
                     : $"RELAY of slot 1: end bearing {endDeg:0.0} deg (the base bearing){moved}"
            : $"SPREAD of slot {j}: end bearing {endDeg:0.0} deg, {SignedTurnDeg(relayEndDeg, endDeg):+0;-0;0} deg from its relay S{k - 1}{moved}";
        return new ArcLeg($"S{k}", k, start, target, dist, dir, flightS, PeakFor(flightS), spot, sweep, true, arriveMs, role);
    }

    // ---- the re-plan after near blasts ----

    /// <summary>a blast within NearBlastU of the spot (3-D distance) is a near blast; a position that is not finite is not.</summary>
    public static bool NearBlast(Vector3 pos, Vector3 spot) => ChainRules.IsFinite(pos) && ChainRules.IsFinite(spot) && NearBlast(Vector3.Distance(pos, spot));

    /// <summary>the same for a distance from the spot.</summary>
    public static bool NearBlast(float distance) => distance <= NearBlastU;

    /// <summary>
    /// the planned arrival of the next link (ms after the root's blast). baseMs is the plain plan (NextArrivalMs). Before the
    /// run's first near blast (lastNearMs NaN) it is baseMs. After one it is at most ArrivalStepMs (LastArrivalStepMs for a last link)
    /// after the later of the latest near blast and the latest planned arrival of the members launched and still on their way
    /// (latestOnWayMs, null when none): min(baseMs, max(lastNearMs, latestOnWayMs) + step). With no member lost or blown away from
    /// the spot this is baseMs (the latest member on its way is the one before); when members ahead blew early, it closes up.
    /// </summary>
    public static double ReplanNextMs(double baseMs, double? latestOnWayMs, double lastNearMs, bool last)
    {
        if (!double.IsFinite(lastNearMs))
            return baseMs;
        var anchor = latestOnWayMs is { } l && double.IsFinite(l) ? Math.Max(l, lastNearMs) : lastNearMs;
        var re = anchor + (last ? LastArrivalStepMs : ArrivalStepMs);
        return double.IsFinite(baseMs) ? Math.Min(baseMs, re) : re;
    }

    /// <summary>
    /// the arrival a launch now actually gives for a planned arrival: the plan, or, when the plan is too close for MinFlightS
    ///, now + one frame + MinFlightS. NaN in, NaN out.
    /// </summary>
    public static double EffectiveArrivalMs(double arriveMs, double msSinceRoot, double frameMs)
    {
        var raw = RawFlightAt(arriveMs, msSinceRoot, frameMs);
        return !double.IsFinite(raw) ? double.NaN : raw < MinFlightS ? msSinceRoot + frameMs + MinFlightS * 1000 : arriveMs;
    }

    /// <summary>
    /// whether the earliest member on its way (planned arrival earliestMs) is sped up after a near blast at lastNearMs: only when
    /// it would arrive more than RetimeAfterMs after it. The wanted arrival is then lastNearMs + RetimeAfterMs.
    /// </summary>
    public static bool RetimeWanted(double earliestMs, double lastNearMs) =>
        double.IsFinite(earliestMs) && double.IsFinite(lastNearMs) && earliestMs > lastNearMs + RetimeAfterMs;

    /// <summary>
    /// the speed-up of a member in flight is switched by RetimeInFlight (ChainLoop.RetimeInFlight, from StreamRules.RetimeInFlight):
    /// off, no member in flight is ever retimed (no request, Plugin's StepRetimes has nothing to do).
    /// </summary>
    public static bool RetimeAsk(bool retimeInFlight, double earliestMs, double lastNearMs) => retimeInFlight && RetimeWanted(earliestMs, lastNearMs);

    /// <summary>
    /// the new remaining flight time (ms) of a flight with oldRemainMs left that should arrive in wantRemainMs: the wanted one,
    /// but the rest of the flight at most MaxSpeedUp times faster (not under oldRemainMs / MaxSpeedUp), never under MinRemainMs and never
    /// slower than now (at most oldRemainMs). A flight with MinRemainMs or less left, or values that are not finite, keep oldRemainMs.
    /// </summary>
    public static double RetimeRemainMs(double oldRemainMs, double wantRemainMs)
    {
        if (!double.IsFinite(oldRemainMs) || !(oldRemainMs > MinRemainMs) || !double.IsFinite(wantRemainMs))
            return oldRemainMs;
        var r = Math.Max(wantRemainMs, Math.Max(oldRemainMs / MaxSpeedUp, MinRemainMs));
        return Math.Min(r, oldRemainMs);
    }

    /// <summary>
    /// s of a sped-up flight: at the retime it was sR; the rest (1 - sR) is covered linearly in remainS from then (elapsedS
    /// since the retime), so s is continuous at the retime (only its rate changes) and reaches 1 at the new arrival. 0..1.
    /// </summary>
    public static double RetimedProgress(double sR, double elapsedS, double remainS)
    {
        sR = double.IsFinite(sR) ? Math.Clamp(sR, 0, 1) : 0;
        if (!(remainS > 0))
            return 1;
        if (!(elapsedS > 0))
            return sR;
        return Math.Min(1.0, sR + (1 - sR) * elapsedS / remainS);
    }

    /// <summary>
    /// stop rule: after a near blast at lastNearMs, the launching stops when nothing arrives within StopAfterMs of it: neither a
    /// member on its way (earliestOnWayMs, NaN when none) nor the link being evaluated (nextMs, its effective arrival). NaN lastNearMs
    /// (no member near blast yet) never stops.
    /// </summary>
    public static bool ReplanStop(double lastNearMs, double earliestOnWayMs, double nextMs)
    {
        if (!double.IsFinite(lastNearMs))
            return false;
        var limit = lastNearMs + StopAfterMs;
        return !(earliestOnWayMs <= limit) && !(nextMs <= limit);
    }

    /// <summary>
    /// stop rule, its arming: the near blast the stop rule measures from, or NaN (not armed). Only a near blast at or after the
    /// run's first arrival (firstArrivalMs, NaN before one) arms it. Before a member has reached the spot the stream is in its ramp-up
    /// (the first members fly 0.3..0.9 s and blow in flight in the root's blast), and the play-test log's runs 2, 5 and 6 replayed with the
    /// rule armed from the first near blast stop at their 8th or 9th link, while 13..53 members blew after that.
    /// </summary>
    public static double StopNearMs(double lastNearMs, double firstArrivalMs) => lastNearMs >= firstArrivalMs ? lastNearMs : double.NaN;

    /// <summary>
    /// the stop rule's arming with the root's blast. As StopNearMs(lastNearMs, firstArrivalMs) when that is armed; else,
    /// when fromRoot (StopFromRoot), a member launched in the run is past its planned arrival (memberPastPlan) and no member near blast
    /// has happened yet (lastNearMs NaN), the root's blast (0 ms) is the latest near blast for the stop rule only; else NaN. A member
    /// near blast before the first arrival is the normal ramp-up (members blowing in flight in the root's blast) and keeps the rule
    /// unarmed as before: the replay with that near blast as the anchor stops 12 of the 14 clean runs at link 11.
    /// </summary>
    public static double StopNearMs(double lastNearMs, double firstArrivalMs, bool memberPastPlan, bool fromRoot)
    {
        var armed = StopNearMs(lastNearMs, firstArrivalMs);
        if (double.IsFinite(armed) || !fromRoot || !memberPastPlan || double.IsFinite(lastNearMs))
            return armed;
        return 0;
    }

    /// <summary>
    /// the arming with StopFromFlight. As StopNearMs(lastNearMs, firstArrivalMs, memberPastPlan, fromRoot) when
    /// that is armed; else, when fromFlight, a member near blast has happened (lastNearMs, the ramp-up in flight included) and the
    /// earliest member not blown, not lost, whose planned arrival has passed (unblownPastPlanMs, NaN when none) is planned after it
    /// (no near blast since that plan), lastNearMs; else NaN. Before a member stands past its plan nothing changes.
    /// </summary>
    public static double StopNearMs(double lastNearMs, double firstArrivalMs, bool memberPastPlan, bool fromRoot, double unblownPastPlanMs, bool fromFlight)
    {
        var armed = StopNearMs(lastNearMs, firstArrivalMs, memberPastPlan, fromRoot);
        if (double.IsFinite(armed) || !fromFlight || !double.IsFinite(lastNearMs) || !double.IsFinite(unblownPastPlanMs))
            return armed;
        return lastNearMs < unblownPastPlanMs ? lastNearMs : double.NaN;
    }

    /// <summary>
    /// stop rule: the earliest arrival it compares, the earlier of the earliest member on its way (its planned arrival) and the
    /// earliest member that arrived and still stands within BrokenAfterMs (its arrival time); NaN when neither. A sped-up member
    /// arrives early and stands for the blast to reach it: that is the 350-ms cascade-broken rule's case, not "nothing arrives".
    /// </summary>
    public static double EarliestArrivalMs(double earliestOnWayMs, double freshArrivedMs) =>
        double.IsFinite(earliestOnWayMs) && double.IsFinite(freshArrivedMs) ? Math.Min(earliestOnWayMs, freshArrivedMs)
        : double.IsFinite(earliestOnWayMs) ? earliestOnWayMs : freshArrivedMs;

    // ---- the re-anchor of the schedule to the actual blasts ----

    /// <summary>
    /// whether a member blast counts for the re-anchor: set off by another barrel (cause 0DC, BlastCause.Chain; a
    /// monster attack 0x12DB202, the Slinger, a weapon or unknown do not) and within ReanchorNearU of the spot (3-D; not finite: no).
    /// </summary>
    public static bool ReanchorCounts(Vector3 pos, Vector3 spot, BlastCause cause) =>
        cause == BlastCause.Chain && ChainRules.IsFinite(pos) && ChainRules.IsFinite(spot) && Vector3.Distance(pos, spot) <= ReanchorNearU;

    /// <summary>
    /// the pull an anchor gives: how far its blast (blastMs) came before its member's plain plan (plainMs, the plan
    /// it had without any re-anchor), beyond ReanchorDeadbandMs, at most MaxPullMs; 0 when not finite. Relative to the plain plan, so a
    /// member already pulled that blows at its own plan gives no more than its own pull: nothing builds up.
    /// </summary>
    public static double AnchorPullMs(double plainMs, double blastMs)
    {
        var lead = plainMs - blastMs;
        return double.IsFinite(lead) ? Math.Clamp(lead - ReanchorDeadbandMs, 0, MaxPullMs) : 0;
    }

    /// <summary>
    /// the wanted planned arrival of a link from the anchor: its plain plan (plainMs) less the anchor's pull
    /// (pullMs), but not closer than ReanchorMinStepMs after the member it follows (keptArriveMs; a last link keeps its
    /// LastArrivalStepMs) and never later than plainMs. NaN plainMs: NaN; NaN keptArriveMs: no floor; NaN pull: no pull.
    /// The caller takes it only when earlier than the plain step after the member it follows and applies PullHeadroom and PullFloorMs.
    /// </summary>
    public static double AnchoredArrivalMs(double plainMs, double pullMs, double keptArriveMs, bool last)
    {
        if (!double.IsFinite(plainMs))
            return double.NaN;
        var want = plainMs - (double.IsFinite(pullMs) ? Math.Clamp(pullMs, 0, MaxPullMs) : 0);
        if (double.IsFinite(keptArriveMs))
            want = Math.Max(want, keptArriveMs + Math.Min(last ? LastArrivalStepMs : ArrivalStepMs, ReanchorMinStepMs));
        return Math.Min(plainMs, want);
    }

    /// <summary>
    /// the earliest planned arrival a link planned earlier than its plain plan may have when launched now: now +
    /// one frame + ReanchorMinFlightS (its start is then DistanceFor(0.6) = 1500 u out or more).
    /// </summary>
    public static double PullFloorMs(double msSinceRoot, double frameMs) => msSinceRoot + frameMs + ReanchorMinFlightS * 1000;

    /// <summary>
    /// whether a link may be pulled earlier: after it, the live cap (live + 1 + 1 <= ChainLoop.MaxLive), the stand
    /// cap (this run's members not blown + game barrels near + 1 + 1 <= MaxStanding) and the tracked cap (+ 1 + 1 <= MaxTracked) still
    /// have room for one more, so a pulled launch does not make the next one wait.
    /// </summary>
    public static bool PullHeadroom(int live, int standMembers, int gameNear, int tracked) =>
        live + 2 <= ChainLoop.MaxLive && standMembers + gameNear + 2 <= MaxStanding && tracked + 2 <= MaxTracked;

    // ---- homing ----

    /// <summary>
    /// a monster list entry homing may follow: its fields were read (Read), its position is readable and finite, its health
    /// was read and is above 0, and it is a large monster (HitJudge.EmAllowed, the same list as the hit judge).
    /// </summary>
    public static bool HomingCandidate(bool read, bool posReadable, bool posOk, Vector3 pos, bool healthOk, float health, int em) =>
        read && posReadable && posOk && ChainRules.IsFinite(pos) && healthOk && float.IsFinite(health) && health > 0 && HitJudge.EmAllowed(em);

    /// <summary>the candidate nearest to the spot (horizontally), or null when there is none (positions not finite are skipped).</summary>
    public static Vector3? NearestMonster(IEnumerable<Vector3>? candidates, Vector3 spot)
    {
        if (candidates is null || !ChainRules.IsFinite(spot))
            return null;
        Vector3? best = null;
        var bestD = float.MaxValue;
        foreach (var c in candidates)
        {
            if (!ChainRules.IsFinite(c))
                continue;
            var d = HorizDist(c, spot);
            if (d < bestD)
            {
                bestD = d;
                best = c;
            }
        }
        return best;
    }

    /// <summary>
    /// the monster homing follows: the candidate nearest to the spot (horizontally) among those that pass
    /// HomingStep's gates (within HomingMaxDyU of the root spot's height and within HomingRangeU of the spot, horizontally); when none
    /// passes, the nearest of all (so HomingStep says Height or TooFar); null when there is no finite candidate. A monster on a ledge
    /// nearer than one on the ground no longer keeps the spot from following the one on the ground.
    /// </summary>
    public static Vector3? HomingTarget(IEnumerable<Vector3>? candidates, Vector3 spot, Vector3 rootSpot)
    {
        if (candidates is null)
            return null;
        var list = candidates as IReadOnlyCollection<Vector3> ?? candidates.ToList();
        if (ChainRules.IsFinite(rootSpot) && ChainRules.IsFinite(spot))
        {
            var ok = NearestMonster(list.Where(c => ChainRules.IsFinite(c) && Math.Abs(c.Y - rootSpot.Y) <= HomingMaxDyU && HorizDist(c, spot) <= HomingRangeU), spot);
            if (ok is not null)
                return ok;
        }
        return NearestMonster(list, spot);
    }

    /// <summary>
    /// one homing step of the spot (dtS seconds, clamped to 0..HomingMaxDtS) toward monster (null = none). The spot moves
    /// horizontally only (its y is the root spot's), at most HomingSpeedUps x dt, stops HomingStopU from the monster and never goes
    /// more than HomingMaxOffsetU from the root's spot (the step is projected onto that disc, which never lengthens it). No step when
    /// there is no monster, the monster is more than HomingMaxDyU above or below the root's spot, or farther than HomingRangeU from
    /// the spot. why says which; the spot returned is always finite (the old spot, or the root's spot, when anything is not).
    /// </summary>
    public static Vector3 HomingStep(Vector3 spot, Vector3 rootSpot, Vector3? monster, double dtS, out HomingWhy why)
    {
        if (!ChainRules.IsFinite(rootSpot))
        {
            why = HomingWhy.NoMonster;
            return spot;
        }
        if (!ChainRules.IsFinite(spot))
            spot = rootSpot;
        spot.Y = rootSpot.Y;
        if (monster is not { } m || !ChainRules.IsFinite(m))
        {
            why = HomingWhy.NoMonster;
            return spot;
        }
        if (Math.Abs(m.Y - rootSpot.Y) > HomingMaxDyU)
        {
            why = HomingWhy.Height;
            return spot;
        }
        var hx = m.X - spot.X;
        var hz = m.Z - spot.Z;
        var dist = MathF.Sqrt(hx * hx + hz * hz);
        if (dist > HomingRangeU)
        {
            why = HomingWhy.TooFar;
            return spot;
        }
        if (dist <= HomingStopU)
        {
            why = HomingWhy.Close;
            return spot;
        }
        var dt = double.IsFinite(dtS) ? Math.Clamp(dtS, 0, HomingMaxDtS) : 0;
        var step = (float)Math.Min(HomingSpeedUps * dt, dist - HomingStopU);
        if (!(step > 0))
        {
            why = HomingWhy.Idle;
            return spot;
        }
        var ox = spot.X + hx / dist * step - rootSpot.X;
        var oz = spot.Z + hz / dist * step - rootSpot.Z;
        var off = MathF.Sqrt(ox * ox + oz * oz);
        var bound = false;
        if (off > HomingMaxOffsetU)
        {
            ox *= HomingMaxOffsetU / off;
            oz *= HomingMaxOffsetU / off;
            bound = true;
        }
        var next = new Vector3(rootSpot.X + ox, rootSpot.Y, rootSpot.Z + oz);
        if (!ChainRules.IsFinite(next))
        {
            why = HomingWhy.NoMonster;
            return spot;
        }
        why = bound && HorizDist(next, spot) < 0.5f ? HomingWhy.AtBound : HomingWhy.Moved;
        return next;
    }

    /// <summary>the part of the spot's move a member in flight follows at s: smoothstep 3 s^2 - 2 s^3 (0 at its start, 1 at its arrival).</summary>
    public static double HomingBlend(double s)
    {
        if (!(s > 0))
            return 0;
        if (s >= 1)
            return 1;
        return s * s * (3 - 2 * s);
    }

    /// <summary>
    /// the shift of a member's point at s: HomingBlend(s) x (spotNow - spotAtLaunch), horizontal only (its heights are its own
    /// leg's). Not finite in: no shift.
    /// </summary>
    public static Vector3 HomingOffset(Vector3 spotNow, Vector3 spotAtLaunch, double s) => HomingOffset(HomingDelta(spotNow, spotAtLaunch), s);

    /// <summary>the same from the move itself (delta, horizontal).</summary>
    public static Vector3 HomingOffset(Vector3 delta, double s)
    {
        if (!ChainRules.IsFinite(delta))
            return Vector3.Zero;
        var w = (float)HomingBlend(s);
        return new Vector3(delta.X * w, 0f, delta.Z * w);
    }

    /// <summary>the horizontal move of the spot since a member's launch (Zero when either is not finite).</summary>
    public static Vector3 HomingDelta(Vector3 spotNow, Vector3 spotAtLaunch) =>
        ChainRules.IsFinite(spotNow) && ChainRules.IsFinite(spotAtLaunch) ? new Vector3(spotNow.X - spotAtLaunch.X, 0f, spotNow.Z - spotAtLaunch.Z) : Vector3.Zero;

    /// <summary>
    /// the homing move a flight uses this frame (Plugin's FlightStep): a stream leg (a sweep and a center, the spot
    /// at its launch) whose run is the active one (live, ChainLoop.HomingLive) takes the spot's move since its launch anew
    /// (HomingDelta(homeSpot, center)); otherwise (its run ended, or a probe leg) it keeps prevDelta (the point never jumps).
    /// </summary>
    public static Vector3 HomeDeltaFor(ArcLeg leg, bool live, Vector3 homeSpot, Vector3 prevDelta) =>
        leg.SweepDeg != 0 && leg.Center is { } c && live ? HomingDelta(homeSpot, c) : prevDelta;

    /// <summary>
    /// the point a flight writes at s (Plugin's FlightStep): the leg's point plus, for a stream leg (a sweep and a
    /// center), the homing shift HomingOffset(homeDelta, s) (0 at its start, all of it at its arrival, horizontal).
    /// </summary>
    public static Vector3 FlightPoint(ArcLeg leg, double s, Vector3 homeDelta)
    {
        var p = leg.PointAt(s);
        return leg.SweepDeg != 0 && leg.Center is not null ? p + HomingOffset(homeDelta, s) : p;
    }

    /// <summary>
    /// a member blast within EarlyBlastFrames of its create and not near the spot is an early stray (it pauses the launching
    /// for EarlyPauseMs when EarlyPause is on). a position that is not finite is no early stray (nor a near blast);
    /// ChainLoop checks the blast read's AllReadable before either test.
    /// </summary>
    public static bool EarlyStray(long framesSinceCreate, Vector3 pos, Vector3 spot) =>
        framesSinceCreate >= 0 && framesSinceCreate <= EarlyBlastFrames && ChainRules.IsFinite(pos) && ChainRules.IsFinite(spot) && !NearBlast(pos, spot);

    /// <summary>whether a bearing is within BanHalfDeg of a banned one.</summary>
    public static bool Banned(double dirDeg, IReadOnlyCollection<double>? bans) =>
        bans is { Count: > 0 } && bans.Any(b => double.IsFinite(b) && ArcRules.TurnDeg(dirDeg, b) <= BanHalfDeg);

    /// <summary>
    /// a start bearing in a ban moves on by the golden angle (up to BanTries steps) to the first bearing in no ban, and its
    /// distance becomes BanDistanceFactor of it (not under MinStartDistance). steps: 0 = not banned (dir and dist unchanged), n = moved
    /// n golden-angle steps, -1 = every bearing tried is banned (dir unchanged, the distance still reduced). Returns true when changed.
    /// </summary>
    public static bool BanMove(double dirDeg, float dist, IReadOnlyCollection<double>? bans, out double newDir, out float newDist, out int steps)
    {
        newDir = dirDeg;
        newDist = dist;
        steps = 0;
        if (!Banned(dirDeg, bans))
            return false;
        newDist = Math.Max(MinStartDistance, (float)(dist * BanDistanceFactor));
        steps = -1;
        for (var t = 1; t <= BanTries; t++)
        {
            var d = ArcRules.NormDeg(dirDeg + t * GoldenDeg);
            if (!Banned(d, bans))
            {
                newDir = d;
                steps = t;
                break;
            }
        }
        return true;
    }

    /// <summary>The frame time used for the +1 setup frame: 1000 / fps, or DefaultFrameMs when the fps is not a usable number.</summary>
    public static double FrameMs(double fps) => double.IsFinite(fps) && fps >= 10 && fps <= 1000 ? 1000.0 / fps : DefaultFrameMs;

    /// <summary>The raw flight time (s) of barrel i launched msSinceRoot after the root's blast: its planned arrival minus the launch and one frame.</summary>
    public static double RawFlightS(int i, double msSinceRoot, double frameMs) => RawFlightAt(PlannedArrivalMs(i), msSinceRoot, frameMs);

    /// <summary>the same for a given planned arrival (the miss stop's last member).</summary>
    public static double RawFlightAt(double arriveMs, double msSinceRoot, double frameMs) => (arriveMs - msSinceRoot - frameMs) / 1000.0;

    /// <summary>The schedule wait: the raw flight time is longer than MaxFlightS (launch later). NaN is no wait (the clamp handles it).</summary>
    public static bool ScheduleWait(double rawFlightS) => rawFlightS > MaxFlightS;

    /// <summary>The flight time: the raw one clamped to MinFlightS..MaxFlightS (NaN gives MinFlightS).</summary>
    public static double FlightFor(double rawFlightS) => !(rawFlightS >= MinFlightS) ? MinFlightS : rawFlightS > MaxFlightS ? MaxFlightS : rawFlightS;

    /// <summary>The start distance for a flight time: flight x SpeedUps, clamped to MinStartDistance..StartDistance.</summary>
    public static float DistanceFor(double flightS) => Math.Clamp((float)(flightS * SpeedUps), MinStartDistance, StartDistance);

    /// <summary>0 at ScaleLowS or shorter, 1 at ScaleHighS or longer, linear between.</summary>
    public static double ScaleOf(double flightS) => Math.Clamp((flightS - ScaleLowS) / (ScaleHighS - ScaleLowS), 0, 1);

    /// <summary>The size of the bearing sweep for a flight time (60..150 deg).</summary>
    public static double SweepSizeFor(double flightS) => SweepLowDeg + (SweepDeg - SweepLowDeg) * ScaleOf(flightS);

    /// <summary>The peak for a flight time (250..600 u).</summary>
    public static float PeakFor(double flightS) => (float)(PeakLowH + (PeakH - PeakLowH) * ScaleOf(flightS));

    /// <summary>The bearing sweep of barrel i: + for odd i, - for even i, its size from the flight time.</summary>
    public static double SweepFor(int i, double flightS) => i % 2 == 1 ? SweepSizeFor(flightS) : -SweepSizeFor(flightS);

    /// <summary>The quiet rule's earliest time after the root's blast: S1's planned arrival + QuietNotBeforeMs.</summary>
    public static double QuietNotBeforeSinceRootMs => FirstArrivalMs + QuietNotBeforeMs;

    /// <summary>The quiet stop: no blast for over QuietS, and at least S1's planned arrival + 0.5 s after the root's blast.</summary>
    public static bool QuietStop(double msSinceLastBlast, double msSinceRoot) => Quiet(msSinceLastBlast) && msSinceRoot >= QuietNotBeforeSinceRootMs;

    /// <summary>The easing of the radius and the bearing: s^2 on 0..1 (slow at first, fast into the spot).</summary>
    public static double Ease(double s) => !(s > 0) ? 0 : s >= 1 ? 1 : s * s;

    /// <summary>The horizontal distance of two points.</summary>
    public static float HorizDist(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));

    /// <summary>
    /// The spiral point at s (0..1): radius r0 + (r1 - r0) e and bearing dir + sweep e from the center (e = Ease(s)), height
    /// center.y + 4 H s (1 - s). s = 0 gives the start (ArcRules.StartPoint(center, dir, r0)); s = 1 gives the target exactly.
    /// </summary>
    public static Vector3 SpiralPoint(Vector3 center, double dirDeg, double sweepDeg, float r0, float r1, float peakH, double s, Vector3 target)
    {
        if (!(s > 0))
            s = 0;
        if (s >= 1)
            return target;
        var e = Ease(s);
        var r = r0 + (r1 - r0) * e;
        var b = (dirDeg + sweepDeg * e) * Math.PI / 180.0;
        return new Vector3(center.X + (float)(Math.Cos(b) * r), center.Y + (float)(4.0 * peakH * s * (1.0 - s)), center.Z + (float)(Math.Sin(b) * r));
    }

    /// <summary>
    /// The flight of stream barrel i of n for the spot, planned in frame, with flight time flightS (clamped to MinFlightS..MaxFlightS)
    /// and the planned arrival arriveMs after the root's blast (for the log). baseDeg is S1's start bearing (NaN for i = 1: it comes
    /// from the frame). Null with the problem for n outside 1..M, i outside 1..n, a spot that is not finite, or i >= 2 without a base.
    /// </summary>
    public static ArcLeg? Leg(int i, int n, Vector3 spot, long frame, double baseDeg, double flightS, double arriveMs, out string? problem,
        IReadOnlyCollection<double>? bans = null)
    {
        flightS = FlightFor(flightS);
        problem = null;
        if (n < 1 || n > M)
        {
            problem = $"stream size {n} is not 1..{M}";
            return null;
        }
        if (i < 1 || i > n)
        {
            problem = $"link {i} has no flight (the stream has {n})";
            return null;
        }
        if (!ChainRules.IsFinite(spot))
        {
            problem = $"the spot {ChainRules.V(spot)} is not finite";
            return null;
        }
        if (i >= 2 && !double.IsFinite(baseDeg))
        {
            problem = $"S{i} needs S1's direction (S1 was not planned in this run)";
            return null;
        }
        var b = i == 1 ? BaseDeg(frame) : baseDeg;
        var dir = DirDeg(b, i);
        var sweep = SweepFor(i, flightS);
        var dist = DistanceFor(flightS);
        // a bearing in a ban (a member removed by the game at its +1 setup) moves to the next free golden-angle bearing, closer
        BanMove(dir, dist, bans, out dir, out dist, out _);
        var start = ArcRules.StartPoint(spot, dir, dist);
        var target = ArcRules.StartPoint(spot, ArcRules.NormDeg(dir + sweep), TargetOffset);
        if (!ChainRules.IsFinite(start) || !ChainRules.IsFinite(target))
        {
            problem = $"the start point {ChainRules.V(start)} or the target {ChainRules.V(target)} is not finite";
            return null;
        }
        return new ArcLeg($"S{i}", i, start, target, dist, dir, flightS, PeakFor(flightS), spot, sweep, true, arriveMs);
    }

    /// <summary>
    /// The horizontal direction of motion of a leg at s (unit x / z, as a Vector2 (x, z)). A spiral leg: the direction of the path's
    /// derivative (its common factor 2 s dropped, so s = 0 has the limit direction); a straight leg: from the start to the spot.
    /// </summary>
    public static Vector2 Heading(ArcLeg leg, double s) => Heading(leg, s, Vector3.Zero);

    /// <summary>
    /// the heading of a spiral leg whose points are shifted by homing (FlightPoint: + HomingBlend(s) x homeDelta).
    /// The path's derivative is 2 s x (the leg's d/de) + 6 s (1 - s) x homeDelta; with the common factor s dropped, the leg's part is
    /// doubled and the shift's is 6 (1 - s) x homeDelta (horizontal). Zero or not finite homeDelta: Heading(leg, s).
    /// </summary>
    public static Vector2 Heading(ArcLeg leg, double s, Vector3 homeDelta)
    {
        if (leg.SweepDeg != 0 && leg.Center is { } c)
        {
            if (!(s > 0))
                s = 0;
            if (s > 1)
                s = 1;
            var e = Ease(s);
            double r0 = leg.Distance, r1 = HorizDist(c, leg.Spot);
            var r = r0 + (r1 - r0) * e;
            var b = (leg.DirDeg + leg.SweepDeg * e) * Math.PI / 180.0;
            var sw = leg.SweepDeg * Math.PI / 180.0;
            var dx = Math.Cos(b) * (r1 - r0) - Math.Sin(b) * r * sw;
            var dz = Math.Sin(b) * (r1 - r0) + Math.Cos(b) * r * sw;
            if (ChainRules.IsFinite(homeDelta) && (homeDelta.X != 0 || homeDelta.Z != 0))
            {
                dx = 2 * dx + 6 * (1 - s) * homeDelta.X;
                dz = 2 * dz + 6 * (1 - s) * homeDelta.Z;
            }
            var len = Math.Sqrt(dx * dx + dz * dz);
            if (len > 1e-9)
                return new Vector2((float)(dx / len), (float)(dz / len));
        }
        var d = new Vector2(leg.Spot.X - leg.Start.X, leg.Spot.Z - leg.Start.Z);
        return d.Length() > 1e-6f ? Vector2.Normalize(d) : new Vector2(1, 0);
    }

    /// <summary>A yaw-only quat for a yaw in degrees (the convention of ChainRules.YawDeg: 2 atan2(qy, qw)).</summary>
    public static Quaternion YawQuat(double deg)
    {
        var half = deg * Math.PI / 360.0;
        return new Quaternion(0f, (float)Math.Sin(half), 0f, (float)Math.Cos(half));
    }

    /// <summary>The tumble turns over a flight of flightS: TumbleTurnsPerS per second (0.8 s gives 2 turns).</summary>
    public static double TumbleTurnsFor(double flightS) => TumbleTurnsPerS * (double.IsFinite(flightS) && flightS > 0 ? flightS : 0);

    /// <summary>The tumble angle at s of a flight of flightS (degrees).</summary>
    public static double TumbleAngleDeg(double flightS, double s) => TumbleTurnsFor(flightS) * 360.0 * Math.Clamp(double.IsFinite(s) ? s : 0, 0, 1);

    /// <summary>The slow yaw at s (degrees, added to the barrel's yaw at the flight's start).</summary>
    public static double YawAtDeg(double yaw0Deg, double s) => yaw0Deg + YawTurns * 360.0 * Math.Clamp(double.IsFinite(s) ? s : 0, 0, 1);

    /// <summary>the side-spin angle at s of a flight of flightS (degrees): spinTurnsPerS full turns per second.</summary>
    public static double SpinAngleDeg(double flightS, double s, double spinTurnsPerS = SpinTurnsPerS) =>
        spinTurnsPerS * (double.IsFinite(flightS) && flightS > 0 ? flightS : 0) * 360.0 * Math.Clamp(double.IsFinite(s) ? s : 0, 0, 1);

    /// <summary>
    /// The quat of a tumbling barrel at s: first the turn about the barrel's own long axis (its local up: the slow yaw yaw0 + YawTurns *
    /// 360 * s plus, , the side spin SpinAngleDeg), then the tumble (TumbleAngleDeg(leg.FlightS, s)) about the horizontal axis at
    /// right angles to the motion (Heading). The barrel starts upright, so a turn about its local up applied first is a turn about the
    /// vertical: spin and yaw add up to one angle (the long axis itself goes where the tumble puts it; the spin turns the barrel about it,
    /// like a top). Normalized; s = 0 gives the yaw-only quat of yaw0; spinTurnsPerS = 0 gives exactly the quat without spin.
    /// </summary>
    public static Quaternion TumbleQuat(ArcLeg leg, double s, double yaw0Deg, double spinTurnsPerS = SpinTurnsPerS) => TumbleQuat(leg, s, yaw0Deg, spinTurnsPerS, Vector3.Zero);

    /// <summary>the same with the tumble axis at right angles to the homing-shifted path (Heading with homeDelta).</summary>
    public static Quaternion TumbleQuat(ArcLeg leg, double s, double yaw0Deg, double spinTurnsPerS, Vector3 homeDelta)
    {
        var h = Heading(leg, s, homeDelta);
        var axis = Vector3.Normalize(new Vector3(-h.Y, 0f, h.X));
        var tumble = Quaternion.CreateFromAxisAngle(axis, (float)(TumbleAngleDeg(leg.FlightS, s) * Math.PI / 180.0));
        return Quaternion.Normalize(Quaternion.Concatenate(YawQuat(YawAtDeg(yaw0Deg, s) + SpinAngleDeg(leg.FlightS, s, spinTurnsPerS)), tumble));
    }

    /// <summary>The quat written on arrival: upright, yaw only (yaw0 + the whole slow yaw).</summary>
    public static Quaternion FinalQuat(double yaw0Deg) => Quaternion.Normalize(YawQuat(YawAtDeg(yaw0Deg, 1)));

    /// <summary>A quat that may be written: finite and of unit length (1e-3).</summary>
    public static bool QuatOk(Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W) && Math.Abs(q.Length() - 1f) <= 1e-3f;

    /// <summary>The +1 setup rule: +0x92C has RemovedBit now and did not before (before null = no earlier read).</summary>
    public static bool RemovedAtSetup(uint now, uint? before) => (now & RemovedBit) != 0 && (before is not { } b || (b & RemovedBit) == 0);

    /// <summary>
    /// Pre-deploy the stand-cap wait. members = this run's made members not blown, gone or removed (flying, arrived or
    /// stopped, standing); gameNear = Standing game (not own) barrels within NearSpot of the spot. Own leftovers from earlier runs and
    /// maybe-live entries do not count here (the tracked cap and the live cap 12 bound those).
    /// </summary>
    public static bool StandCapWait(int members, int gameNear) => members + gameNear + 1 > MaxStanding;

    /// <summary>Pre-deploy the tracked cap (the BE4-sharing safety bound): every tracked unblown barrel + the next one over MaxTracked.</summary>
    public static bool TrackedCapWait(int trackedUnblown) => trackedUnblown + 1 > MaxTracked;

    /// <summary>Pre-deploy the cascade is broken when a member has stood unblown since its arrival for over BrokenAfterMs.</summary>
    public static bool CascadeBroken(double msSinceArrival) => msSinceArrival > BrokenAfterMs;

    /// <summary>Pre-deploy a game barrel near the spot (an unreadable position counts as near).</summary>
    public static bool NearSpot(Vector3? pos, Vector3 spot) => pos is not { } p || !ChainRules.IsFinite(p) || Vector3.Distance(p, spot) <= NearSpotU;

    /// <summary>Quiet: no blast of the run for more than QuietS (launching stops for the run).</summary>
    public static bool Quiet(double msSinceLastBlast) => msSinceLastBlast > QuietS * 1000;

    /// <summary>Which flight frames get a per-frame FLIGHT line: the first FrameLinesPerFlight of each flight, and every frame the game moved it.</summary>
    public static bool FrameLine(int flightFrame, bool moved) => moved || flightFrame <= FrameLinesPerFlight;

    /// <summary>
    /// why a flight may not write now (null = it may). A flight surprise, the MOD not ready, or the chain off (any
    /// reason) still stop every flight where it is. Switching the chain off (Enabled false) is not a reason: flights already out
    /// finish to their arrival and only new launches stop (ChainLoop ends the run on that OFF).
    /// </summary>
    public static string? FlightHold(bool flightsOff, string? modNotReady, string? chainOffText, bool menuOn) =>
        flightsOff ? "flights are off for this start (an earlier surprise)"
        : modNotReady is not null ? modNotReady
        : chainOffText is not null ? $"chain is off ({chainOffText})"
        : null;

    /// <summary>The longest gap (ms) between consecutive blast times (ms after the root's blast, any order); 0 for fewer than two.</summary>
    public static double LongestGapMs(IEnumerable<double> blastMs)
    {
        var t = blastMs.Where(double.IsFinite).OrderBy(x => x).ToList();
        var g = 0.0;
        for (var i = 1; i < t.Count; i++)
            g = Math.Max(g, t[i] - t[i - 1]);
        return g;
    }

    /// <summary>How a member blew, from its flight phase at its blast read (the text of its STREAM line).</summary>
    public static string OutcomeText(MemberPhase phase, double msAfterArrival) => phase switch
    {
        MemberPhase.Flying => "in flight",
        MemberPhase.Arrived => $"on arrival ({msAfterArrival:0} ms after it arrived)",
        MemberPhase.Stopped => "after its flight stopped (not in flight)",
        _ => "before its flight started",
    };

    /// <summary>
    /// The BE4 of stream barrel i: VolleyRules.Be4For (the two values of the root's hunter slot, alternating per own create). standing = fresh +0xBE4 reads of
    /// every Standing or MaybeLive tracked entry except the parent and the barrels removed by the game. A read that failed, or a root
    /// with another value, is a problem; the number standing is never a problem here (the tracked cap and the stand cap are WAITs in
    /// ChainLoop; the note names the tracked cap, which bounds how many may share a BE4).
    /// </summary>
    public static uint? Be4(uint rootBe4, int i, IReadOnlyList<(string Label, uint? Be4)> standing, out string note, out string? problem, bool pairs = false)
    {
        var cap = TrackedCapFor(pairs);   // the note names the cap in force
        note = "";
        problem = null;
        var unreadable = standing.Where(s => s.Be4 is null).Select(s => s.Label).ToList();
        if (unreadable.Count > 0)
        {
            problem = $"BE4 unreadable ({string.Join(", ", unreadable.Take(4))})";
            return null;
        }
        if (rootBe4 is < ChainRules.FirstBe4 or > ChainRules.LastBe4)
        {
            problem = $"the root's BE4 0x{rootBe4:X} is not 0x{ChainRules.FirstBe4:X}..0x{ChainRules.LastBe4:X}";
            return null;
        }
        var be4 = VolleyRules.Be4For(i, rootBe4);
        var lo = rootBe4 & ~1u;
        var d8 = standing.Count(s => s.Be4 == lo);
        var d9 = standing.Count(s => s.Be4 == lo + 1);
        var other = standing.Count - d8 - d9;
        note = $"(stream S{i}: {(i % 2 == 1 ? "opposite of" : "same as")} the root 0x{rootBe4:X}; standing {standing.Count} " +
               $"(0x{lo:X} {d8}, 0x{lo + 1:X} {d9}{(other > 0 ? $", other {other}" : "")}) + this one = {standing.Count + 1} " +
               $"{(TrackedCapWait(standing.Count, pairs) ? $"> {cap} (the tracked cap: a wait)" : $"<= {cap}")}; own barrels may share BE4 while standing)";
        return be4;
    }

    // the basis note below (FloatsAt, BasisText) is a read-only log helper.

    /// <summary>The 4-byte aligned offsets (from the barrel) in the CopyBytes block at +CopyFrom where the floats vals appear within tol.</summary>
    public static List<int> FloatsAt(byte[] block, float[] vals, float tol)
    {
        var hits = new List<int>();
        if (block is null || vals.Length == 0 || vals.Any(v => !float.IsFinite(v)))
            return hits;
        for (var o = 0; o + 4 * vals.Length <= block.Length; o += 4)
        {
            var all = true;
            for (var j = 0; j < vals.Length && all; j++)
                all = Math.Abs(BitConverter.ToSingle(block, o + 4 * j) - vals[j]) <= tol;
            if (all)
                hits.Add(ArcRules.CopyFrom + o);
        }
        return hits;
    }

    /// <summary>
    /// Log only: where the rotation of q appears in the +0x190..+0x258 block: its three matrix rows, its three columns (as
    /// float triples within BasisTolerance) and the quat itself. "rows +0x190|+0x1A0|+0x1B0 cols none|none|none quat none".
    /// </summary>
    public static string BasisText(byte[] block, Quaternion q)
    {
        var m = Matrix4x4.CreateFromQuaternion(q);
        string F(params float[] v) => ArcRules.OffsetsText(FloatsAt(block, v, BasisTolerance));
        return $"rows {F(m.M11, m.M12, m.M13)}|{F(m.M21, m.M22, m.M23)}|{F(m.M31, m.M32, m.M33)} " +
               $"cols {F(m.M11, m.M21, m.M31)}|{F(m.M12, m.M22, m.M32)}|{F(m.M13, m.M23, m.M33)} quat {F(q.X, q.Y, q.Z, q.W)}";
    }
}
