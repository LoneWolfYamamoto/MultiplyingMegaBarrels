// ArcProbe.cs - Mutually Multiplying Mega Barrels: flight geometry as plain numbers.
//
// WHAT THIS FILE IS
//   ArcLeg (one barrel's flight: start point, target, flight time, arc, role in its pair) and the arc math the flights use;
//   ArcRules (two single test flights; the shipped stream mode does not use them) and VolleyRules (the
//   watch of standing barrels: its line texts, the fields it compares and its caps, and the volley rules the stream builds on).
//   Directions come from a hash of the frame number (no Random, so a test can repeat them).
//   No game reads, no game calls, no SharpPluginLoader types: ChainLoop builds the plan from these values and Plugin.StepFlights
//   writes the points.

using System.Numerics;

namespace MultiplyingMegaBarrels;

/// <summary>
/// One flight of the probe: P1 (link 1) or P2 (link 2) of the arc probe, or V1..VN of the volley probe (both kept for the offline tests), or a stream member. Start is where
/// the barrel is created (the 12 writes put it there); Spot is where the arc ends; Center (volley probe) is the root's spot, null when
/// the arc ends at the spot itself.
/// </summary>
public readonly record struct ArcLeg(string Name, int Link, Vector3 Start, Vector3 Spot, float Distance, double DirDeg, double FlightS, float PeakH,
    Vector3? Center = null, double SweepDeg = 0, bool Tumble = false, double ArriveMs = double.NaN, string Role = "")
{
    /// <summary>The root's spot: Center for the volley probe, else Spot.</summary>
    public Vector3 SpotOfRoot => Center ?? Spot;

    /// <summary>
    /// The point at s (0..1). stream (SweepDeg != 0, Center set): the inward spiral of StreamRules.SpiralPoint; else the plain
    /// arc (ArcRules.ArcPoint). s = 1 gives Spot (the target) exactly.
    /// </summary>
    public Vector3 PointAt(double s) => SweepDeg != 0 && Center is { } c
        ? StreamRules.SpiralPoint(c, DirDeg, SweepDeg, Distance, StreamRules.HorizDist(c, Spot), PeakH, s, Spot)
        : ArcRules.ArcPoint(Start, Spot, PeakH, s);

    public string Text => SweepDeg != 0 && Center is { } sc
        ? $"{Name} start {ChainRules.V(Start)} target {ChainRules.V(Spot)} ({StreamRules.HorizDist(sc, Spot):0} u from the spot {ChainRules.V(sc)}) " +
          $"start {Distance:0} u from the spot at bearing {DirDeg:0.0} deg, spiral sweep {SweepDeg:+0;-0} deg to bearing {ArcRules.NormDeg(DirDeg + SweepDeg):0.0} deg " +
          $"(radius and bearing eased s^2) flight {FlightS:0.000} s peak {PeakH:0} u{(Tumble ? $" tumble {StreamRules.TumbleTurnsFor(FlightS):0.00} turns + yaw {StreamRules.YawTurns * 360:0} deg + side spin {StreamRules.SpinAngleDeg(FlightS, 1) / 360:0.00} turns" : "")}" +
          $"{(double.IsFinite(ArriveMs) ? $" planned arrival +{ArriveMs:0} ms after the root's blast" : "")}" +
          $"{(Role.Length > 0 ? $" {Role}" : "")}"   // "RELAY of slot j ..." / "SPREAD of slot j ..."
        : Center is { } c
        ? $"{Name} start {ChainRules.V(Start)} target {ChainRules.V(Spot)} ({VolleyRules.TargetOffset:0} u from the spot {ChainRules.V(c)} toward its start) " +
          $"start {Distance:0} u from the spot, direction {DirDeg:0.0} deg flight {FlightS:0.000} s peak {PeakH:0} u"
        : $"{Name} start {ChainRules.V(Start)} spot {ChainRules.V(Spot)} distance {Distance:0} u direction {DirDeg:0.0} deg " +
          $"flight {FlightS:0.000} s peak {PeakH:0} u";
}

