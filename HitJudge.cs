// HitJudge.cs - Mutually Multiplying Mega Barrels: the pure hit / miss logic.
//
// WHAT THIS FILE IS
//   Per run blast k: the census at the OnUpdate in which blast k is read (the monsters within the hit radius), the health watch
//   set, and the verdict. The root's blast: HIT by a health drop of at least 0.5 HP within the window after the blast, MISS when the
//   window passes. The stream members' blasts are judged by the stream band: a HIT needs one health drop (one read to the next)
//   of at least StreamHitMinDrop that lands StreamHitFromMs..StreamHitToMs after that blast; each drop goes to one window only (the
//   open band window whose lag is closest to StreamHitTypicalMs, then the earliest), except that two members blown within a frame
//   of each other may share one drop (the game sums their damage). A band window with no such drop settles MISS once its band has
//   passed. In a room someone else posted (a joined run: the root's hunter slot is not 0) the monster's health reaches this
//   hunter late and in batches, so such a window with a live monster near settles UNSEEN instead: it weighs UnseenUnits toward the
//   miss stop where a MISS weighs MissUnits, and a later drop of that monster turns the newest UNSEEN of the run into HIT (BatchedHits).
//   A stream stops after a set number of member-blast misses in a row (StreakStop). The verdicts of a run are bounded (the
//   newest kept, older settled ones folded into totals and streaks); the last 32 runs are kept.
//   It never reads game memory: Plugin.cs reads SharpPluginLoader's monster list (Monster.GetAllMonsters, a managed copy) and the
//   fields with IsReadable, and passes plain samples here. OnUpdate thread only. Log text goes through the Action<string, string>
//   (kind, text).
//
// MONSTER IDS (the SharpPluginLoader 2.0.0 MonsterType enum names):
//   57 SmallBarrel, 58 LargeBarrel, 59 TrainingPole, 60 TrainingWagon (the training dummies), 98 Unavaliable, 101 Fatalis (the highest).
//   Allowed set = 0..101 except 57, 58, 59, 60 and 98.

using System.Numerics;
using System.Text;

namespace MultiplyingMegaBarrels;

/// <summary>
/// One entry of SPL's monster list in this OnUpdate. Read = Plugin.cs read its fields this frame. PosReadable = the position bytes were
/// readable; PosOk = readable and finite. A readable but non-finite position, a misaligned instance and an instance of 0 are not
/// "unknown"; only an unreadable position is.
/// </summary>
public sealed class MonsterSample
{
    public nint Inst;
    public bool Read;
    public bool PosReadable;
    public bool PosOk;
    public Vector3 Pos;
    public bool HealthOk;
    public float Health = float.NaN;
    public float Max = float.NaN;
    public int Em = -1;
}

public enum VerdictKind { Pending, Hit, Miss, Unseen }

public sealed class HitJudge
{
    // ---- E / F numbers ----
    // R 1200 -> 2000 u (settled misses with HP loss had the monster centre
    // 1208-1754 u away, a large monster em 101), and the logging band 2500 -> 3000 u so it still covers R..Band
    public const float R = 2000f;            // monsters within R at census k count for blast k
    public const float Band = 3000f;         // logging band
    public const double WMs = 800;           // window after the blast
    public const float MinDrop = 0.5f;       // HP
    public const int BandWatch = 8;          // nearest valid entries in the 2000-3000 u band (logging only)
    public const double TailMs = 2000;       // after a normal run end
    public const int MaxPending = 32;        // caps
    public const int MaxWatch = 24;
    // parked entries: the Guiding Lands keeps a pool of list entries stacked on one point at full health (2026-12-20 play-test:
    // 24 entries, 6 kinds x 4, max health 240-600, all 1773 u from a blast). ParkedMin or more valid entries at full health within
    // ParkedU of each other are not monsters in play: the census neither counts nor watches them, and homing does not aim at them.
    public const float ParkedU = 5f;
    public const int ParkedMin = 3;
    public const int MaxCensusRecords = 32;
    public const int MaxDropLines = 2000;    // DROP and RISE lines per quest (one LIMIT line when reached)
    public const double BaselineFreshMs = 100; // a watched value is baseline_k only when read this recently (else the census value)
    // pre-deploy the stream band (stream member blasts, k >= 2)
    public const double StreamHitFromMs = 100;   // a drop counts for a member blast from 100 ms after it ...
    public const double StreamHitToMs = 350;     // ... to 350 ms after it; the window settles MISS after that
    public const float StreamHitMinDrop = 50f;   // HP in one read (a barrel's drop was 150-675 HP in the play-test logs; hunter hits below 50)
    public const double StreamHitTypicalMs = 165; // the drop goes to the open band window whose lag is closest to this (then the earliest)
    // joined runs (the root's hunter slot is not 0): in the 2026-12-19 play-test logs as the second hunter the monster's health
    // came in batches of several barrels' damage (-4050 = 6 x 675, -6750 = 10 x 675), up to several seconds after their blasts, and
    // 7 of 10 such runs ended by the miss stop while the monster near them was losing health. A member blast there with a live
    // monster near and no drop in its band settles UNSEEN: it weighs UnseenUnits toward the miss stop, a MISS MissUnits (so with
    // pairs 80 UNSEEN in a row, about 8 s, stop the stream where 20 MISS do); only a monster with max health BarrelDropHp or more
    // makes a window UNSEEN. A drop of whole barrels (a multiple of BarrelDropHp within 1 HP) of a monster near an open band window of
    // such a run turns the newest UNSEEN of that run (back to its newest MISS) into HIT, drop / BarrelDropHp of them (at most
    // MaxBatchedHits, less the band windows that drop already settled HIT). Runs with the root's slot 0 never settle UNSEEN.
    public const int MissUnits = 4, UnseenUnits = 1;
    public const float BarrelDropHp = 675f;
    public const int MaxBatchedHits = 16;

    private static readonly HashSet<int> ExcludedEm = new() { 57, 58, 59, 60, 98 };
    public static bool EmAllowed(int em) => em is >= 0 and <= 101 && !ExcludedEm.Contains(em);

