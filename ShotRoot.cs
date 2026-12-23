// ShotRoot.cs - Mutually Multiplying Mega Barrels: a barrel the hunter shot with the slinger (the mod SlingerMegaBarrel) as a root.
//
// WHAT THIS FILE IS
//   Such a barrel is a real Mega Barrel Bomb of the hunter, but it was never placed: it has no number in the room (+0xBE4 0, +0xC08 0),
//   its fuse sets it off in its own update, mostly on a worker thread, its health is still full, and it often blows in the air at a
//   monster's body. SlingerMegaBarrel notes every fuse it lights in the process's own data table (AppDomain data, the same table in every
//   plugin). With that note, and only with it, ChainLoop reads the blast as that of a barrel the hunter had placed on the ground there.
//   The note is looked up at the blast, so neither plugin needs the other and the load order does not matter.
//   No game reads, no game calls: ChainLoop and Plugin act on these values.

using System.Numerics;

namespace MultiplyingMegaBarrels;

public static class ShotRoot
{
    /// <summary>
    /// the name of the note. Its value is a long[] with three numbers per barrel, the newest last: the barrel's address, the time its
    /// fuse was lit (Stopwatch ticks), and how its shot ended (RanOut, HitSomething, HitNoMonster). The array is replaced as a whole and
    /// never changed.
    /// </summary>
    public const string NoteKey = "SlingerMegaBarrel.FuseLit";
    public const int RanOut = 0;                     // the shot reached the end of its range in the air
    public const int HitSomething = 1;               // it hit a monster, or it is not known what
    public const int HitNoMonster = 2;               // it hit the ground, a wall or a thing, for example a placed barrel
    public const double MaxFuseMs = 1000;            // a lit barrel blows one frame later (a second way follows after 5 frames)

    // where the run's spot goes. The game removes a barrel that has no ground within about 100 u above and 300 u below its start point
    // (+1 setup), and the root's blast (radius 500 u, from its foot) has to reach the first barrels, which land at the spot's height. How
    // high the ground is, is not known: it can be at the place of the blast (the shot hit it), at the feet of the monster that was hit, or,
    // when that one flies, at the hunter's feet. So there are up to three spots, the likeliest first, and the next one is taken when
    // the first members are all removed by the game
    public const float MonsterU = 1200f;             // the nearest live large monster at most this far away (horizontally)
    public const float LowU = 100f;                  // up to this high above the ground the spot is the place of the blast
    public const float MaxDropU = 500f;              // the spot is at most this far below the blast ...
    public const float MaxHangU = 200f;              // ... and at most this far above the ground under it (as StreamRules.HomingMaxDyU)
    public const float OtherSpotU = 150f;            // a spot less than this above or below another one is not tried
    // when the nearest monster and the hunter stand at the same height (LowU) and the shot ended over MaxHangU and up to WallU above the
    // monster's feet, it hit a wall or a thing on their ground: it leaves the slinger 1.2 to 1.5 m above his feet and flies almost straight,
    // so it does not come down on a ledge up there. The game lets barrels start up to 300 u above the ground, so with the place of the
    // blast the run would stay up there, too high to follow the monster (StreamRules.HomingMaxDyU)
    public const float WallU = 400f;                 // 300, and the ground may be up to 100 higher at the wall than at the monster
    // how many members the game may remove at a spot, when none got off before, until the next spot is tried (after the last one no more
    // are launched). On a slope a start uphill is removed at the right height too, so the ground that was hit is not given up quickly
    public const int SpotTries = 2;
    public const int HitSpotTries = 3;               // the first spot of a shot that hit no monster: mostly the place it hit
    public const int NoGroundStop = 4;               // the only spot

    /// <summary>
    /// whether the note names the barrel at addr: its fuse was lit after this barrel was made (addresses are reused by the game) and
    /// at most MaxFuseMs before its blast. end = how its shot ended. Anything that is not such an array is no note.
    /// </summary>
    public static bool Noted(object? note, long addr, long createTs, long blastTs, long ticksPerSecond, out int end)
    {
        end = RanOut;
        if (note is not long[] a || a.Length % 3 != 0 || addr == 0 || ticksPerSecond <= 0)
            return false;
        for (var i = a.Length - 3; i >= 0; i -= 3)
        {
            var lit = a[i + 1];
            if (a[i] != addr || lit <= createTs || lit > blastTs || (blastTs - lit) * 1000.0 / ticksPerSecond > MaxFuseMs)
                continue;
            end = a[i + 2] is RanOut or HitNoMonster ? (int)a[i + 2] : HitSomething;
            return true;
        }
        return false;
    }

    /// <summary>The values only such a barrel has (null = fine). The others are checked like a placed barrel's (ChainRules.ValueProblem on AsPlaced).</summary>
    public static string? ValueProblem(BlastRead b)
    {
        if (!b.AllReadable) return "values not all readable at the blast read";
        if (b.BE4 != 0 || b.C08 != 0) return $"+0xBE4 is 0x{b.BE4:X} and +0xC08 is 0x{b.C08:X}, not 0 as those of a shot barrel";
        if (b.C20 > ChainRules.MaxSlot) return $"+0xC20 is {unchecked((int)b.C20)}, not a hunter slot 0..{ChainRules.MaxSlot}";
        return null;
    }