public static class ArcRules
{
    public const int Legs = 2;                       // P1 and P2, then the run ends
    public const float P1Distance = 400f;            // u (4 m)
    public const double P1FlightS = 0.15;
    public const float P2Distance = 1000f;           // u (10 m)
    public const double P2FlightS = 0.35;
    public const float PeakPer1000 = 300f;           // H = 300 u * distance / 1000
    public const double MinTurnDeg = 90;             // P2's direction is at least this far from P1's
    public const int MaxFlightLines = 1600;          // FLIGHT lines per start (then one limit line; 400 -> 1600 for 3-4 barrels per root)
    public const int MaxArriveLines = 400;           // ARRIVE lines per start (then one limit line; 200 -> 400)
    public const float CopyTolerance = 0.05f;        // a float triple in +0x190..+0x258 "equals" a position within this (u)
    public const int CopyFrom = 0x190;               // matrices and position copies (stage-4 probe result)
    public const int CopyBytes = 0xCC;               // +0x190 .. +0x25B (the last float starts at +0x258)

    /// <summary>splitmix64 (a fixed integer mix, so the directions repeat for the same frame).</summary>
    public static ulong Mix(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    /// <summary>A value in [0, 1) from a frame number and a salt.</summary>
    public static double Unit(long frame, ulong salt) => (Mix(unchecked((ulong)frame) ^ salt) >> 11) * (1.0 / (1UL << 53));

    /// <summary>An angle in [0, 360).</summary>
    public static double NormDeg(double d)
    {
        d %= 360.0;
        if (d < 0)
            d += 360.0;
        return d >= 360.0 ? 0 : d;
    }

    /// <summary>The smaller angle between two directions, 0..180 degrees.</summary>
    public static double TurnDeg(double a, double b)
    {
        var d = Math.Abs(NormDeg(a) - NormDeg(b));
        return d > 180 ? 360 - d : d;
    }

    /// <summary>P1's direction: [0, 360) from the frame of its plan.</summary>
    public static double P1Dir(long frame) => NormDeg(Unit(frame, 0x5031A2C4E1UL) * 360.0);

    /// <summary>P2's direction: P1's + 90..270 degrees (so at least 90 degrees away either way), from the frame of its plan.</summary>
    public static double P2Dir(double p1Deg, long frame) => NormDeg(p1Deg + MinTurnDeg + Unit(frame, 0x5032B7F3D2UL) * (360.0 - 2 * MinTurnDeg));

    /// <summary>The start point: distance from the spot, horizontally (x/z) in the direction, at the spot's height.</summary>
    public static Vector3 StartPoint(Vector3 spot, double dirDeg, float distance)
    {
        var r = dirDeg * Math.PI / 180.0;
        return new Vector3(spot.X + (float)(Math.Cos(r) * distance), spot.Y, spot.Z + (float)(Math.Sin(r) * distance));
    }

    public static float PeakHeight(float distance) => PeakPer1000 * distance / 1000f;

    /// <summary>s = elapsed / flight time, kept within 0..1 (NaN and negatives give 0).</summary>
    public static double Progress(double elapsedS, double flightS)
    {
        if (!(flightS > 0) || !(elapsedS > 0))
            return 0;
        return Math.Min(1.0, elapsedS / flightS);
    }

    /// <summary>The arc point at s (0..1): x/z linear from the start to the spot, y = spot.y + 4 H s (1 - s). s = 1 gives the spot exactly.</summary>
    public static Vector3 ArcPoint(Vector3 start, Vector3 spot, float peakH, double s)
    {
        if (!(s > 0))
            s = 0;
        if (s >= 1)
            return spot;
        var x = start.X + (spot.X - start.X) * (float)s;
        var z = start.Z + (spot.Z - start.Z) * (float)s;
        var y = spot.Y + (float)(4.0 * peakH * s * (1.0 - s));
        return new Vector3(x, y, z);
    }

    /// <summary>
    /// The flight of link k (1 = P1, 2 = P2) for the spot, planned in frame (the frame of the LINK GO). p1DirDeg is P1's direction
    /// (NaN for k = 1). Null with the problem for k outside 1..Legs, a spot that is not finite, or k = 2 without P1's direction.
    /// </summary>
    public static ArcLeg? Leg(int k, Vector3 spot, long frame, double p1DirDeg, out string? problem)
    {
        problem = null;
        if (k < 1 || k > Legs)
        {
            problem = $"link {k} has no flight (the probe has {Legs})";
            return null;
        }
        if (!ChainRules.IsFinite(spot))
        {
            problem = $"the spot {ChainRules.V(spot)} is not finite";
            return null;
        }
        if (k == 2 && !double.IsFinite(p1DirDeg))
        {
            problem = "P2 needs P1's direction (P1 was not planned in this run)";
            return null;
        }
        var dir = k == 1 ? P1Dir(frame) : P2Dir(p1DirDeg, frame);
        var dist = k == 1 ? P1Distance : P2Distance;
        var start = StartPoint(spot, dir, dist);
        if (!ChainRules.IsFinite(start))
        {
            problem = $"the start point {ChainRules.V(start)} is not finite";
            return null;
        }
        return new ArcLeg(k == 1 ? "P1" : "P2", k, start, spot, dist, dir, k == 1 ? P1FlightS : P2FlightS, PeakHeight(dist));
    }

    /// <summary>
    /// The offsets (from the barrel) of the float triples in the +0x190..+0x258 block that equal p within CopyTolerance. block is the
    /// CopyBytes bytes read at +CopyFrom; every 4-byte aligned start whose 12 bytes fit is tried.
    /// </summary>
    public static List<int> CopiesOf(byte[] block, Vector3 p)
    {
        var hits = new List<int>();
        if (block is null || !ChainRules.IsFinite(p))
            return hits;
        for (var o = 0; o + 12 <= block.Length; o += 4)
        {
            var x = BitConverter.ToSingle(block, o);
            var y = BitConverter.ToSingle(block, o + 4);
            var z = BitConverter.ToSingle(block, o + 8);
            if (Math.Abs(x - p.X) <= CopyTolerance && Math.Abs(y - p.Y) <= CopyTolerance && Math.Abs(z - p.Z) <= CopyTolerance)
                hits.Add(CopyFrom + o);
        }
        return hits;
    }

    /// <summary>"+0x1C0,+0x1F0" (or "none").</summary>
    public static string OffsetsText(IReadOnlyList<int> offs) => offs.Count == 0 ? "none" : string.Join(",", offs.Select(o => $"+0x{o:X}"));

    /// <summary>Which flight frames get a FLIGHT line: the first 3, every 4th, and the last (the arrival).</summary>
    public static bool LogFrame(int flightFrame, bool last) => last || flightFrame <= 3 || flightFrame % 4 == 0;
}

/// <summary>the plain numbers and rules of the volley (no game reads, no game calls).</summary>
public static class VolleyRules
{
    public const int FirstN = 3;                     // barrels per volley for the first RootsAtFirstN accepted roots of a start
    public const int LaterN = 4;                     // then
    public const int RootsAtFirstN = 5;
    public const float StartDistance = 2000f;        // u (20 m) from the spot, horizontally
    public const float TargetOffset = 150f;          // u: barrel i's target is the spot + 150 u toward its own start direction
    public const float PeakH = 300f;                 // u (3 m), a low arc
    public const double FlightS = 0.5;
    public const double BackstopS = 60;              // the run stops watching 60 s after the root's blast (no OFF)
    public const int MaxWatchLines = 24000;          // WATCH lines per start
    public const int MaxIdTableLines = 18000;        // IDTABLE lines per start
    public const uint Bad92CBits = 0x803;            // +0x92C bit 0, bit 1 and bit 11: newly set on a standing own barrel = UNEXPECTED