    private readonly Action<string, string> _log;
    private readonly long _tps;

    public HitJudge(Action<string, string> log, long ticksPerSecond)
    {
        _log = log;
        _tps = ticksPerSecond;
    }

    private sealed class Watched
    {
        public nint Inst;
        public int Em;
        public float Max;
        public float LastHealth;
        public long LastTs;        // time of the last read (baseline_k uses LastHealth only when read within BaselineFreshMs)
        public bool InR;
        public bool Band;
        public int Run;            // the run whose census added it
        public bool TailOnly;      // kept only for the DROP lines of an ended run's tail: never a baseline, not counted in the cap
    }

    private sealed class Window
    {
        public int Run, K;
        public string Tag = "";
        public long BlastTs, BlastFrame;
        public Vector3 Spot;
        public bool CensusDone;
        public bool Settled;
        public bool FastMiss;
        public VerdictKind Verdict = VerdictKind.Pending;
        public string? Unknown;
        public string? Overlap;
        public bool AfterRunEnd;
        public bool Band;          // a stream member blast (k >= 2 of a stream run): judged by the stream band
        public readonly List<(nint Inst, int Em, float Max, float Baseline, float Dist)> Near = new();
    }

    private readonly Dictionary<nint, Watched> _watch = new();
    private readonly List<Window> _windows = new();
    private readonly Dictionary<int, RunVerdicts> _verdicts = new();

    /// <summary>
    /// the verdicts of one run, bounded for a run with no count cap. Tail holds blasts Base + 1 .. Base + Tail.Count; once it
    /// holds more than MaxTail, the oldest settled ones (up to the first pending) beyond the newest KeepTail are folded into totals:
    /// hits / misses (all, and counted from fromK), the longest settled miss streak and the miss streak that ends at the last folded one
    /// (all, and counted). Every query below is O(Tail) and gives what the whole list gave (VerdictOf of a folded blast: its settled
    /// verdict is not kept, Pending is returned).
    /// </summary>
    private sealed class RunVerdicts
    {
        public const int MaxTail = 256, KeepTail = 128;
        public readonly List<VerdictKind> Tail = new();
        public int Base;
        public int Hits, Misses, HitsC, MissesC;          // folded: all, and counted
        public int Unseens, UnseensC;                     // folded UNSEEN: all, and counted
        // folded, in units (a MISS MissUnits, an UNSEEN UnseenUnits): the longest miss streak, and the streak ending at the last folded
        public int LongestAll, LongestC, TrailAll, TrailC;

        public static int Units(VerdictKind x) => x == VerdictKind.Miss ? MissUnits : x == VerdictKind.Unseen ? UnseenUnits : 0;

        public int Count => Base + Tail.Count;

        public void Set(int k, VerdictKind v)
        {
            if (k <= Base)
                return;   // folded (settled) already
            while (Count < k)
                Tail.Add(VerdictKind.Pending);
            Tail[k - Base - 1] = v;
        }

        public VerdictKind Of(int k) => k > Base && k <= Count ? Tail[k - Base - 1] : VerdictKind.Pending;

        public void Fold(int fromK)
        {
            if (Tail.Count <= MaxTail)
                return;
            var n = 0;
            while (n < Tail.Count - KeepTail && Tail[n] != VerdictKind.Pending)
                n++;
            for (var i = 0; i < n; i++)
            {
                var k = Base + i + 1;
                var x = Tail[i];
                var counted = k >= fromK;
                if (x == VerdictKind.Hit)
                {
                    Hits++;
                    TrailAll = 0;
                    if (counted)
                    {
                        HitsC++;
                        TrailC = 0;
                    }
                }
                else if (x == VerdictKind.Miss || x == VerdictKind.Unseen)
                {
                    if (x == VerdictKind.Miss)
                        Misses++;
                    else
                        Unseens++;
                    TrailAll += Units(x);
                    LongestAll = Math.Max(LongestAll, TrailAll);
                    if (counted)
                    {
                        if (x == VerdictKind.Miss)
                            MissesC++;
                        else
                            UnseensC++;
                        TrailC += Units(x);
                        LongestC = Math.Max(LongestC, TrailC);
                    }
                }
            }
            if (n > 0)
            {
                Tail.RemoveRange(0, n);
                Base += n;
            }
        }

        /// <summary>The counted part of the tail (blasts k >= fromK) as a list.</summary>
        public List<VerdictKind> CountedTail(int fromK) => Tail.Where((x, i) => Base + i + 1 >= fromK).ToList();

        /// <summary>The longest settled miss streak in units (counted from fromK, or all), over the folded part and the tail.</summary>
        public int Longest(int fromK, bool all)
        {
            var c = all ? Tail : CountedTail(fromK);
            int n = all ? TrailAll : TrailC, best = all ? LongestAll : LongestC;
            foreach (var x in c)
            {
                n = x == VerdictKind.Miss || x == VerdictKind.Unseen ? n + Units(x) : 0;
                best = Math.Max(best, n);
            }
            return best;
        }

        /// <summary>
        /// Turns the newest settled UNSEEN of the tail (blasts k >= fromK) into HIT, at most max of them, back to the newest MISS;
        /// returns their blast numbers, newest first. Folded ones are not changed (the tail keeps the newest KeepTail or more).
        /// </summary>
        public List<int> ConvertNewestUnseen(int fromK, int max)
        {
            var ks = new List<int>();
            for (var i = Tail.Count - 1; i >= 0 && ks.Count < max; i--)
            {
                var k = Base + i + 1;
                if (k < fromK || Tail[i] == VerdictKind.Miss)
                    break;   // a MISS (none near, or unknown) ends the search: older blasts are not this drop's
                if (Tail[i] == VerdictKind.Unseen)
                {
                    Tail[i] = VerdictKind.Hit;
                    ks.Add(k);
                }
            }
            return ks;
        }
    }
    private readonly Dictionary<int, long> _tailUntil = new();
    private readonly HashSet<int> _activeRuns = new();
    private bool _summaryWritten;
    private int _dropLines;
    public string? Overflow { get; private set; }
    public double LastCensusUs { get; set; }