    /// <summary>"hit something", ... for the log.</summary>
    public static string EndText(int end) => end switch { RanOut => "ran out of range", HitNoMonster => "hit something, no monster", _ => "hit something" };

    /// <summary>
    /// the run's spots for a barrel that blew at blast, the likeliest first; empty with the problem when no barrel could stand there or
    /// be reached by the blast. monsters = the live large monsters' positions (their feet), hunter = the hunter's (his feet).
    /// A shot that hit no monster: the place of the blast, then at the nearest monster's feet, then at the hunter's. One that hit a
    /// monster, or a wall above it and the hunter (WallU): at its feet, at the hunter's, then the place of the blast. One that ran out of
    /// range: only beside a monster, at the feet.
    /// </summary>
    public static List<Vector3> Spots(Vector3 blast, int end, IReadOnlyList<Vector3>? monsters, Vector3? hunter, out string? problem)
    {
        problem = null;
        var spots = new List<Vector3>();
        if (!ChainRules.IsFinite(blast))
        {
            problem = $"position {ChainRules.V(blast)} is not finite";
            return spots;
        }
        void Add(Vector3 at)
        {
            if (!spots.Any(s => Math.Abs(s.Y - at.Y) < OtherSpotU))
                spots.Add(at);
        }
        // feet above the blast say nothing about the ground
        bool Below(Vector3 feet) => ChainRules.IsFinite(feet) && feet.Y <= blast.Y + LowU;
        var near = StreamRules.NearestMonster(monsters?.Where(m => Below(m) && StreamRules.HorizDist(m, blast) <= MonsterU), blast);
        if (end == RanOut && near is null)
        {
            problem = $"its shot ran out of range in the air and no large monster is within {MonsterU:0} u, so the height of the ground is not known";
            return spots;
        }
        if (end == HitNoMonster && near is { } low && blast.Y - low.Y is > MaxHangU and <= WallU && hunter is { } him && Math.Abs(him.Y - low.Y) <= LowU)
            end = HitSomething;   // a wall: the same heights as for a hit on the monster
        if (end == HitNoMonster || near is null)
            Add(blast);
        if (near is { } m && SpotOver(blast, m.Y) is { } a)
            Add(a);
        if (hunter is { } h && Below(h) && SpotOver(blast, h.Y) is { } b)
            Add(b);
        if (spots.Count == 0)
            problem = $"it blew {blast.Y - near!.Value.Y:0} u above the feet of the nearest large monster (over {MaxDropU + MaxHangU:0}): its blast would not reach barrels near the ground";
        else if (end == HitSomething)
            Add(blast);
        return spots;
    }

    /// <summary>how many members may be removed at the first spot (AsPlaced's).</summary>
    public static int FirstTries(BlastRead b) => b.OtherSpots.Count == 0 ? NoGroundStop : b.ShotEnd == HitNoMonster ? HitSpotTries : SpotTries;

    /// <summary>
    /// the spot under a blast over ground at height groundY: the place of the blast up to LowU above it, else at that height (at most
    /// MaxDropU below the blast); null when the blast would not reach barrels near that ground.
    /// </summary>
    public static Vector3? SpotOver(Vector3 blast, float groundY)
    {
        if (blast.Y - groundY <= LowU)
            return blast;
        var y = Math.Max(groundY, blast.Y - MaxDropU);
        return y - groundY > MaxHangU ? null : blast with { Y = y };
    }

    /// <summary>
    /// the same blast as that of a barrel the hunter had placed at the first of spots: one of his slot's two +0xBE4 values, +0xC08 2 and
    /// no health left, so that the run and its barrels are the same as from a placed root. Everything else stays as read.
    /// </summary>
    public static BlastRead AsPlaced(BlastRead b, IReadOnlyList<Vector3> spots) => new()
    {
        Key = b.Key, Label = b.Label, Tracked = b.Tracked, IsOwn = b.IsOwn, ByMain = b.ByMain, Frame = b.Frame, Ts = b.Ts, OnUpdateThread = b.OnUpdateThread,
        Epoch = b.Epoch, QuestId = b.QuestId, Cause = b.Cause, SiteRva = b.SiteRva, Owner = b.Owner, AllReadable = b.AllReadable,
        Pos = spots[0], Quat = b.Quat, BE4 = ChainRules.FirstBe4 + 2 * b.C20, BF0 = b.BF0, C20 = b.C20, C08 = 2, F928 = b.F928, Health = 0f, St = b.St,
        SetupAtBlastOk = b.SetupAtBlastOk, Shot = true, ShotEnd = b.ShotEnd, OtherSpots = spots.Skip(1).ToList(),
    };
}