    /// <summary>The volley size of the n-th accepted root of a start (n >= 1): 3 for the first 5, then 4.</summary>
    public static int NFor(int rootNo) => rootNo <= RootsAtFirstN ? FirstN : LaterN;

    /// <summary>The base angle of a volley: [0, 360) from the frame of V1's plan.</summary>
    public static double BaseDeg(long frame) => ArcRules.NormDeg(ArcRules.Unit(frame, 0x564F4C4C4559UL) * 360.0);

    /// <summary>The direction of barrel i (1..n): base + (i - 1) * 360 / n.</summary>
    public static double DirDeg(double baseDeg, int i, int n) => ArcRules.NormDeg(baseDeg + (i - 1) * 360.0 / n);

    /// <summary>
    /// The flight of volley barrel i of n for the spot, planned in frame. baseDeg is V1's direction (NaN for i = 1: it comes from the
    /// frame). Null with the problem for i outside 1..n, n outside FirstN..LaterN, a spot that is not finite, or i >= 2 without a base.
    /// </summary>
    public static ArcLeg? Leg(int i, int n, Vector3 spot, long frame, double baseDeg, out string? problem)
    {
        problem = null;
        if (n is < FirstN or > LaterN)
        {
            problem = $"volley size {n} is not {FirstN} or {LaterN}";
            return null;
        }
        if (i < 1 || i > n)
        {
            problem = $"link {i} has no flight (the volley has {n})";
            return null;
        }
        if (!ChainRules.IsFinite(spot))
        {
            problem = $"the spot {ChainRules.V(spot)} is not finite";
            return null;
        }
        if (i >= 2 && !double.IsFinite(baseDeg))
        {
            problem = $"V{i} needs V1's direction (V1 was not planned in this run)";
            return null;
        }
        var b = i == 1 ? BaseDeg(frame) : baseDeg;
        var dir = DirDeg(b, i, n);
        var start = ArcRules.StartPoint(spot, dir, StartDistance);
        var target = ArcRules.StartPoint(spot, dir, TargetOffset);
        if (!ChainRules.IsFinite(start) || !ChainRules.IsFinite(target))
        {
            problem = $"the start point {ChainRules.V(start)} or the target {ChainRules.V(target)} is not finite";
            return null;
        }
        return new ArcLeg($"V{i}", i, start, target, StartDistance, dir, FlightS, PeakH, spot);
    }