    private double Ms(long ticks) => ticks * 1000.0 / _tps;
    private long Ticks(double ms) => (long)(ms * _tps / 1000.0);

    private void Log(string kind, string text)
    {
        try
        {
            _log(kind, text);
        }
        catch
        {
            // the log sink must never break the judge
        }
    }

    public int WatchCount => _watch.Count;
    public int PendingCount => _windows.Count(w => !w.Settled);
    public bool CensusDue => _windows.Any(w => !w.CensusDone);
    public bool IsWatched(nint inst) => _watch.ContainsKey(inst);

    /// <summary>Health reads are needed while a run is active, a verdict is pending or a tail runs.</summary>
    public bool NeedsReads(long nowTs) => _activeRuns.Count > 0 || _windows.Any(w => !w.Settled) || _tailUntil.Values.Any(t => nowTs <= t);

    /// <summary>
    /// Called by Plugin.cs on every OnUpdate in which Step is not needed: once nothing needs reads, the watch set and the
    /// tails are cleared, so an old watch entry can never become the baseline of a later run.
    /// </summary>
    public void Idle(long nowTs)
    {
        if ((_watch.Count > 0 || _tailUntil.Count > 0) && !NeedsReads(nowTs))
        {
            _watch.Clear();
            _tailUntil.Clear();
        }
    }

    /// <summary>A new quest: the CENSUS summary is written again at the first census; an overflow and the DROP line count are cleared.</summary>
    public void NewQuest()
    {
        _summaryWritten = false;
        _dropLines = 0;
        Overflow = null;
    }

    // DROP and RISE lines: at most MaxDropLines per quest, then one LIMIT line
    private bool TakeDropLine()
    {
        if (_dropLines >= MaxDropLines)
        {
            if (_dropLines == MaxDropLines)
            {
                _dropLines++;
                Log("DROP", $"LIMIT DROP reached ({MaxDropLines} DROP and RISE lines this quest; later ones are not written)");
            }
            return false;
        }
        _dropLines++;
        return true;
    }

    // per run, the streak rule (the first blast k counted, the stop length). Default (1, 3): the 3-miss rule over all blasts
    private readonly Dictionary<int, (int FromK, int Stop)> _streakRule = new();
    // the stream runs (their member blasts k >= 2 are judged by the stream band)
    private readonly HashSet<int> _streamRuns = new();
    // the joined stream runs (the root's hunter slot is not 0): band windows with a live monster near settle UNSEEN, not MISS
    private readonly HashSet<int> _joinedRuns = new();

    /// <summary>
    /// A run started. stop / fromK give its streak rule: the stream counts only its member blasts (fromK 2, the root is k = 1)
    /// and stops after StreamRules.MissStreakStop (StreakStop); every other run keeps the 3-miss rule over all blasts. 
    /// stream = true judges the member blasts (k >= 2) by the stream band (StreamHit*); the root and other runs keep the old rule.
    /// </summary>
    public void RunStarted(int run, int stop = 3, int fromK = 1, bool stream = false, bool joined = false)
    {
        _activeRuns.Add(run);
        _verdicts[run] = new RunVerdicts();
        _streakRule[run] = (Math.Max(1, fromK), Math.Max(1, stop));
        if (stream)
            _streamRuns.Add(run);
        else
            _streamRuns.Remove(run);
        // joined = the root's hunter slot is not 0 (a room someone else posted): its band windows may settle UNSEEN
        if (stream && joined)
            _joinedRuns.Add(run);
        else
            _joinedRuns.Remove(run);
        foreach (var old in _streakRule.Keys.Where(r => r < run - 8).ToList())
            _streakRule.Remove(old);   // only the last runs can still settle verdicts (2-s tails)
        _streamRuns.RemoveWhere(r => r < run - 8);
        _joinedRuns.RemoveWhere(r => r < run - 8);
        foreach (var old in _verdicts.Keys.Where(r => r < run - MaxVerdictRuns).ToList())
            _verdicts.Remove(old);     // the verdicts of the last MaxVerdictRuns runs are kept (bounded per game start)
    }

    /// <summary>
    /// Blast k of run r was read (hook time blastTs): its census runs in this OnUpdate's Step. who ("S4 own#4") is added to the
    /// tag of a stream member's lines (log text only).
    /// </summary>
    public void OpenBlast(int run, int k, long blastTs, long blastFrame, Vector3 spot, string? overlap, string? who = null)
    {
        if (Overflow is not null)
            return;
        if (!_verdicts.TryGetValue(run, out var v))
            _verdicts[run] = v = new RunVerdicts();
        if (v.Count < k)
            v.Set(k, VerdictKind.Pending);
        _windows.Add(new Window { Run = run, K = k, Tag = who is null ? $"{run}.{k}" : $"{run}.{k} ({who})", BlastTs = blastTs, BlastFrame = blastFrame, Spot = spot, Overlap = overlap,
            Band = k >= 2 && _streamRuns.Contains(run) });
        _recent.Add((run, k, blastTs, spot));
        if (_recent.Count > 16)
            _recent.RemoveAt(0);
        if (_windows.Count(w => !w.Settled) > MaxPending)
            Overflow = $"hit judge cap: more than {MaxPending} pending verdicts";
        else if (_windows.Count > MaxCensusRecords)
            Prune(blastTs, force: true);
    }

    // the last blasts (for the DROP lines; not used for any decision)
    private readonly List<(int Run, int K, long Ts, Vector3 Spot)> _recent = new();

    /// <summary>A normal run end: the watch set stays and is read for 2 s after the run's last blast (DROP lines only).</summary>
    public void RunEnded(int run, long lastBlastTs)
    {
        _activeRuns.Remove(run);
        _tailUntil[run] = lastBlastTs + Ticks(TailMs);
        foreach (var w in _windows.Where(w => w.Run == run))
            w.AfterRunEnd = true;
    }

    /// <summary>A "drop all pointers" stop: pending verdicts settle as unknown with no reads, everything is cleared.</summary>
    public void Reset(string why)
    {
        foreach (var w in _windows.Where(w => !w.Settled).OrderBy(w => w.Run).ThenBy(w => w.K))
        {
            w.Settled = true;
            w.Verdict = VerdictKind.Miss;
            SetVerdict(w);
            Log("VERDICT", $"VERDICT {w.Tag} unknown: {why}; {StreakText(w.Run)}");
        }
        _windows.Clear();
        _watch.Clear();
        _tailUntil.Clear();
        _activeRuns.Clear();
        _recent.Clear();
        Overflow = null;
    }

    private void SetVerdict(Window w)
    {
        if (!_verdicts.TryGetValue(w.Run, out var v))
            _verdicts[w.Run] = v = new RunVerdicts();
        v.Set(w.K, w.Verdict);
        v.Fold(RuleOf(w.Run).FromK);   // bounded
    }

    /// <summary>true when some blasts j, j+1, j+2 of the run are all settled MISS.</summary>
    public bool ThreeMissesInRow(int run) => _verdicts.TryGetValue(run, out var v) && v.Longest(1, all: true) >= 3 * MissUnits;

    /// <summary>
    /// The longest run of settled MISS that ends at the highest settled blast number, and the pending count. over the blasts
    /// the run's streak rule counts (a stream: its member blasts), "/stop" from that rule.
    /// </summary>
    public string StreakText(int run)
    {
        var (fromK, stop) = RuleOf(run);
        if (!_verdicts.TryGetValue(run, out var v))
            return $"streak 0/{stop} (pending 0)";
        var c = v.CountedTail(fromK);
        var hi = c.FindLastIndex(x => x != VerdictKind.Pending);
        var s = 0;
        var i = hi;
        for (; i >= 0 && (c[i] == VerdictKind.Miss || c[i] == VerdictKind.Unseen); i--)
            s += RunVerdicts.Units(c[i]);
        if (i < 0)
            s += v.TrailC;   // the streak goes on into the folded part
        // in misses (an UNSEEN is UnseenUnits / MissUnits of one); a run with no UNSEEN shows whole numbers as before
        return $"streak {s / (double)MissUnits:0.##}/{stop} (pending {c.Count(x => x == VerdictKind.Pending)})";
    }

    private (int FromK, int Stop) RuleOf(int run) => _streakRule.TryGetValue(run, out var r) ? r : (1, 3);

    /// <summary>true when some Stop blasts in a row (of those the run's rule counts, in blast order) are all settled MISS.</summary>
    public bool StreakStop(int run)
    {
        var (fromK, stop) = RuleOf(run);
        return _verdicts.TryGetValue(run, out var v) && v.Longest(fromK, all: false) >= stop * MissUnits;
    }

    /// <summary>
    /// the run's counted blasts (a stream: its member blasts): hits, misses, UNSEEN, pending, the longest settled miss streak (in
    /// misses: an UNSEEN is UnseenUnits / MissUnits of one), the stop length.
    /// </summary>
    public (int Hits, int Misses, int Unseen, int Pending, double Longest, int Stop) StreakStats(int run)
    {
        var (fromK, stop) = RuleOf(run);
        if (!_verdicts.TryGetValue(run, out var v))
            return (0, 0, 0, 0, 0, stop);
        var c = v.CountedTail(fromK);
        return (v.HitsC + c.Count(x => x == VerdictKind.Hit), v.MissesC + c.Count(x => x == VerdictKind.Miss), v.UnseensC + c.Count(x => x == VerdictKind.Unseen),
            c.Count(x => x == VerdictKind.Pending), v.Longest(fromK, all: false) / (double)MissUnits, stop);
    }

    public (int Hits, int Misses, int Pending) Counts(int run) =>
        _verdicts.TryGetValue(run, out var v)
            ? (v.Hits + v.Tail.Count(x => x == VerdictKind.Hit), v.Misses + v.Tail.Count(x => x == VerdictKind.Miss), v.Tail.Count(x => x == VerdictKind.Pending))
            : (0, 0, 0);

    /// <summary>The verdict of blast k of the run.</summary>
    public VerdictKind VerdictOf(int run, int k) =>
        _verdicts.TryGetValue(run, out var v) && k >= 1 ? v.Of(k) : VerdictKind.Pending;

    /// <summary>the verdict records kept for the run (the tail; at most RunVerdicts.MaxTail + pending ones). For tests.</summary>
    public int VerdictRecords(int run) => _verdicts.TryGetValue(run, out var v) ? v.Tail.Count : 0;

    /// <summary>the runs whose verdicts are kept. For tests.</summary>
    public int VerdictRuns => _verdicts.Count;

    private const int MaxVerdictRuns = 32;

    /// <summary>
    /// The instances of the parked stacks among the read entries of list: valid entries at full health with at least ParkedMin - 1
    /// other such entries within ParkedU. Pure arithmetic on values already read; empty when there is none.
    /// </summary>
    public static HashSet<nint> ParkedStacks(IReadOnlyList<MonsterSample> list)
    {
        var res = new HashSet<nint>();
        var v = new List<MonsterSample>();
        foreach (var m in list)
            if (m.Inst != 0 && ((long)m.Inst & 7) == 0 && Valid(m) && m.Health >= m.Max - 0.5f)
                v.Add(m);
        if (v.Count < ParkedMin)
            return res;
        for (int i = 0; i < v.Count; i++)
        {
            int n = 0;
            for (int j = 0; j < v.Count; j++)
                if (i != j && Vector3.DistanceSquared(v[i].Pos, v[j].Pos) <= ParkedU * ParkedU)
                    n++;
            if (n + 1 >= ParkedMin)
                res.Add(v[i].Inst);
        }
        return res;
    }

    private static bool Valid(MonsterSample m) =>
        m.Read && m.PosOk && m.HealthOk && EmAllowed(m.Em) && float.IsFinite(m.Max) && m.Max > 0 && m.Max <= 2_000_000f &&
        float.IsFinite(m.Health) && m.Health >= 0 && m.Health <= m.Max + 0.5f && ChainRules.IsFinite(m.Pos);