    /// <summary>The BE4 of volley barrel i: the opposite of the root's for odd i, the root's own for even i (the two values of the root's hunter slot).</summary>
    public static uint Be4For(int i, uint rootBe4) => i % 2 == 1 ? ChainRules.OppositeBe4(rootBe4) : rootBe4;

    /// <summary>
    /// The relaxed L11 of the volley probe. standing = fresh +0xBE4 reads of every Standing or MaybeLive tracked entry except the parent
    /// (own and game, flying ones included). A read that failed is still a problem; otherwise the create is allowed while the standing
    /// barrels after it (standing + 1) are at most n, whatever BE4 values they hold. The value is Be4For(i, rootBe4), which must be one of
    /// 0xD8..0xDF (a root with another value is a problem).
    /// </summary>
    public static uint? Be4(uint rootBe4, int i, int n, IReadOnlyList<(string Label, uint? Be4)> standing, out string note, out string? problem)
    {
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
        var after = standing.Count + 1;
        if (after > n)
        {
            problem = $"volley: {standing.Count} barrels already standing ({string.Join(", ", standing.Take(6).Select(s => $"{s.Label} 0x{s.Be4:X}"))}) + this one = {after} > {n}";
            return null;
        }
        var be4 = Be4For(i, rootBe4);
        var lo = rootBe4 & ~1u;
        var d8 = standing.Count(s => s.Be4 == lo);
        var d9 = standing.Count(s => s.Be4 == lo + 1);
        var other = standing.Count - d8 - d9;
        note = $"(volley V{i}: {(i % 2 == 1 ? "opposite of" : "same as")} the root 0x{rootBe4:X}; standing {standing.Count} " +
               $"(0x{lo:X} {d8}, 0x{lo + 1:X} {d9}{(other > 0 ? $", other {other}" : "")}) + this one = {after} <= {n}; own barrels may share BE4 while standing)";
        return be4;
    }

    /// <summary>The +0x92C bits of Bad92CBits that are set now and were not set before (0 = none).</summary>
    public static uint NewBad92C(uint before, uint now) => now & ~before & Bad92CBits;

    /// <summary>Which watched frames of a barrel get a WATCH line: the first 5, every 10th, and every change.</summary>
    public static bool WatchLine(int watchFrame, bool changed) => changed || watchFrame <= 5 || watchFrame % 10 == 0;

    /// <summary>WATCH lines of one barrel that are not changes (then only its changes are written).</summary>
    public const int MaxWatchLinesPerBarrel = 200;

    /// <summary>
    /// A standing barrel released (or gone) without a blast is a surprise when it is an own one that was not flying (a flying one is
    /// the FlightReleased surprise). Game barrels and blown or maybe-live entries are not.
    /// </summary>
    public static bool GoneProblem(bool own, bool standing, bool flying) => own && standing && !flying;

    /// <summary>The problem of one ID table entry (null = none): a non-zero entry that is not readable or whose vtable is not uGm017.</summary>
    public static string? IdEntryProblem(long entry, bool readable, bool barrelVtable, string vtText) =>
        entry == 0 ? null
        : !readable ? $"0x{entry:X} is not readable"
        : !barrelVtable ? $"0x{entry:X} is not a uGm017 (vtable {vtText})"
        : null;

    // ---- watch line caps ----

    /// <summary>the WATCH peak lines and per-barrel watch-ended lines per start (their own cap, not MaxWatchLines).</summary>
    public const int MaxSummaryLines = 6000;         // 300 -> 6000 (one watch-ended line per barrel + one peak line per run: about 300 roots of 16)

    /// <summary>change lines per barrel and field; past it the changes of that field are only counted (one note).</summary>
    public const int MaxChangeLinesPerField = 50;

    /// <summary>the watched fields whose changes are counted per barrel (index = TrackEntry.WChanges index).</summary>
    public static readonly string[] ChangeFields = { "readable", "BE4", "C08", "92C", "BD4", "st" };

    /// <summary>
    /// the 92C stop bits that count now: bits first seen at the previous watched frame (pending) that are still set now
    /// while the barrel is still Standing with health above 0 (NaN = not readable = no). 0 = none.
    /// </summary>
    public static uint Confirm92C(uint pending, uint now, bool standing, float health) =>
        standing && health > 0 ? pending & now & Bad92CBits : 0u;

    /// <summary>a slot counts as "good" (it held 0 or a tracked barrel since the baseline) when its entry is 0, or tracked with no problem.</summary>
    public static bool IdGood(long entry, bool tracked, string? problem) => entry == 0 || (tracked && problem is null);

    /// <summary>
    /// the verdict on one ID table slot. A problem stops (Surprise) only when the slot was good earlier in this quest /
    /// epoch (it changed in it) AND an own standing barrel holds the slot as its BE4; any other problem is stale or foreign (Observe,
    /// one line, no OFF).
    /// </summary>
    public static IdVerdict IdEntryVerdict(string? problem, bool goodSeenBefore, bool ownStandingHoldsSlot) =>
        problem is null ? IdVerdict.Ok
        : goodSeenBefore && ownStandingHoldsSlot ? IdVerdict.Surprise
        : IdVerdict.Observe;
}

/// <summary>what one ID table slot read means.</summary>
public enum IdVerdict { Ok, Surprise, Observe }