    /// <summary>
    /// One OnUpdate. busy = an area-busy frame (no reads were made; list is ignored). list = every entry of SPL's list,
    /// with Read set for the entries whose fields were read this frame (all entries when CensusDue, else the watch set).
    /// </summary>
    public void Step(long frame, long nowTs, bool busy, IReadOnlyList<MonsterSample>? list, Vector3? hunter, int questId)
    {
        if (Overflow is not null)
            return;
        if (busy || list is null)
        {
            foreach (var w in _windows.Where(w => !w.Settled))
            {
                if (!w.CensusDone)
                {
                    w.CensusDone = true;
                    w.Unknown ??= "no census (skipped frame)";
                }
                else if (nowTs > w.BlastTs && nowTs <= w.BlastTs + Ticks(WMs))
                    w.Unknown ??= "skipped frame in the window (area busy)";
            }
            SettleExpired(frame, nowTs);
            Prune(nowTs, force: false);
            return;
        }
        // (a) census for the blasts read in this OnUpdate (baseline_k = last watched read at or before the blast, else this read)
        var due = _windows.Where(w => !w.CensusDone).ToList();
        _bandKeep.Clear();
        foreach (var w in due)
            Census(w, list, frame, nowTs, questId);
        if (due.Count > 0)
        {
            var (pruned, tailKept) = PruneWatch(nowTs);
            if (pruned > 0 || tailKept > 0)
                Log("WATCH", $"WATCH {pruned} entries no longer near an open blast dropped (watch set {_watch.Count}" +
                             $"{(tailKept > 0 ? $"; {tailKept} kept for the 2-s tail of an ended run, DROP lines only" : "")})");
            var counted = _watch.Values.Count(x => !x.TailOnly);
            if (counted > MaxWatch)
                Overflow = $"hit judge cap: watch set {counted} over {MaxWatch}";
        }
        if (Overflow is not null)
            return;
        // (b) the watch set: drops, rises, removals, HIT
        var byInst = new Dictionary<nint, MonsterSample>();
        foreach (var m in list)
            byInst.TryAdd(m.Inst, m);
        foreach (var wt in _watch.Values.ToList())
        {
            if (!byInst.TryGetValue(wt.Inst, out var m))
            {
                _watch.Remove(wt.Inst);
                Log("WATCH", $"WATCH em {wt.Em} 0x{(long)wt.Inst:X} removed: left the list");
                continue;
            }
            if (!m.Read)
                continue;
            if (!Valid(m))
            {
                foreach (var w in OpenWindowsWith(wt.Inst, nowTs))
                    w.Unknown ??= $"watched em {wt.Em} 0x{(long)wt.Inst:X} failing sanity or not readable";
                continue;
            }
            if (m.Em != wt.Em || m.Max != wt.Max)
            {
                // a new identity only sets a baseline
                wt.Em = m.Em;
                wt.Max = m.Max;
                wt.LastHealth = m.Health;
                wt.LastTs = nowTs;
                continue;
            }
            var h = m.Health;
            if (wt.LastHealth - h >= MinDrop)
                DropLine(wt, m, h, nowTs, hunter);
            else if (h - wt.LastHealth >= MinDrop && TakeDropLine())
                Log("RISE", $"RISE em {wt.Em} 0x{(long)wt.Inst:X} +{h - wt.LastHealth:0.0}HP ({h:0.0}/{wt.Max:0})");
            // a drop of StreamHitMinDrop or more in this one read goes to at most one stream band window
            if (wt.LastHealth - h >= StreamHitMinDrop)
            {
                var given = BandHit(wt, m, wt.LastHealth - h, frame, nowTs);
                BatchedHits(wt, m, wt.LastHealth - h, given);   // joined runs only
            }
            foreach (var w in OpenWindowsWith(wt.Inst, nowTs).Where(x => !x.Band))
            {
                var near = w.Near.First(n => n.Inst == wt.Inst);
                if (near.Baseline - h >= MinDrop && near.Em == m.Em && near.Max == m.Max)
                {
                    w.Settled = true;
                    w.Verdict = VerdictKind.Hit;
                    SetVerdict(w);
                    Log("VERDICT", $"VERDICT {w.Tag} HIT (em {m.Em} 0x{(long)m.Inst:X} -{near.Baseline - h:0.0}HP, lag {Ms(nowTs - w.BlastTs):0} ms, {frame - w.BlastFrame} frames); " +
                                   $"{StreakText(w.Run)}{(w.Overlap is not null ? $" [{w.Overlap}]" : "")}{(w.AfterRunEnd ? " after run end" : "")}");
                }
            }
            wt.LastHealth = h;
            wt.LastTs = nowTs;
            if (h <= 0)
            {
                _watch.Remove(wt.Inst);
                Log("WATCH", $"WATCH em {wt.Em} 0x{(long)wt.Inst:X} removed: killed");
            }
        }
        SettleExpired(frame, nowTs);
        Prune(nowTs, force: false);
        Idle(nowTs);
    }

    private IEnumerable<Window> OpenWindowsWith(nint inst, long nowTs) =>
        _windows.Where(w => !w.Settled && w.CensusDone && nowTs > w.BlastTs && nowTs <= w.BlastTs + Ticks(WMs) && w.Near.Any(n => n.Inst == inst)).ToList();

    private void Census(Window w, IReadOnlyList<MonsterSample> list, long frame, long nowTs, int questId)
    {
        w.CensusDone = true;
        int valid = 0, inR = 0, inBand = 0, farther = 0, insane = 0, unreadable = 0, nulls = 0, parkedN = 0;
        var band = new List<(MonsterSample M, float D)>();
        var parked = ParkedStacks(list);
        foreach (var m in list)
        {
            if (parked.Contains(m.Inst))
            {
                parkedN++;   // a parked stack entry is not a monster in play (counted in the lines only)
                continue;
            }
            if (m.Inst == 0)
            {
                nulls++;   // an empty list entry is not a monster (counted in the summary only)
                continue;
            }
            if (((long)m.Inst & 7) != 0)
            {
                insane++;  // a misaligned instance is not a monster object (Plugin.cs reads nothing from it)
                continue;
            }
            if (!m.Read || !(m.PosReadable || m.PosOk))
            {
                unreadable++;
                // distance unknown: treated as inside R and unknown (no fast MISS)
                w.Unknown ??= $"position of 0x{(long)m.Inst:X} unreadable at census";
                continue;
            }
            if (!m.PosOk)
            {
                // readable but not finite: a sanity failure, unknown only when it was watched inside R
                insane++;
                if (_watch.TryGetValue(m.Inst, out var wn) && wn.InR)
                    w.Unknown ??= $"watched em {wn.Em} 0x{(long)m.Inst:X} position not finite at census";
                continue;
            }
            if (!Valid(m))
            {
                insane++;
                if (_watch.TryGetValue(m.Inst, out var ww) && ww.InR && Vector3.Distance(m.Pos, w.Spot) <= R)
                    w.Unknown ??= $"watched em {ww.Em} 0x{(long)m.Inst:X} failing sanity at census";
                continue;
            }
            valid++;
            var d = Vector3.Distance(m.Pos, w.Spot);
            if (d <= R)
            {
                inR++;
                // baseline_k = the last read at or before the blast: the watched value only when it is the same identity and was read
                // in the last BaselineFreshMs (the previous OnUpdate); an older watch entry is never a baseline
                // an entry kept only for an ended run's tail is never a baseline: it is treated as if it had been
                // dropped at the census that kept it, exactly as before the tail entries were kept
                _watch.TryGetValue(m.Inst, out var wt);
                var fresh = wt is not null && !wt.TailOnly && wt.Em == m.Em && wt.Max == m.Max && nowTs - wt.LastTs <= Ticks(BaselineFreshMs);
                var baseline = fresh ? wt!.LastHealth : m.Health;
                w.Near.Add((m.Inst, m.Em, m.Max, baseline, d));
                // a carcass (health 0) stays in Near (for the fast-MISS test) but is not watched: it cannot drop any more
                if (m.Health > 0)
                {
                    if (!fresh)
                        _watch[m.Inst] = new Watched { Inst = m.Inst, Em = m.Em, Max = m.Max, LastHealth = m.Health, LastTs = nowTs, InR = true, Run = w.Run };
                    else
                    {
                        wt!.InR = true;
                        wt.Run = w.Run;
                    }
                }
            }
            else if (d <= Band)
            {
                inBand++;
                band.Add((m, d));
            }
            else
                farther++;
        }
        var bandTop = band.OrderBy(b => b.D).Take(BandWatch).ToList();
        foreach (var (m, _) in bandTop)
        {
            _bandKeep.Add(m.Inst);
            _watch.TryGetValue(m.Inst, out var bw);
            if (m.Health > 0 && (bw is null || bw.TailOnly))
                _watch[m.Inst] = new Watched { Inst = m.Inst, Em = m.Em, Max = m.Max, LastHealth = m.Health, LastTs = nowTs, Band = true, Run = w.Run };
            else if (m.Health > 0 && bw is not null)
                bw.Run = w.Run;   // seen in this run's band, so it belongs to this run now (as the R branch does)
        }
        if (!_summaryWritten)
        {
            _summaryWritten = true;
            Log("CENSUS", $"CENSUS summary q{questId}: list {list.Count}, valid within {R:0} u {inR}, {R:0}-{Band:0} u {inBand}, farther {farther}, " +
                          $"failing sanity {insane}, unreadable {unreadable}, empty entries {nulls}, parked {parkedN}");
        }
        var sb = new StringBuilder();
        sb.Append($"CENSUS {w.Tag}: list {list.Count}, valid {valid}, parked {parkedN}, near (<= {R:0} u) {w.Near.Count}");
        if (w.Near.Count > 0)
            sb.Append(": ").Append(string.Join("; ", w.Near.Select(n => $"em {n.Em} 0x{(long)n.Inst:X} d {n.Dist:0} u hp {CurrentHealth(list, n.Inst):0.0}/{n.Max:0} base {n.Baseline:0.0}")));
        if (band.Count > 0)
            sb.Append($"; band {string.Join(", ", band.OrderBy(b => b.D).Take(BandWatch).Select(b => $"em {b.M.Em} d {b.D:0}"))}");
        if (w.Unknown is not null)
            sb.Append($"; unknown: {w.Unknown}");
        Log("CENSUS", sb.ToString());
        var anyAlive = w.Near.Any(n => CurrentHealth(list, n.Inst) > 0);
        if (!anyAlive && w.Unknown is null)
        {
            w.Settled = true;
            w.FastMiss = true;
            w.Verdict = VerdictKind.Miss;
            SetVerdict(w);
            Log("VERDICT", $"VERDICT {w.Tag} MISS (none near); {StreakText(w.Run)}{(w.Overlap is not null ? $" [{w.Overlap}]" : "")}{(w.AfterRunEnd ? " after run end" : "")}");
        }
    }

    // the band entries of the censuses made in this Step (cleared before each Step's censuses)
    private readonly HashSet<nint> _bandKeep = new();

    /// <summary>
    /// The watch set is "every valid entry within R at any open census, plus the 8 nearest of the band": after this Step's
    /// censuses, entries that are neither near an unsettled blast nor in this Step's band 8 are dropped, so monsters moving through
    /// the band or through R over a long run cannot pile up to the cap. A blast settled at once as fast MISS has no
    /// live monster near, and a carcass is never watched, so only unsettled windows are kept.
    /// </summary>
    // an entry added by a run that has ended and whose 2-s tail still runs (a new root came during the tail) is not
    // dropped but marked TailOnly until that tail ends: it is read and gives DROP lines only. It is never a baseline (Census), it is
    // in no unsettled window's Near (those are in keep), so it cannot settle a verdict, and it is not counted in the cap (at most
    // MaxWatch such entries are kept). The verdict logic is the same as when it was dropped here.
    private (int Pruned, int TailKept) PruneWatch(long nowTs)
    {
        var keep = new HashSet<nint>(_bandKeep);
        foreach (var ow in _windows)
        {
            if (!ow.Settled)
                foreach (var n in ow.Near)
                    keep.Add(n.Inst);
        }
        int pruned = 0, tailKept = 0;
        var tailOnly = _watch.Values.Count(x => x.TailOnly);
        foreach (var wt in _watch.Values.Where(x => !keep.Contains(x.Inst)).ToList())
        {
            if (InTail(wt.Run, nowTs) && (wt.TailOnly || tailOnly < MaxWatch))
            {
                if (!wt.TailOnly)
                {
                    wt.TailOnly = true;
                    tailOnly++;
                    tailKept++;
                }
                continue;
            }
            _watch.Remove(wt.Inst);
            pruned++;
        }
        return (pruned, tailKept);
    }

    // the run has ended normally and its 2-s tail still runs
    private bool InTail(int run, long nowTs) => run > 0 && !_activeRuns.Contains(run) && _tailUntil.TryGetValue(run, out var until) && nowTs <= until;

    private static float CurrentHealth(IReadOnlyList<MonsterSample> list, nint inst)
    {
        foreach (var m in list)
            if (m.Inst == inst)
                return m.Health;
        return float.NaN;
    }

    private void DropLine(Watched wt, MonsterSample m, float h, long nowTs, Vector3? hunter)
    {
        if (!TakeDropLine())
            return;
        // a TailOnly entry belongs to its own ended run, so its line names that run, its "after blasts" and d-spot come
        // from that run's blasts only, and only that run's fast-MISS windows annotate it. Other entries: the latest blast's run, as before.
        int? own = wt.TailOnly ? wt.Run : null;
        var pool = own is { } ro ? _recent.Where(b => b.Run == ro).ToList() : _recent;
        (int Run, int K, long Ts, Vector3 Spot)? last = pool.Count > 0 ? pool[^1] : null;
        int? run = own ?? (last is { } lr0 ? lr0.Run : null);
        var runBlasts = run is { } lr ? _recent.Where(b => b.Run == lr).OrderByDescending(b => b.K).Take(3).ToList() : new();
        var dSpot = last is { } ls ? $"{Vector3.Distance(m.Pos, ls.Spot):0} u" : "n/a";
        var dHunter = hunter is { } hp ? $"{Vector3.Distance(m.Pos, hp):0} u" : "n/a";
        var after = string.Join(", ", runBlasts.Select(b => $"k={b.K} {Ms(nowTs - b.Ts):0} ms"));
        var fm = _windows.Where(w => (own is null || w.Run == own) && w.FastMiss && nowTs > w.BlastTs && nowTs <= w.BlastTs + Ticks(WMs))
            .Select(w => $" in fast-MISS window of {w.Tag} (d {Vector3.Distance(m.Pos, w.Spot):0} u)").FirstOrDefault() ?? "";
        var tail = run is { } lt && !_activeRuns.Contains(lt) && _tailUntil.ContainsKey(lt) ? " tail" : "";
        Log("DROP", $"DROP {(run is { } ln ? ln.ToString() : "?")}: em {wt.Em} 0x{(long)wt.Inst:X} -{wt.LastHealth - h:0.0}HP ({h:0.0}/{wt.Max:0}) " +
                    $"d-spot {dSpot} d-hunter {dHunter}, after blasts {(after.Length > 0 ? after : "none")}{fm}{tail}");
    }

    /// <summary>
    /// one drop of at least StreamHitMinDrop HP (one read to the next) of a watched monster: of the open stream band
    /// windows that have this monster near (same identity) and whose band (StreamHitFromMs..StreamHitToMs after the blast) holds this
    /// read, the one whose lag is closest to StreamHitTypicalMs (then the earliest) settles HIT. The drop is used for that window only.
    /// </summary>
    private int BandHit(Watched wt, MonsterSample m, float drop, long frame, long nowTs)
    {
        Window? best = null;
        var bestLag = double.NaN;
        foreach (var w in _windows)
        {
            if (!w.Band || w.Settled || !w.CensusDone || !w.Near.Any(n => n.Inst == wt.Inst && n.Em == m.Em && n.Max == m.Max))
                continue;
            var lag = Ms(nowTs - w.BlastTs);
            if (!(lag >= StreamHitFromMs && lag <= StreamHitToMs))
                continue;
            if (best is null || Math.Abs(lag - StreamHitTypicalMs) < Math.Abs(bestLag - StreamHitTypicalMs) ||
                (Math.Abs(lag - StreamHitTypicalMs) == Math.Abs(bestLag - StreamHitTypicalMs) && w.BlastTs < best.BlastTs))
            {
                best = w;
                bestLag = lag;
            }
        }
        if (best is null)
            return 0;
        best.Settled = true;
        best.Verdict = VerdictKind.Hit;
        SetVerdict(best);
        Log("VERDICT", $"VERDICT {best.Tag} HIT (em {m.Em} 0x{(long)m.Inst:X} -{drop:0.0}HP in one read, lag {bestLag:0} ms, {frame - best.BlastFrame} frames; stream band " +
                       $"{StreamHitFromMs:0}-{StreamHitToMs:0} ms, {StreamHitMinDrop:0} HP, one drop for one blast); {StreakText(best.Run)}" +
                       $"{(best.Overlap is not null ? $" [{best.Overlap}]" : "")}{(best.AfterRunEnd ? " after run end" : "")}");
        // a pair's two members often blow in the same frame and the game sums their damage into one drop. That drop
        // also settles HIT for ONE more open band window of the same run whose blast came within a frame of the chosen one's, with the
        // same monster near and the read in its band (otherwise the partner would settle MISS and count toward the miss stop)
        Window? partner = null;
        var partnerLag = double.NaN;
        foreach (var w in _windows)
        {
            if (ReferenceEquals(w, best) || !w.Band || w.Settled || !w.CensusDone || w.Run != best.Run || Math.Abs(w.BlastFrame - best.BlastFrame) > 1 ||
                !w.Near.Any(n => n.Inst == wt.Inst && n.Em == m.Em && n.Max == m.Max))
                continue;
            var lag = Ms(nowTs - w.BlastTs);
            if (!(lag >= StreamHitFromMs && lag <= StreamHitToMs))
                continue;
            if (partner is null || w.BlastTs < partner.BlastTs)
            {
                partner = w;
                partnerLag = lag;
            }
        }
        if (partner is null)
            return 1;
        partner.Settled = true;
        partner.Verdict = VerdictKind.Hit;
        SetVerdict(partner);
        SharedDropHits++;
        Log("VERDICT", $"VERDICT {partner.Tag} HIT (the same drop as {best.Tag}: its blast came {partner.BlastFrame - best.BlastFrame:+0;-0;0} frames from that one's, " +
                       $"em {m.Em} 0x{(long)m.Inst:X} -{drop:0.0}HP, lag {partnerLag:0} ms; a pair's blasts in one frame give one summed drop); {StreakText(partner.Run)}" +
                       $"{(partner.Overlap is not null ? $" [{partner.Overlap}]" : "")}{(partner.AfterRunEnd ? " after run end" : "")}");
        return 2;
    }

    /// <summary>band windows settled HIT by a drop shared with another window whose blast came within a frame (this start).</summary>
    public int SharedDropHits { get; private set; }

    /// <summary>
    /// A joined run only (the run the watched monster belongs to): one drop of StreamHitMinDrop or more turns the newest settled UNSEEN
    /// of that run into HIT, round(drop / BarrelDropHp) of them (at least 1, at most MaxBatchedHits), less the band windows the drop
    /// already settled HIT (given). The monster's health arrives late and in batches there, so this is the damage of earlier blasts.
    /// Only verdicts change (the miss streak and the counts); nothing is read or called here.
    /// </summary>
    private void BatchedHits(Watched wt, MonsterSample m, float drop, int given)
    {
        // only a drop of whole barrels (a multiple of BarrelDropHp, within 1 HP: the batches in the play-test logs were), so a
        // hunter's own hit rarely counts
        var whole = (int)MathF.Round(drop / BarrelDropHp);
        if (whole < 1 || MathF.Abs(drop - whole * BarrelDropHp) > 1f)
            return;
        // the run: the newest joined run with an open band window that has this monster near (within R at its census)
        var run = -1;
        foreach (var w in _windows)
        {
            if (w.Band && !w.Settled && w.Run > run && _joinedRuns.Contains(w.Run) && w.Near.Any(n => n.Inst == wt.Inst && n.Em == m.Em && n.Max == m.Max))
                run = w.Run;
        }
        if (run < 0 || !_verdicts.TryGetValue(run, out var v))
            return;
        var barrels = Math.Clamp(whole, 1, MaxBatchedHits);
        var n = barrels - given;
        if (n <= 0)
            return;
        var ks = v.ConvertNewestUnseen(RuleOf(run).FromK, n);
        if (ks.Count == 0)
            return;
        BatchedDropHits += ks.Count;
        Log("VERDICT", $"VERDICT {run}.{string.Join(",", ks)} HIT (batched: em {m.Em} 0x{(long)m.Inst:X} -{drop:0.0}HP in one read, about {barrels} barrels' damage " +
                       $"at {BarrelDropHp:0} HP each, {given} of them settled by the band; the newest UNSEEN of the run, in a room someone else posted " +
                       $"the health arrives late in batches); {StreakText(run)}");
    }

    /// <summary>UNSEEN verdicts turned into HIT by a later batched drop (BatchedHits, this start).</summary>
    public int BatchedDropHits { get; private set; }

    private void SettleExpired(long frame, long nowTs)
    {
        // a stream band window settles once its band has passed (StreamHitToMs), the others after W as before
        foreach (var w in _windows.Where(w => !w.Settled && w.CensusDone && nowTs > w.BlastTs + Ticks(w.Band ? StreamHitToMs : WMs)).OrderBy(w => w.BlastTs).ToList())
        {
            w.Settled = true;
            // a joined run's band window (a live monster was near, else it settled at once as MISS none near) with no drop: UNSEEN
            // a monster that can lose a barrel's damage (max health BarrelDropHp or more): a small monster cannot, so it gives MISS
            var unseen = w.Band && w.Unknown is null && _joinedRuns.Contains(w.Run) && w.Near.Any(n => n.Max >= BarrelDropHp && n.Baseline > 0);
            w.Verdict = unseen ? VerdictKind.Unseen : VerdictKind.Miss;
            SetVerdict(w);
            var why = w.Unknown is not null ? $"unknown: {w.Unknown}"
                : w.Band ? $"no drop of {StreamHitMinDrop:0} HP or more {StreamHitFromMs:0}-{StreamHitToMs:0} ms after the blast" : "no drop";
            if (unseen)
                why += $"; a room someone else posted: the health arrives late in batches, so it weighs {UnseenUnits}/{MissUnits} of a miss and a later drop can make it HIT";
            Log("VERDICT", $"VERDICT {w.Tag} {(unseen ? "UNSEEN" : "MISS")} ({why}); {StreakText(w.Run)}" +
                           $"{(w.Overlap is not null ? $" [{w.Overlap}]" : "")}{(w.AfterRunEnd ? " after run end" : "")}");
        }
    }

    // Settled windows are kept only while they can still annotate drops (fast-MISS windows within W); the record cap counts what is kept
    private void Prune(long nowTs, bool force)
    {
        _windows.RemoveAll(w => w.Settled && (force || !w.FastMiss || nowTs - w.BlastTs > Ticks(WMs)));
        foreach (var run in _tailUntil.Keys.ToList())
        {
            if (!_activeRuns.Contains(run) && !_windows.Any(w => w.Run == run && !w.Settled) && _tailUntil[run] < nowTs)
            {
                _tailUntil.Remove(run);
                // entries kept only for this tail go with it
                foreach (var inst in _watch.Values.Where(x => x.TailOnly && x.Run == run).Select(x => x.Inst).ToList())
                    _watch.Remove(inst);
            }
        }
        if (_windows.Count > MaxCensusRecords)
            Overflow = $"hit judge cap: more than {MaxCensusRecords} census records";
    }
}
