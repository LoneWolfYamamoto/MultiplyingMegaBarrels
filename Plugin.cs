// Mutually Multiplying Mega Barrels 1.2.0
// SharpPluginLoader 2.0.0 plugin for Monster Hunter: World Iceborne, PC, game version 15.23 (build 421810).
//
// Plugin.cs - the SharpPluginLoader entry (config, load checks, hooks), the per-frame steps, the table of tracked Mega Barrel
// Bombs, the monster reads of the hit judge, the log and the status window.
//
// WHAT THIS MOD DOES
//   When a Mega Barrel Bomb (item 76, uGm017) that the main player placed blows up, whatever set it off, it becomes the root of a
//   run: the plugin creates more Mega Barrel Bombs with the game's own create function and flies them in on spinning, curving arcs,
//   two at a time from different directions, so that each lands in the blast before it and keeps the chain going at the same spot.
//   The spot slowly follows the nearest large monster. A run stops when its blasts keep missing the monster, when the chain of
//   blasts breaks, when the quest ends, or at any safety stop. No item is used.
//
// SETTINGS (SharpPluginLoader config of this plugin, read once at load)
//   Enabled    (true)  - the chain on / off.
//   SoloOnly   (false) - true: only when the hunter plays alone (the check of PouchResetKey and DoubleConfirmSkip).
//   WriteLog   (false) - true: a log file in <game>\nativePC\plugins\CSharp\MultiplyingMegaBarrels\logs. False: no file or folder.
//   ShowStatus (false) - true: a one-line status window in the top left corner during quests.
//   Problems (exceptions, unexpected values, the chain turned off by a safety stop, failed load checks) also go to the
//   SharpPluginLoader log, a limited number per game start.
//
// SAFETY RULES
//   - Creates only on the OnUpdate thread, from OnUpdate. Hooks only call the original function once with unchanged arguments and
//     enqueue; state shared with them is Volatile / Interlocked / Concurrent.
//   - The only game call is the create (0x41, parent +0xBF0, main player, 0) through its hook. No type-info call through the
//     vtable, no ClassOf, no trigger call.
//   - The only game writes are the 12 four-byte fields of a barrel the create just returned (the values the game's own placer
//     writes), and the position +0x160..+0x168 and rotation +0x170..+0x17C of the plugin's own flying barrels, each after its
//     checks (checked writable first, read back) (Plugin.Create.cs).
//   - The game build, the byte patterns of every function and global used, and the store widths are checked at load; anything
//     unexpected leaves the plugin off. Any surprise at run time turns the chain off for the quest or for the game start.
//   - Every SharpPluginLoader callback catches its exceptions.
//
// The pure logic is in ChainLoop.cs / StreamRules.cs (runs, gates, the stream), HitJudge.cs (hit / miss) and SoloCheck.cs (solo
// check). The create path and the flights are in Plugin.Create.cs, the scans in Plugin.Scan.cs.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using ImGuiNET;
using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Configuration;
using SharpPluginLoader.Core.Entities;
using SharpPluginLoader.Core.Memory;

namespace MultiplyingMegaBarrels;

/// <summary>
/// The settings (SharpPluginLoader config, read once at load and written back with every field). The plugin's private field
/// _config holds it.
/// </summary>
public class Config : IConfig
{
    public string Name { get; set; } = "MultiplyingMegaBarrels";
    // Format number of this config file (not the mod version).
    public string Version { get; set; } = "1";
    // The chain on / off. true = on from the first frame after the load checks passed.
    public bool Enabled { get; set; } = true;
    // Set to true by a menu (the ModMenu mod's "Clear the leftover barrels now" box): the mod clears its own barrels left standing
    // once and sets it back to false. Never saved in this file.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ClearNow { get; set; }
    // true = only when the hunter plays alone (no other hunter in the hub slots, at most one member in the quest session); if the
    // solo check cannot be set up at load, the chain stays off for that game start. false = also in multiplayer.
    public bool SoloOnly { get; set; } = false;
    // Own log file in <game>\nativePC\plugins\CSharp\MultiplyingMegaBarrels\logs. false = no log file or folder is created.
    public bool WriteLog { get; set; } = false;
    // A one-line status window in the top left corner during quests.
    public bool ShowStatus { get; set; } = false;
}

public partial class Plugin : IPlugin
{
    public string Name => "Mutually Multiplying Mega Barrels";
    public string Author => "LoneWolfYamamoto";

    private const string Version = "1.2.0";
    private const string BuildKind = "stream";  // in the LOAD line
    private const string ModFolder = "MultiplyingMegaBarrels";
    private const string MegaBarrelVariant = "gm017_001";

    // ---- object fields ----
    private const int CoordPositionOffset = 0x160;
    private const int BarrelBlockBytes = 0xC78;
    private const int PlayerHealthPtrOffset = 0x7630;
    // monsters (SPL 2.0.0 IL: Model.Position +0x160, Health = [+0x7670] +0x64, MaxHealth = [+0x7670] +0x60, Monster.Type +0x12280)
    private const int MonsterHealthPtr = 0x7670;
    private const int MonsterHealth = 0x64;
    private const int MonsterMaxHealth = 0x60;
    private const int MonsterTypeOffset = 0x12280;
    // no keys
    // quest state (SPL Quest.QuestState = sQuest +0x54)
    private const string QuestSingleton = "sQuest";
    private const int QuestStateOffset = 0x54;
    private const uint QuestStateRunning = 0x2;
    // 0x3 follows 0x2 when the target is done (every quest end in the play-test logs: 0x2 -> 0x3, then 0x4 8-18 s
    // later, then the leave callback; the complete callback, when it comes, comes 1-2 frames before 0x3)
    private const uint QuestStateTargetDone = 0x3;
    private const double WindDownMaxMs = 2000;           // the wind-down drops the pointers at the latest this long after it began
    private const uint QuestStateMax = 0x10;           // states seen in the play-test logs: 0x0, 0x1, 0x2, 0x6; above 0x10 = a stale pointer
    private static readonly double QuestBaselineAfterS = 5;
    private static readonly double QuestStableS = 3;

    // ---- limits ----
    private const int TrackCapacity = 64;
    private const int MaxQueued = 64;                 // create, blast and _01 queues
    private const int AreaReadyFrames = 60;
    private const double AreaReadySeconds = 0.5;
    private const int MaxPendingLines = 8192;
    private const int MaxLinesPerKind = 40000;      // 20000 -> 40000, so the per-start caps below it last about 300 roots of 16
    private const long MaxLogBytes = 50L * 1024 * 1024;
    private const double FlushEveryMs = 100;
    private const int MaxReleaseLines = 5000;
    private const int MaxBlastLines = 20000;
    private const int Max5D8Frames = 120;
    private const int Max5D8Links = 3;
    private const int MaxExceptions = 20;

    private enum ModState { NotEnabled, Off, Ready }

    // =====================================================================
    // state shared with the hooks (thread-safe)
    // =====================================================================
    private static volatile int _modReady;            // 1 = ModState.Ready (hooks act only then)
    private static volatile int _scanRoots;           // 1 = toggle on, chain can act and no run: blasts of tracked barrels get a cause scan
    private static long _frameNo;
    private static uint _updateTid;
    private static int _epochShared;
    private static int _questIdShared;
    private static int _gm017InFlight;
    private static long _foreignCreateSeq;
    private static long _foreignCreateFrame = long.MinValue;
    private static readonly ConcurrentDictionary<nint, byte> TrackedAddr = new();
    private static readonly ConcurrentDictionary<nint, byte> MemberAddr = new();
    [ThreadStatic] private static int _ownCallOnThread;
    [ThreadStatic] private static int _ownCallSeenOnThread;

    private sealed class CreateItem
    {
        public nint Addr;
        public long Frame;
        public int Own;
        public uint Tid;
        public long Ts;
        public bool VtOk;
        public long A1, A2;               // the hook's a1 and a2, for the GIMMICK line of a create that is not tracked
        public nint A3;                   // the hook's a3: the hunter the barrel is made for (compared with the main player on OnUpdate)
    }

    /// <summary>a gimmick-spawn hook call that did not become a queued create (the values the hook already had).</summary>
    private sealed class UntrackedCall
    {
        public long Frame;
        public uint Tid;
        public long A1, A2, Ret;
        public bool? BarrelVt;            // null = not read (the call returned 0)
        public string Reason = "";
    }

    private sealed class BarrelVals
    {
        public bool Ok;
        public Vector3 Pos;
        public Quaternion Quat;
        public uint St, BE4, BF0, C08, C20, F928, F5D8, F8D8;
        public ulong F878, FB98;
        public uint F92C, FBD4;           // the watch's +0x92C flags and +0xBD4 (from the same block)
        public float Health = float.NaN;
    }

    private sealed class BlastEvent
    {
        public nint Barrel;
        public long Frame;
        public long Ts;
        public uint Tid;
        public int Epoch;
        public int QuestId;
        public CallerScan? Scan;
        public BarrelVals Vals = new();
    }

    private sealed class Shell01Event
    {
        public nint Barrel;
        public long Frame;
        public nint Shell00;
        public nint Owner;
        public bool OwnerOk;
    }

    private static readonly ConcurrentQueue<CreateItem> CreateQueue = new();
    private static int _createQueued;
    private static int _createDropped;
    private static readonly ConcurrentQueue<BlastEvent> BlastQueue = new();
    private static int _blastQueued;
    private static int _blastDropped;
    private static readonly ConcurrentQueue<Shell01Event> Shell01Queue = new();
    private static int _shell01Queued;
    private static int _shell01Dropped;
    private static readonly ConcurrentQueue<(string What, int Id)> QuestCbQueue = new();
    // untracked gimmick-spawn calls, at most MaxGimmickLines + 1 queued per start (the OnUpdate side caps the lines)
    private static readonly ConcurrentQueue<UntrackedCall> UntrackedQueue = new();
    private static long _untrackedQueuedTotal;

    // hook costs
    private sealed class HookCost
    {
        public long Calls;
        public long Ticks;
        public long MaxTicks;

        public void Add(long t)
        {
            Interlocked.Increment(ref Calls);
            Interlocked.Add(ref Ticks, t);
            long m;
            while (t > (m = Interlocked.Read(ref MaxTicks)) && Interlocked.CompareExchange(ref MaxTicks, t, m) != m)
            {
            }
        }

        public string Text => Calls == 0 ? "0 calls" : $"{Calls} calls mean {Ticks * 1e6 / Stopwatch.Frequency / Calls:0.0} us max {MaxTicks * 1e6 / Stopwatch.Frequency:0} us";
    }

    private static readonly HookCost GimmickCost = new();
    private static readonly HookCost ShellCost = new();
    private static long _scanCount;
    private static long _scanTicks;
    private static long _scanMaxTicks;

    // =====================================================================
    // OnUpdate-thread state
    // =====================================================================
    private ModState _state = ModState.NotEnabled;
    private string _modOffWhy = "";
    private PatternResult? _gimmick;
    private PatternResult? _shell;
    private volatile Hook<SpawnGimmickDelegate>? _gimmickHook;
    private volatile Hook<CreateShellDelegate>? _shellHook;
    private SpawnGimmickDelegate? _gimmickDelegate;
    private CreateShellDelegate? _shellDelegate;
    private EventHandler? _processExitHandler;
    private ChainLoop _chain = null!;
    private HitJudge _hit = null!;
    private SoloCheck? _solo;
    private string _soloLoadState = "not checked";   // "ok", "pending sPlayer", or the failure
    private bool _soloOk;
    private string? _soloLastLine;
    private string? _soloHubInfo;
    private string? _lastSoloWhy;
    private bool _lastSoloRf;                      // the last per-second solo check could not read a field
    private bool _soloFirstReadNoted;              // "CHECK solo first read" written once
    private int _sPlayerPendingFrames;             // OnUpdates with a main player while the sPlayer cross-check is pending
    private long _nextSoloStatus;
    private int _processId;
    private bool _prejitDone;
    private bool _broken;
    private int _exceptions;

    // quest, area, player
    private bool _inQuest;
    private bool _questCompleted;
    private int _questId;
    private int _epoch;
    private long _questEnterTs;
    private nint _questInst;
    private long _questInstNextTry;
    private bool _qsOutOfRangeNoted;
    private bool _qsHave;
    private uint _qsValue;
    private long _qsSinceTs;
    private bool _qsOk;
    private string _questWhy = "not in a quest";
    private string? _busyReason;
    private string? _barrelHold;
    private long _readyFrames;
    private long _readySinceTs;
    private nint _mainPlayer;
    private Vector3? _playerPos;
    private bool _createdThisQuest;

    // tracking table
    private enum TrackState { Standing, Blown, MaybeLive }

    private sealed class TrackEntry
    {
        public BarrelKey Key;
        public int OwnNo;
        public int GameNo;
        public string Label = "";
        public TrackState State;
        public long BlownFrame = -1;
        public long BlownTs;
        public uint Be4AtBlast;
        public bool SetupAtBlast;          // the +1 setup values were already in place at its blast read (a child that blew before +1)
        public int MaybeSinceEpoch;
        public long CreateTs;
        public bool? ByMain;               // the create's a3 was the main player (null: the main player was not known then)
        public int Run;
        public int Link;
        public bool SetupDone;
        public bool SetupOk;               // the +1 check passed (SetupAtPlusOne Ok); read by BuildLinkInputs for L4
        public bool Watch5D8;
        public long On5D8 = -1;
        public long Off5D8 = -1;
        public Quaternion RootQuat;
        public bool StillLiveNoted;
        // the +0 pre-setup rule for own barrels, independent of the run (set in DoCreate, applied in StepBlasts)
        public Vector3 PlanSpot;
        public long WritesEndTs = long.MaxValue;   // when our 12 writes ended cleanly; long.MaxValue = never (the rule never matches)
        public string? PreSetupText;               // ChainRules.PreSetupText of its blast read, or null
        public Flight? Flight;                     // set by DoCreate for P1 / P2 after clean writes, else null
        // the watch (Plugin.Volley.cs, step 12c) - its counts and the values of its previous watched read
        public int WatchFrames;
        public int WatchLines;
        public bool WatchHave;
        public bool WOk;
        public uint WBe4, WC08, W92C, WBD4, WSt;
        public uint Pending92C;                    // 92C stop bits first seen at the last watched frame (0 = none)
        public long Pending92CFrame;               // the frame of that first sighting
        public readonly int[] WChanges = new int[6];   // changes per VolleyRules.ChangeFields
        // +0x92C got bit 0x800 at its +1 setup (StreamRules.RemovedAtSetup): the game is removing it; not flown, not
        // standing, its release without a blast is no surprise, and the watch skips it
        public bool RemovedByGame;
        // marked by a clear from the menu (Plugin.Clear.cs); RemovedByGame is set too
        public bool ClearedByKey;
    }

    /// <summary>the flight of one own barrel (OnUpdate thread only; kept on its TrackEntry, so it goes with it).</summary>
    private sealed class Flight
    {
        public ArcLeg Leg;
        public long StartFrame = -1;       // the frame whose +1 setup check passed (the barrel stands at the start); writes from the next frame
        public long StartTs;               // the start of that OnUpdate; s = (now - StartTs) / flight time
        public bool Flying;                // writing each OnUpdate
        public bool Stopped;               // no more writes (blast, arrival, epoch, chain off or surprise); the barrel is still watched
        public string? StopWhy;
        public Vector3 LastWritten;        // the start point (DoCreate) until the first flight write
        public Vector3? PrevWritten;
        public int FlightFrames;           // OnUpdates with a write
        public int GameMoved;              // OnUpdates where +0x160 did not hold our last write
        public long LastStepFrame = -1;    // the start frame, then the frame of each write; a gap (a frame without its step) stops the flight
        public long LastStepTs;            // the same in Stopwatch time: an OnUpdate gap over 100 ms (frames not counted) stops it too
        public long ArriveFrame = -1;      // the frame of the last write (s = 1, the spot)
        public long ArriveTs;
        public bool BlastNoted;
        // the tumble (StreamRules.TumbleQuat), written to +0x170..+0x17C each flight frame after the position
        public bool Spin;                  // the leg tumbles and the game has not driven the quat yet
        public bool QuatDriven;            // +0x170 did not hold our last quat write: no more quat writes for this barrel (no OFF)
        public double Yaw0Deg;             // the yaw of its quat at the +1 setup read
        public Quaternion LastQuat;        // our last quat write (the +1 setup read until the first write)
        public int QuatWrites;
        public double LastTumbleDeg = double.NaN;   // the tumble angle of our last tumble quat write (NaN before any)
        public string? UprightText;        // what the stop did about the quat (set upright, or why not), for the stopped line
        public bool BasisNoted;            // the one log line of where the rotation shows in +0x190..+0x25B
        public int FrameLines;             // per-frame FLIGHT lines of this flight
        // a speed-up after a near blast (ChainLoop RetimeRequest, StepRetimes): from RetimeTs the rest of the flight (from s =
        // RetimeS) takes RetimeRemainS (StreamRules.RetimedProgress); RetimeTs 0 = not sped up (s from StartTs and the leg's flight time)
        public long RetimeTs;
        public double RetimeS;
        public double RetimeRemainS;
        // homing. Run = the run of its plan; HomeDelta = the spot's horizontal move since its launch as last used (kept as it
        // was once its run is no longer the active one, so the point never jumps); HomeShiftU = the largest endpoint shift so far
        public int Run;
        public Vector3 HomeDelta;
        public float HomeShiftU;
        public bool HomeNoted;             // its one HOMING member line was written
        public Vector3? RootSpot;          // the root's spot of its run at its create (the ARRIVE line; null for the probes)
    }

    // the settings (loaded in OnLoad; Enabled is passed to ChainLoop.OnEnabled every OnUpdate)
    private Config _config = new();
    private bool _saveBroken;          // the config file could not be read or written: it is never overwritten in this start

    private readonly List<TrackEntry> _table = new();
    private readonly Dictionary<nint, TrackEntry> _byAddr = new();
    // the per-start caps of the CAUSE and GIMMICK lines (OnUpdate thread)
    private readonly LineCap _causeCap = new(PluginRules.MaxCauseLines);
    private readonly LineCap _gimmickCap = new(PluginRules.MaxGimmickLines);
    private string? _trackIncomplete;
    private int _gameNo;
    private int _releaseLines;
    private int _peakLiveStart;

    // run statistics
    // frame times in fixed histograms
    private readonly FrameStats _runFrameMs = new();
    private readonly FrameStats _runCostMs = new();
    private readonly FrameStats _questIdleFrameMs = new();
    private long _runScanCount;
    private double _runScanUsSum;
    private double _runScanUsMax;
    private long _runCensusCount;
    private double _runCensusUsSum;
    private long _lastUpdateTs;
    private long _fpsWindowStart;
    private long _fpsWindowFrames;
    private double _fps;
    private string? _lastRunStopText;
    private long _lastRunStopTs;
    private long _statusToggleUntil;
    private long _nextHeartbeat;
    private readonly FrameStats _hbFrameMs = new();
    private readonly FrameStats _hbCostMs = new();
    private long _hbMonsterReads;      // monster field reads (census and watch) since the last heartbeat
    private double _hbMonsterReadUs;

    // =====================================================================
    // log
    // =====================================================================
    private static string _logPath = "";
    private static volatile bool _logOn;        // WriteLog is on and the log file path is set
    private static readonly ConcurrentQueue<string> Pending = new();
    private static int _pendingCount;
    private static int _droppedLines;
    private static long _droppedTotal;         // all lines dropped for a full queue in this start
    private static long _logBytes;
    private static volatile int _flushNow;
    private static long _lastFlushTs;
    private static readonly ConcurrentDictionary<string, int> KindCounts = new();
    private static readonly object FlushLock = new();
    private static readonly HashSet<string> UrgentKinds = new() { "OFF", "UNEXPECTED", "EXCEPTION", "QUEST", "RUN", "READBACK", "TRACK", "MOD" };
    private static readonly HashSet<string> GuardKinds = new() { "RUN", "OFF", "UNEXPECTED", "FRAME" };

    // a run with no count cap must not use up the per-start line caps of the per-link / per-member kinds for the runs after
    // it: while a run is active (_budgetRun != 0) each of these kinds writes at most StreamRules.MaxRunLinesPerKind lines; the rest are
    // counted and named in one LOG line at the run's end (RUN, PAIRS, REPLAN, the problem kinds and the run's summary lines, RunSummary,
    // are never held back)
    private static readonly HashSet<string> RunBudgetKinds = new()
    {
        "LINK", "STREAM", "CREATE", "FLIGHT", "ARRIVE", "SETUP", "RELEASE", "BLAST", "VERDICT", "CENSUS", "WATCH", "IDTABLE", "DROP", "RISE",
        "HOMING", "CAUSE", "GIMMICK", "5D8", "QUAT", "ROOT",
    };
    private static readonly ConcurrentDictionary<string, int> RunKindCounts = new();
    private static volatile int _budgetRun;

    /// <summary>a run's summary line of a budgeted kind ("STREAM run N members: ...", "HOMING run N: ..."): never held back.</summary>
    private static bool RunSummary(string kind, string text) =>
        kind == "STREAM" ? text.StartsWith("STREAM run ", StringComparison.Ordinal) && text.Contains(" members: ", StringComparison.Ordinal)
        : kind == "HOMING" && text.StartsWith("HOMING run ", StringComparison.Ordinal);

    /// <summary>
    /// a line of a budgeted kind that explains an OFF, an UNEXPECTED or a removal by the game: never held back
    /// (the per-run budget once hid the values of a late "SETUP ... FAILED" behind its OFF line). Matched by its fixed words: SETUP
    /// FAILED / not set up / not checked / removed by the game, CREATE NOT made / a game create during our call, the stream's
    /// "released by the game", and any line naming the chain going off.
    /// </summary>
    private static bool ExplainsProblem(string kind, string text) =>
        kind switch
        {
            "SETUP" => text.Contains(" FAILED", StringComparison.Ordinal) || text.Contains("removed by the game", StringComparison.Ordinal) ||
                       text.Contains("not set up", StringComparison.Ordinal) || text.Contains("not checked", StringComparison.Ordinal) ||
                       text.Contains("before setup", StringComparison.Ordinal),
            "CREATE" => text.Contains(" NOT made", StringComparison.Ordinal) || text.Contains("create ran during our call", StringComparison.Ordinal),
            _ => text.Contains("removed by the game", StringComparison.Ordinal) || text.Contains("released by the game", StringComparison.Ordinal),
        } || text.Contains("chain off", StringComparison.Ordinal);

    /// <summary>starts the per-run line budget for run (0: none).</summary>
    private static void StartRunBudget(int run)
    {
        RunKindCounts.Clear();
        _budgetRun = run;
    }

    /// <summary>ends the per-run line budget; one LOG line names what was held back (null when nothing).</summary>
    private static void EndRunBudget(int run)
    {
        if (_budgetRun == 0)
            return;
        _budgetRun = 0;
        var held = RunKindCounts.Where(kv => kv.Value > StreamRules.MaxRunLinesPerKind).OrderBy(kv => kv.Key, StringComparer.Ordinal)
                                .Select(kv => $"{kv.Key} {kv.Value - StreamRules.MaxRunLinesPerKind}").ToList();
        RunKindCounts.Clear();
        if (held.Count > 0)
            Note("LOG", $"LOG run {run}: lines held back after {StreamRules.MaxRunLinesPerKind} per kind in this run: {string.Join(", ", held)}");
    }

    /// <summary>
    /// Opens the own log file (only when WriteLog is on): &lt;game&gt;\nativePC\plugins\CSharp\MultiplyingMegaBarrels\logs, the game
    /// folder being the folder of the game's exe. Without this call no file or folder is created and Note writes nothing to a file.
    /// </summary>
    private static void OpenLog()
    {
        try
        {
            string? exe;
            using (var proc = Process.GetCurrentProcess())
                exe = proc.MainModule?.FileName;
            var root = (exe is not null ? Path.GetDirectoryName(exe) : null) ?? Environment.CurrentDirectory;
            var dir = Path.Combine(root, "nativePC", "plugins", "CSharp", ModFolder, "logs");
            Directory.CreateDirectory(dir);
            _logPath = Path.Combine(dir, $"{ModFolder}_{DateTime.Now:yyyy-MM-dd_HHmmss}.log");
            _logOn = true;
        }
        catch (Exception e)
        {
            _logPath = "";
            _logOn = false;
            ToSplLog(false, $"could not open its own log file, no log is written: {e.GetType().Name}: {e.Message}");
        }
    }

    // ---- problem lines into the SharpPluginLoader log (whatever WriteLog says), at most MaxSplLines per game start ----
    private const int MaxSplLines = 40;
    private static volatile bool SoloOnlyAtLoad;   // the SoloOnly setting (set once in LoadConfig; read by IsProblemLine)
    private static int _splLines;
    private static readonly ConcurrentQueue<(bool Error, string Text)> SplQueue = new();

    /// <summary>The line kinds that signal a problem: an exception, an unexpected value, the chain or the MOD turned off by a safety
    /// stop, a load check that failed, a refused load or hook.</summary>
    private static bool IsProblemLine(string kind, string text) =>
        kind is "UNEXPECTED" or "EXCEPTION" or "MOD"
        || (kind == "OFF" && !text.Contains(" cleared ", StringComparison.Ordinal))
        || (kind == "CHECK" && text.Contains("FAILED", StringComparison.Ordinal)
            && !(text.StartsWith("CHECK solo", StringComparison.Ordinal) && !SoloOnlyAtLoad))
        || ((kind == "LOAD" || kind == "HOOK") && text.Contains("refused", StringComparison.Ordinal));

    /// <summary>Queues one line for the SharpPluginLoader log (written on the OnUpdate / load thread by DrainSplLog). Rate-limited.</summary>
    private static void ToSplLog(bool error, string text)
    {
        try
        {
            if (Volatile.Read(ref _splLines) > MaxSplLines)
                return;
            var n = Interlocked.Increment(ref _splLines);
            if (n > MaxSplLines + 1)
                return;
            if (n == MaxSplLines + 1)
                SplQueue.Enqueue((false, $"[{ModFolder}] {MaxSplLines} problem lines in this game start: further ones are not repeated here" +
                                         (_logOn ? " (they are in the own log file)" : " (set WriteLog to true to get them all in a log file)")));
            else
                SplQueue.Enqueue((error, $"[{ModFolder}] {text}"));
        }
        catch
        {
            // the log must never break the game
        }
    }

    /// <summary>Writes the queued SharpPluginLoader log lines (OnLoad, OnUpdate and OnUnload only).</summary>
    private static void DrainSplLog()
    {
        try
        {
            while (SplQueue.TryDequeue(out var l))
            {
                if (l.Error)
                    Log.Error(l.Text);
                else
                    Log.Warn(l.Text);
            }
        }
        catch
        {
            // nothing more to do
        }
    }

    private static void Note(string kind, string text)
    {
        try
        {
            if (IsProblemLine(kind, text))
                ToSplLog(kind == "EXCEPTION", text);
            if (Interlocked.Read(ref _logBytes) > MaxLogBytes && !GuardKinds.Contains(kind))
                return;
            if (_budgetRun != 0 && RunBudgetKinds.Contains(kind) && !RunSummary(kind, text) && !ExplainsProblem(kind, text) &&
                RunKindCounts.AddOrUpdate(kind, 1, (_, v) => v == int.MaxValue ? v : v + 1) > StreamRules.MaxRunLinesPerKind)
                return;   // counted, named in the LOG line at the run's end
            var n = KindCounts.AddOrUpdate(kind, 1, (_, v) => v == int.MaxValue ? v : v + 1);   // saturating
            if (n > MaxLinesPerKind)
            {
                if (n == MaxLinesPerKind + 1)
                    Enqueue($"LIMIT {kind} reached ({MaxLinesPerKind} lines)");
                return;
            }
            Enqueue(text);
            if (UrgentKinds.Contains(kind))
                _flushNow = 1;
        }
        catch
        {
            // the log must never break the game
        }
    }

    private static void Enqueue(string text)
    {
        if (!_logOn)
            return;   // WriteLog off: nothing is queued (the problem lines went to the SharpPluginLoader log in Note)
        if (Interlocked.Increment(ref _pendingCount) > MaxPendingLines)
        {
            Interlocked.Decrement(ref _pendingCount);
            Interlocked.Increment(ref _droppedLines);
            Interlocked.Increment(ref _droppedTotal);
            return;
        }
        Pending.Enqueue($"{DateTime.Now:HH:mm:ss.fff} [f={Interlocked.Read(ref _frameNo)}] {text}");
    }

    private static void Flush()
    {
        if (string.IsNullOrEmpty(_logPath))
            return;
        lock (FlushLock)
        {
            var lines = new List<string>();
            while (Pending.TryDequeue(out var line))
            {
                Interlocked.Decrement(ref _pendingCount);
                lines.Add(line);
            }
            var dropped = Interlocked.Exchange(ref _droppedLines, 0);
            if (dropped > 0)
                lines.Add($"{DateTime.Now:HH:mm:ss.fff} [f={Interlocked.Read(ref _frameNo)}] LOG {dropped} lines dropped (queue full)");
            _flushNow = 0;
            Interlocked.Exchange(ref _lastFlushTs, Stopwatch.GetTimestamp());
            if (lines.Count == 0)
                return;
            try
            {
                File.AppendAllLines(_logPath, lines);
                long bytes = 0;
                foreach (var l in lines)
                    bytes += l.Length + 2;
                Interlocked.Add(ref _logBytes, bytes);
            }
            catch (Exception e)
            {
                ToSplLog(true, $"could not write log, the own log is turned off for this game start: {e.Message}");
                _logPath = "";
                _logOn = false;
            }
        }
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    private static double Us(long ticks) => ticks * 1e6 / Stopwatch.Frequency;
    private static string V3(Vector3 v) => ChainRules.V(v);

    // =====================================================================
    // load
    // =====================================================================

    private delegate nint CreateShellDelegate(nint shlp, nint parent1, nint parent2, nint shellParams, int index1, int index2, byte register);
    private delegate nint SpawnGimmickDelegate(nint a1, nint a2, nint a3, nint a4, nint s5, nint s6, nint s7, nint s8);

    public void OnLoad()
    {
        try
        {
            LoadConfig();
            LoadCore();
        }
        catch (Exception e)
        {
            try
            {
                Log.Error($"[{ModFolder}] load error, the plugin stays off: {e.GetType().Name}: {e.Message}");
            }
            catch
            {
                // nothing
            }
        }
        DrainSplLog();
        try
        {
            Log.Info($"[{ModFolder}] loaded {Version}: enabled {_config.Enabled}, solo only {_config.SoloOnly}, " +
                     $"{(_state == ModState.Ready ? "load checks passed" : $"OFF for this game start ({(_modOffWhy.Length > 0 ? _modOffWhy : "load error")})")}, " +
                     $"solo check {_soloLoadState}, status window {_config.ShowStatus}, log {(_logOn ? _logPath : "off")}");
        }
        catch
        {
            // nothing
        }
    }

    /// <summary>
    /// Reads the config (SharpPluginLoader's ConfigManager) and writes it back with every field, so the file always lists all four
    /// settings. A file that cannot be read leaves the plugin off for this start and is never overwritten (_saveBroken).
    /// </summary>
    private void LoadConfig()
    {
        var readOk = true;
        try
        {
            _config = ConfigManager.GetConfig<Config>(this) ?? new Config();
            if (_config.Version != "1")
                _config.Version = "1";
        }
        catch (Exception e)
        {
            readOk = false;
            _config = new Config { Enabled = false };
            _saveBroken = true;
            ToSplLog(false, $"could not read the config, so the plugin stays OFF for this game start and the file is not overwritten; fix the file (valid JSON) and restart: {e.GetType().Name}: {e.Message}");
        }
        if (readOk)
        {
            try
            {
                ConfigManager.SaveConfig<Config>(this);
            }
            catch (Exception e)
            {
                _saveBroken = true;
                ToSplLog(false, $"could not write the config (read-only or locked?), the values read are used: {e.GetType().Name}: {e.Message}");
            }
        }
        SoloOnlyAtLoad = _config.SoloOnly;
        _cfgGuard = new ConfigGuard(BeforeConfigUnload);
    }

    // SharpPluginLoader saves the cached config typed as IConfig when it unloads the plugin (Name and Version only). It disposes the
    // plugin's IDisposable fields first, so this guard takes the config out of the cache and the full file is kept.
    private sealed class ConfigGuard : IDisposable
    {
        private Action? _a;

        public ConfigGuard(Action a) => _a = a;

        public void Dispose()
        {
            var a = _a;
            _a = null;
            try
            {
                a?.Invoke();
            }
            catch
            {
                // nothing
            }
        }
    }

    private ConfigGuard? _cfgGuard;
    private volatile bool _unloading;

    private void BeforeConfigUnload()
    {
        if (_unloading)
            return;
        _unloading = true;
        // No save here: the config never changes after the load (which already wrote every field), and a save at unload would
        // overwrite changes the user made to the file while the game was running.
        try
        {
            var f = typeof(ConfigManager).GetField("Configs", BindingFlags.NonPublic | BindingFlags.Static);
            if (f?.GetValue(null) is System.Collections.IDictionary d)
            {
                var key = Author + ":" + Name;
                if (d.Contains(key))
                    d.Remove(key);
            }
        }
        catch
        {
            // nothing
        }
    }

    private void LoadCore()
    {
        _chain = new ChainLoop(Note, Stopwatch.Frequency, null, stream: true);   // the stream (it implies the volley path)
        _hit = new HitJudge(Note, Stopwatch.Frequency);
        _chain.StreakSource = () => _hit.StreakText(_chain.RunNo);   // the miss streak in the STREAM member lines (log text only)
        try
        {
            if (_config.WriteLog)
                OpenLog();   // else no file or folder is created
            Note("LOAD", $"LOAD MultiplyingMegaBarrels v{Version} {BuildKind} (assembly {AssemblyVersionText()}) build mvid {BuildMarker()} SPL {typeof(IPlugin).Assembly.GetName().Version}");
            if (!_config.Enabled)
            {
                // nothing runs in this game start: no scan, no hook, no per-frame work (UpdateCore returns in state NotEnabled)
                _modOffWhy = "Enabled is false";
                Note("LOAD", "LOAD Enabled is false: no scan and no hook in this game start");
                Flush();
                return;
            }
            Note("MODE", $"MODE stream: each accepted root gives a stream of own barrels that goes on until {StreamRules.MissStopFor(_chain.Pairs)} of its blasts in a row missed the monster " +
                         $"(the hit judge's verdicts, a hit resets the count; in a room someone else posted a blast with a live monster near and no drop seen settles UNSEEN and weighs " +
                         $"{HitJudge.UnseenUnits}/{HitJudge.MissUnits} of a miss, and a later drop of that monster turns the newest UNSEEN into hits, about one per {HitJudge.BarrelDropHp:0} HP; " +
                         $"the member launched when that is decided is the last, planned {StreamRules.LastArrivalStepMs:0} ms after the one before it), " +
                         $"or another stop below, {(_chain.CountCaps ? $"at most {StreamRules.M} (the backstop)" : "with no count cap")}, scheduled by arrival: S(k) is planned to arrive " +
                         $"{StreamRules.FirstArrivalMs:0} + {StreamRules.ArrivalStepMs:0} (k - 1) ms after the root's blast (a last one {StreamRules.LastArrivalStepMs:0} ms after the one before it: it dives into that blast). Each is launched as early as allowed (S1 from " +
                         $"{ChainLoop.WaitListMs[0]:0} ms after the root's blast, floor {ChainLoop.FloorMs:0} ms and {ChainLoop.MinFramesBetweenCreates} frames between creates); its " +
                         $"flight is the planned arrival minus the launch and one frame, clamped to {StreamRules.MinFlightS:0.00}..{StreamRules.MaxFlightS:0.00} s (a launch waits " +
                         $"while it would be longer), while at most {StreamRules.StandCapFor(_chain.Pairs)} barrels stand (this run's flying or arrived ones + game barrels within {StreamRules.NearSpotU:0} u of the spot, a wait), " +
                         $"at most {StreamRules.TrackedCapFor(_chain.Pairs)} tracked barrels stand (all unblown{(_chain.Pairs ? ", own and game, earlier runs' leftovers included: the BE4 share cap, as they share the two BE4 values" : "")}, a wait) " +
                         $"and the live cap {_chain.LiveCap} holds (a wait); a member standing unblown " +
                         $"{StreamRules.BrokenAfterMs:0} ms after its arrival stops the launching (cascade broken); " +
                         $"launching stops for the run after {StreamRules.QuietS:0.0} s without a blast of the run (the root or an own barrel), not before " +
                         $"+{StreamRules.QuietNotBeforeSinceRootMs:0} ms. Each starts flight x {StreamRules.SpeedUps:0} u/s ({StreamRules.MinStartDistance:0}..{StreamRules.StartDistance:0} u) " +
                         $"from the spot at its height, the start bearings {StreamRules.GoldenDeg:0.0} deg apart (golden angle, deterministic per root), and flies on an " +
                         $"inward spiral (bearing sweep {StreamRules.SweepLowDeg:0}..{StreamRules.SweepDeg:0} deg with the flight time, alternating direction; radius and bearing " +
                         $"eased s^2) to its own target {StreamRules.TargetOffset:0} u from the spot, height a parabola with its peak {StreamRules.PeakLowH:0}..{StreamRules.PeakH:0} u " +
                         $"above the line; it tumbles ({StreamRules.TumbleTurnsPerS:0.0} turns per second about a horizontal axis at right " +
                         $"angles to its motion, plus {StreamRules.YawTurns * 360:0} deg of yaw), is set upright on arrival, then holds (no writes) and is watched until " +
                         "its blast or release. BE4 the two values of the root's hunter slot only (0xD8 / 0xD9 for slot 0), alternating per own create, C20 the root's slot; own barrels may share BE4 while standing; " +
                         "BE4 and C08 are never written again after the create's 12 writes. A barrel whose +0x92C newly has bit 0x800 at its +1 setup is left to the game (not flown, no OFF). " +
                         $"No new root while a stream launches or flies (the run ends when the launching is over and none of its barrels flies; the ones still standing are left as ordinary own barrels; backstop {StreamRules.BackstopS:0} s after " +
                         $"{(_chain.CountCaps ? "the root's blast" : "the watching began")}, no OFF). Switched off (Enabled false), flights already out finish and no new one starts. " +
                         $"no count cap {(_chain.CountCaps ? "off" : "on")} (no {StreamRules.M} per root, no {ChainLoop.MaxOwnCreatesPerStart} per game start, no {ChainLoop.MaxLinksPerRun} links per run; " +
                         $"the per-run records and the log are bounded: at most {StreamRules.MaxRunLinesPerKind} lines of each per-link / per-member kind per run, the rest counted in one LOG line); " +
                         $"refill {(_chain.Refill ? "on" : "off")} (a member the game removed at its +1 setup is replaced for its slot and role at the slot's plan from an allowed bearing, " +
                         $"skipped when a {StreamRules.MinFlightS:0.00}-s flight cannot make it, at most {StreamRules.MaxRefillTries} per slot and role); re-throw {(_chain.Rethrow ? "on" : "off")} " +
                         $"(a member standing unblown {StreamRules.RethrowAfterMs:0} ms after its arrival while a blast came within {StreamRules.SpotReachU:0} u of the spot in the last " +
                         $"{StreamRules.SpotQuietMs:0} ms and more is coming is flown again from where it stands in {StreamRules.RethrowMinS:0.0}..{StreamRules.RethrowMaxS:0.0} s to " +
                         $"{StreamRules.TargetOffset:0} u from the spot, arriving with the next member; at most {StreamRules.MaxRethrows} per barrel, one per frame); own leftovers as roots " +
                         $"{(_chain.LeftoverRoots ? "on" : "off")} (with no run active an own barrel left standing that blows by any cause starts a stream like a placed barrel, not during " +
                         $"the quest-end wind-down; during a run its blast is the run's flame); the spot rule {(_chain.SpotStop ? "on" : "off")} (from +{StreamRules.SpotArmMs:0} ms, no blast " +
                         $"of the run within {StreamRules.SpotReachU:0} u of the spot for over {StreamRules.SpotQuietMs:0} ms while a launched member is unblown stops the launching). " +
                         $"pairs {(_chain.Pairs ? "on" : "off")} (the members come in slots of two, every {StreamRules.SlotStepMs:0} ms: the odd link is the slot's RELAY, its end " +
                         $"bearing always turned {StreamRules.RelayStepDeg:+0;-0} deg from its anchor (the previous slot's relay, or its spread when that relay was lost; a banned start " +
                         $"changes the relay's sweep within {StreamRules.RelayMinSweepDeg:0}..{StreamRules.RelayMaxSweepDeg:0} deg, never its end bearing or start distance), the even link its SPREAD, " +
                         $"{StreamRules.SpreadOffsetDeg:0} deg from its relay (never within {StreamRules.SpreadMinGapDeg:0} deg; a banned start takes the next free end bearing at the full " +
                         $"distance), both at the slot's planned arrival and sweeping counter-clockwise; the miss stop counts {StreamRules.MissStopFor(_chain.Pairs)} member blasts; a slot " +
                         $"standing over {StreamRules.BrokenAfterMs:0} ms after its arrival, or {StreamRules.PairEarlyGraceMs:0} ms past its plan with no blast for over " +
                         $"{StreamRules.PairQuietMs:0} ms, stops the launching, and so does a member standing over {StreamRules.MemberStandMs:0} ms after its arrival with no blast " +
                         $"of the run within {StreamRules.MemberReachU:0} u of where it landed for over {StreamRules.MemberQuietMs:0} ms (the member rule); " +
                         $"the S(k) schedule, the {StreamRules.MissStreakStop}-blast miss stop, the golden-angle bearings and the single-member cascade-broken rule above are the pairs-off rules). " +
                         $"re-anchor {(_chain.Reanchor ? "on" : "off")} (the latest member blast set off by another barrel (0DC) within {StreamRules.ReanchorNearU:0} u of the spot " +
                         $"is the anchor; when it came more than {StreamRules.ReanchorDeadbandMs:0} ms before its member's plain plan, the links not launched yet come (that lead - " +
                         $"{StreamRules.ReanchorDeadbandMs:0} ms) earlier than plain, at most {StreamRules.MaxPullMs:0} ms, at least {StreamRules.ReanchorMinStepMs:0} ms after the one before, " +
                         $"only with room under the caps for one more and never with a flight under {StreamRules.ReanchorMinFlightS:0.0} s; members in flight are not retimed; the 700-ms " +
                         $"stop is also armed in flight: {(StreamRules.StopFromFlight ? "on" : "off")}); homing {(StreamRules.Homing ? "on" : "off")} (the spot moves toward " +
                         $"the nearest live large monster within the height and range gates at most {StreamRules.HomingSpeedUps:0} u/s, at most {StreamRules.HomingMaxOffsetU:0} u from the root's spot, stopping " +
                         $"{StreamRules.HomingStopU:0} u from it, at the root spot's height, not while the monster is over {StreamRules.HomingMaxDyU:0} u above or below or beyond " +
                         $"{StreamRules.HomingRangeU:0} u{(StreamRules.FreezeHomingOnRemoval ? ", stopped for the run by a member removed at its start after the spot moved" : ", not stopped by a member removed at its start")}; members in flight follow it smoothly). " +
                         "Flights write +0x160..+0x168 and +0x170..+0x17C of own " +
                         $"verified barrels only (FLIGHT lines {StreamRules.MaxFlightLines} of which per-frame {StreamRules.MaxFlightFrameLines}, ARRIVE lines " +
                         $"{StreamRules.MaxArriveLines}, WATCH lines {VolleyRules.MaxWatchLines} (changes only), IDTABLE lines {VolleyRules.MaxIdTableLines} per start)");
            Note("CONFIG", $"CONFIG Enabled {_config.Enabled}, SoloOnly {_config.SoloOnly}, WriteLog {_config.WriteLog}, ShowStatus {_config.ShowStatus}" +
                           $"{(_saveBroken ? " (the config file is not written in this start)" : "")}");
            _processExitHandler = (_, _) =>
            {
                try
                {
                    Note("LOAD", "PROCESS exit (the game is closing normally)");
                    Flush();
                }
                catch
                {
                    // nothing
                }
            };
            AppDomain.CurrentDomain.ProcessExit += _processExitHandler;
            _processId = Environment.ProcessId;
            NoteGameModule();
            ReadSections();
            Flush();
            _state = ModState.Off;
            if (!_sectionsOk)
            {
                ModOff("the game's sections could not be read", null);
                return;
            }
            _gimmick = ScanOne("gimmick-spawn", GimmickSpawnPattern, GimmickSpawnBack);
            var gRva = _gimmick.Target != 0 ? (long)(_gimmick.Target - _modBase) : -1;
            Note("CHECK", $"CHECK gimmick-spawn {(_gimmick.Target != 0 && gRva == KnownGimmickCreateRva ? "ok" : "FAILED")}: {_gimmick.Summary}, start +0x{gRva:X} (expected +0x{KnownGimmickCreateRva:X})");
            if (_gimmick.Target == 0 || gRva != KnownGimmickCreateRva)
            {
                ModOff($"the create function was not confirmed ({_gimmick.Summary})", null);
                return;
            }
            _shell = ScanOne("shell-create", ShellCreatePattern, ShellCreateBack);
            Note("CHECK", $"CHECK shell-create {(_shell.Target != 0 ? "ok" : "FAILED")}: {_shell.Summary}" +
                          (_shell.Target != 0 ? $" at +0x{(long)(_shell.Target - _modBase):X}" : ""));
            if (_shell.Target == 0)
            {
                ModOff($"the shell-create function was not confirmed ({_shell.Summary})", null);
                return;
            }
            if (FindAddUnitGlobals() is { } au)
            {
                Note("CHECK", $"CHECK addunit FAILED: {au}");
                ModOff($"the AddUnit lock globals were not found ({au})", null);
                return;
            }
            Note("CHECK", "CHECK addunit ok");
            // the read-only ID table look (Plugin.Volley.cs); without it the plugin goes on, only the table is not read
            string? idt;
            try
            {
                idt = FindIdTable();
            }
            catch (Exception ie)
            {
                idt = $"exception {ie.GetType().Name}";
            }
            if (idt is not null)
            {
                _idMgrGlobal = 0;
                Note("CHECK", $"CHECK id-table not found: {idt}; ID table not read (no pattern)");
            }
            else
                Note("CHECK", $"CHECK id-table ok: manager global {CodeText(_idMgrGlobal)}, entries [0xD8]..[0xDF] of [manager+0x{IdTableField:X}] are read (never written) each watched frame");
            if (CheckStoreWidths() is { } sw)
            {
                Note("CHECK", $"CHECK store widths FAILED: {sw}");
                ModOff($"the write widths are not confirmed ({sw})", null);
                return;
            }
            Note("CHECK", "CHECK store widths ok");
            // the solo check. With SoloOnly a failure leaves the MOD hooked but the chain off for this start (fail-safe); without
            // SoloOnly the solo check is not needed and a failure is only logged
            if (ScanSolo(out var netGlobal) is { } so)
            {
                _soloLoadState = so;
                Note("CHECK", $"CHECK solo FAILED: {so}");
                Note("SOLO", $"SOLO check unavailable: {so}");
                if (_config.SoloOnly)
                    _chain.ChainOff(OffClass.ForStart, $"solo check unavailable: {so}", 0);
                else
                    Note("SOLO", "SOLO not needed: SoloOnly is false, the chain also runs in multiplayer");
            }
            else
            {
                _solo = new SoloCheck(new GameMem(), netGlobal, _modBase + (nint)SoloCheck.SPlayerRva);
                _soloLoadState = "pending sPlayer";
                CheckSPlayer(atLoad: true);
            }
            // hooks
            if (HookStartProblem(_shell.Target, _shell.StartBytes) is { } hs)
            {
                Note("HOOK", $"HOOK refused shell-create: {hs}");
                ModOff($"shell-create: {hs}", null);
                return;
            }
            if (HookStartProblem(_gimmick.Target, _gimmick.StartBytes) is { } hg)
            {
                Note("HOOK", $"HOOK refused gimmick-spawn: {hg}");
                ModOff($"gimmick-spawn: {hg}", null);
                return;
            }
            Note("HOOK", $"HOOK start bytes ok: shell-create {Hex(_shell.StartBytes ?? Array.Empty<byte>())}; gimmick-spawn {Hex(_gimmick.StartBytes ?? Array.Empty<byte>())}");
            Flush();
            _shellDelegate = OnShellCreate;
            _shellHook = Hook.Create((long)_shell.Target, _shellDelegate);
            Note("HOOK", $"HOOK installed shell-create at +0x{(long)(_shell.Target - _modBase):X} (first bytes now {StartBytesText(_shell.Target)})");
            Flush();
            _gimmickDelegate = OnSpawnGimmick;
            _gimmickHook = Hook.Create((long)_gimmick.Target, _gimmickDelegate);
            Note("HOOK", $"HOOK installed gimmick-spawn at +0x{(long)(_gimmick.Target - _modBase):X} (first bytes now {StartBytesText(_gimmick.Target)})");
            _state = ModState.Ready;
            _modReady = 1;
            Note("LOAD", $"LOAD ready: chain {(_config.Enabled ? "ON" : "OFF (Enabled false)")} from the next frame (solo only {_config.SoloOnly}, solo check {_soloLoadState})");
        }
        catch (Exception e)
        {
            Note("EXCEPTION", $"EXCEPTION OnLoad {e.GetType().Name}: {e.Message}");
            ModOff($"exception at load ({e.GetType().Name})", null);
        }
        Flush();
    }

    private static string AssemblyVersionText()
    {
        try
        {
            return typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "?";
        }
        catch
        {
            return "?";
        }
    }

    private static string BuildMarker()
    {
        try
        {
            return typeof(Plugin).Assembly.ManifestModule.ModuleVersionId.ToString("N");
        }
        catch
        {
            return "?";
        }
    }

    private void ModOff(string why, string? line)
    {
        _state = ModState.Off;
        _modReady = 0;
        _modOffWhy = why;
        if (line is not null)
            Note("LOAD", line);
        _scanRoots = 0;
        StopAllFlights($"MOD off ({why})");   // no flight write after this (StepFrame no longer runs either)
        // never unhook at run time. A hook may be running on another thread right now (WaitFor reads the hook field),
        // so the hooks stay installed and inert (_modReady = 0: they only call Original and enqueue nothing). Dispose is in OnUnload only.
        Note("MOD", $"MOD off for this start: {why} ({(_shellHook is not null || _gimmickHook is not null ? "hooks left installed, inert" : "no hooks were installed")})");
        try
        {
            var f = Interlocked.Read(ref _frameNo);
            _chain.ChainOff(OffClass.ForStart, $"MOD off: {why}", f);
            TakeEnded(f);
        }
        catch (Exception e)
        {
            Note("EXCEPTION", $"EXCEPTION MOD off {e.GetType().Name}: {e.Message}");
        }
        Flush();
    }

    /// <summary>sPlayer = [exe+0x500ECA0] must equal SingletonManager's sPlayer (a pure lookup). Pending until both exist.</summary>
    private void CheckSPlayer(bool atLoad)
    {
        if (_solo is null || _soloOk || _soloLoadState != "pending sPlayer")
            return;
        nint fixedP = 0, single = 0;
        var g = _solo.SPlayerGlobal;
        if (IsReadable(g, 8))
            fixedP = MemoryUtil.Read<nint>(g);
        try
        {
            single = SingletonManager.GetSingleton("sPlayer")?.Instance ?? 0;
        }
        catch
        {
            single = 0;
        }
        if (fixedP == 0 || single == 0)
        {
            if (atLoad)
                Note("CHECK", $"CHECK solo sPlayer pending: [exe+0x{SoloCheck.SPlayerRva:X}] = 0x{fixedP:X}, SingletonManager sPlayer = 0x{single:X} (checked again in OnUpdate)");
            return;
        }
        if (fixedP != single)
        {
            _soloLoadState = $"[exe+0x{SoloCheck.SPlayerRva:X}] = 0x{fixedP:X} differs from SingletonManager sPlayer 0x{single:X}";
            Note("CHECK", $"CHECK solo FAILED: {_soloLoadState}");
            Note("SOLO", $"SOLO check unavailable: {_soloLoadState}");
            if (_config.SoloOnly)
                _chain.ChainOff(OffClass.ForStart, $"solo check unavailable: {_soloLoadState}", Interlocked.Read(ref _frameNo));
            else
                Note("SOLO", "SOLO not needed: SoloOnly is false, the chain also runs in multiplayer");
            return;
        }
        _soloLoadState = "ok";
        _soloOk = true;
        Note("CHECK", $"CHECK solo ok: sPlayer 0x{fixedP:X} from [exe+0x{SoloCheck.SPlayerRva:X}] equals SingletonManager sPlayer");
    }

    /// <summary>The sPlayer cross-check never resolved: the solo check is unavailable for this start.</summary>
    private void SPlayerPendingFailed(string why, long frame)
    {
        _soloLoadState = $"sPlayer {why}";
        Note("CHECK", $"CHECK solo FAILED: sPlayer {why}");
        Note("SOLO", $"SOLO check unavailable: sPlayer {why}");
        if (_config.SoloOnly)
            _chain.ChainOff(OffClass.ForStart, $"solo check unavailable: sPlayer {why}", frame);
        else
            Note("SOLO", "SOLO not needed: SoloOnly is false, the chain also runs in multiplayer");
        TakeEnded(frame);
    }

    /// <summary>
    /// "CHECK solo first read": the first full solo read after "CHECK solo ok", made in the
    /// hub at the first OnUpdate with a main player and no area change, with the hub info, so one start shows that the check reads.
    /// </summary>
    private void NoteSoloFirstRead()
    {
        if (_soloFirstReadNoted || !_soloOk || _solo is null || _mainPlayer == 0 || _inQuest || _busyReason is not null)
            return;
        _soloFirstReadNoted = true;
        var why = _solo.SoloWhy(_mainPlayer, out var rf);
        Note("CHECK", $"CHECK solo first read: {why ?? "ok"} (readFailure {(rf ? "yes" : "no")}) hub {(_solo.HubInfo.Length > 0 ? _solo.HubInfo : "n/a")}");
    }

    public void OnUnload()
    {
        try
        {
            try
            {
                _cfgGuard?.Dispose();   // saves the full config file (see ConfigGuard)
            }
            catch
            {
                // nothing
            }
            try
            {
                _modReady = 0;
                _shellHook?.Dispose();
                _gimmickHook?.Dispose();
            }
            catch (Exception e)
            {
                Note("EXCEPTION", $"EXCEPTION unload {e.GetType().Name}: {e.Message}");
            }
            try
            {
                if (_processExitHandler is not null)
                    AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
            }
            catch
            {
                // nothing
            }
            if (_logPath.Length > 0)
            {
                Note("LOAD", "LOAD unloaded");
                Flush();
            }
        }
        catch
        {
            // nothing may escape into the game
        }
        DrainSplLog();
    }

    // =====================================================================
    // quest callbacks (flags only; OnUpdate acts on them first, step 2)
    // =====================================================================

    public void OnQuestEnter(int questId) => QuestCb("enter", questId);
    public void OnQuestAccept(int questId) => QuestCb("accept", questId);
    public void OnQuestDepart(int questId) => QuestCb("depart", questId);
    public void OnQuestLeave(int questId) => QuestCb("leave", questId);
    public void OnQuestComplete(int questId) => QuestCb("complete", questId);
    public void OnQuestFail(int questId) => QuestCb("fail", questId);
    public void OnQuestCancel(int questId) => QuestCb("cancel", questId);
    public void OnQuestAbandon(int questId) => QuestCb("abandon", questId);
    public void OnQuestReturn(int questId) => QuestCb("return", questId);

    private void QuestCb(string what, int questId)
    {
        try
        {
            if (_state == ModState.NotEnabled)
                return;
            QuestCbQueue.Enqueue((what, questId));
            Note("QUEST", $"QUEST {what} {questId}");
        }
        catch
        {
            // flags only
        }
    }

    // =====================================================================
    // hooks (enqueue only; Original exactly once with unchanged arguments)
    // =====================================================================

    private static T WaitFor<T>(Func<T?> get) where T : class
    {
        var h = get();
        if (h is not null)
            return h;
        SpinWait.SpinUntil(() => get() is not null, 5000);
        return get()!;
    }

    private nint OnSpawnGimmick(nint a1, nint a2, nint a3, nint a4, nint s5, nint s6, nint s7, nint s8)
    {
        var t0 = Stopwatch.GetTimestamp();
        var hook = WaitFor(() => _gimmickHook);
        var frame = Interlocked.Read(ref _frameNo);
        var isBarrelCall = (int)a1 == BarrelCreateA1;
        // the own-call marker is consumed only by a barrel call (a1 = 0x41); a nested create of another kind on this
        // thread must not take it
        var own = 0;
        if (isBarrelCall)
        {
            own = _ownCallOnThread;
            if (own != 0)
                _ownCallOnThread = 0;
            else
            {
                Interlocked.Increment(ref _foreignCreateSeq);
                Interlocked.Exchange(ref _foreignCreateFrame, frame);
            }
        }
        var t1 = Stopwatch.GetTimestamp();
        nint ret;
        var counted = false;
        _hookDepth++;
        try
        {
            // the in-flight count goes up inside the try, so the finally always takes back exactly what was added
            if (isBarrelCall)
            {
                Interlocked.Increment(ref _gm017InFlight);
                counted = true;
            }
            ret = hook.Original(a1, a2, a3, a4, s5, s6, s7, s8);
        }
        finally
        {
            _hookDepth--;
            if (counted)
                Interlocked.Decrement(ref _gm017InFlight);
        }
        try
        {
            var t2 = Stopwatch.GetTimestamp();
            if (_modReady == 1 && ret != 0)
            {
                try
                {
                    var vtOk = IsReadable(ret, 8) && MemoryUtil.Read<nint>(ret) == _modBase + (nint)BarrelVtableRva;
                    if (isBarrelCall || vtOk)
                    {
                        if (own != 0)
                            _ownCallSeenOnThread = own;
                        if (Interlocked.Increment(ref _createQueued) <= MaxQueued)
                            CreateQueue.Enqueue(new CreateItem { Addr = ret, Frame = frame, Own = own, Tid = GetCurrentThreadId(), Ts = t2, VtOk = vtOk, A1 = a1, A2 = a2, A3 = a3 });
                        else
                        {
                            Interlocked.Decrement(ref _createQueued);
                            Interlocked.Exchange(ref _createDropped, 1);
                            QueueUntracked(frame, a1, a2, ret, vtOk, "the create queue was full (tracking is marked incomplete)");
                        }
                    }
                    else
                        QueueUntracked(frame, a1, a2, ret, false, $"a1 is not 0x{BarrelCreateA1:X} and the return is not a uGm017");
                }
                catch
                {
                    Interlocked.Exchange(ref _createDropped, 1);
                    QueueUntracked(frame, a1, a2, ret, null, "a hook error while reading the return's vtable");
                }
            }
            else if (_modReady == 1)
                QueueUntracked(frame, a1, a2, ret, null, "the call returned 0 (nothing created)");
            GimmickCost.Add(t1 - t0 + (Stopwatch.GetTimestamp() - t2));
        }
        catch
        {
            // nothing may escape into the game: the original was called once and its result is returned unchanged
        }
        return ret;
    }

    /// <summary>
    /// queue the values the gimmick-spawn hook already has for a call that does not become a queued create (the GIMMICK line,
    /// written by DrainCreates on the OnUpdate thread). No memory is read here. At most MaxGimmickLines + 1 are queued per start.
    /// </summary>
    private static void QueueUntracked(long frame, nint a1, nint a2, nint ret, bool? barrelVt, string reason)
    {
        try
        {
            if (Interlocked.Increment(ref _untrackedQueuedTotal) <= PluginRules.MaxGimmickLines + 1)
                UntrackedQueue.Enqueue(new UntrackedCall { Frame = frame, Tid = GetCurrentThreadId(), A1 = a1, A2 = a2, Ret = ret, BarrelVt = barrelVt, Reason = reason });
        }
        catch
        {
            // a log line only
        }
    }

    private nint OnShellCreate(nint shlp, nint parent1, nint parent2, nint shellParams, int index1, int index2, byte register)
    {
        var t0 = Stopwatch.GetTimestamp();
        var hook = WaitFor(() => _shellHook);
        var frame = Interlocked.Read(ref _frameNo);
        nint frameMark = 0;
        var outerFrame = _hookFrameOnThread;
        unsafe
        {
            _hookFrameOnThread = (nint)(&frameMark);
        }
        var t1 = Stopwatch.GetTimestamp();
        nint ret;
        _hookDepth++;
        try
        {
            ret = hook.Original(shlp, parent1, parent2, shellParams, index1, index2, register);
        }
        finally
        {
            _hookDepth--;
            _hookFrameOnThread = outerFrame;
        }
        try
        {
            var t2 = Stopwatch.GetTimestamp();
            if (_modReady == 1 && parent1 != 0)
            {
                try
                {
                    CheckBarrelBlast(shlp, parent1, ret, frame, t2);
                }
                catch
                {
                    Interlocked.Exchange(ref _blastDropped, 1);
                }
            }
            ShellCost.Add(t1 - t0 + (Stopwatch.GetTimestamp() - t2));
        }
        catch
        {
            // nothing may escape into the game: the original was called once and its result is returned unchanged
        }
        return ret;
    }

    /// <summary>a gm017_001 _00 shell = a blast event (cause scan only for root candidates and members); _01 = the owner read.</summary>
    private void CheckBarrelBlast(nint shlp, nint barrel, nint ret, long frame, long ts)
    {
        if (!IsReadable(barrel, 8) || MemoryUtil.Read<nint>(barrel) != _modBase + (nint)BarrelVtableRva)
            return;
        var path = ReadResourcePath(shlp);
        if (path.EndsWith(MegaBarrelVariant + "_01", StringComparison.OrdinalIgnoreCase))
        {
            var e1 = new Shell01Event { Barrel = barrel, Frame = frame };
            if (IsReadable(barrel + 0xC40, 8))
            {
                e1.Shell00 = MemoryUtil.Read<nint>(barrel + 0xC40);
                if (e1.Shell00 != 0 && IsReadable(e1.Shell00 + 0xB70, 8))
                {
                    e1.Owner = MemoryUtil.Read<nint>(e1.Shell00 + 0xB70);
                    e1.OwnerOk = true;
                }
            }
            if (Interlocked.Increment(ref _shell01Queued) <= MaxQueued)
                Shell01Queue.Enqueue(e1);
            else
            {
                Interlocked.Decrement(ref _shell01Queued);
                Interlocked.Exchange(ref _shell01Dropped, 1);
            }
            return;
        }
        if (!path.EndsWith(MegaBarrelVariant + "_00", StringComparison.OrdinalIgnoreCase))
            return;
        var e = new BlastEvent
        {
            Barrel = barrel, Frame = frame, Ts = ts, Tid = GetCurrentThreadId(), Epoch = Volatile.Read(ref _epochShared), QuestId = Volatile.Read(ref _questIdShared),
        };
        var member = MemberAddr.ContainsKey(barrel);
        if (member || (_scanRoots == 1 && TrackedAddr.ContainsKey(barrel)))
        {
            var s = ScanForCallers(_shell!.Target);
            e.Scan = s;
            var ticks = (long)(s.Us * Stopwatch.Frequency / 1e6);
            Interlocked.Increment(ref _scanCount);
            Interlocked.Add(ref _scanTicks, ticks);
            long m;
            while (ticks > (m = Interlocked.Read(ref _scanMaxTicks)) && Interlocked.CompareExchange(ref _scanMaxTicks, ticks, m) != m)
            {
            }
        }
        e.Vals = ReadVals(barrel);
        if (Interlocked.Increment(ref _blastQueued) <= MaxQueued)
            BlastQueue.Enqueue(e);
        else
        {
            Interlocked.Decrement(ref _blastQueued);
            Interlocked.Exchange(ref _blastDropped, 1);
        }
    }

    /// <summary>The barrel fields used by the gates, read in one block (no type lookups).</summary>
    private static BarrelVals ReadVals(nint b)
    {
        var v = new BarrelVals();
        if (!IsReadable(b, BarrelBlockBytes))
            return v;
        var blk = MemoryUtil.ReadBytes(b, BarrelBlockBytes);
        float F(int o) => BitConverter.ToSingle(blk, o);
        uint U(int o) => BitConverter.ToUInt32(blk, o);
        v.St = U(0xC);
        v.Pos = new Vector3(F(0x160), F(0x164), F(0x168));
        v.Quat = new Quaternion(F(0x170), F(0x174), F(0x178), F(0x17C));
        v.F5D8 = U(0x5D8);
        v.F878 = BitConverter.ToUInt64(blk, 0x878);
        var f888 = (nint)BitConverter.ToInt64(blk, 0x888);
        v.F8D8 = U(0x8D8);
        v.F928 = U(0x928);
        v.F92C = U(0x92C);
        v.FB98 = BitConverter.ToUInt64(blk, 0xB98);
        v.FBD4 = U(0xBD4);
        v.BE4 = U(0xBE4);
        v.BF0 = U(0xBF0);
        v.C08 = U(0xC08);
        v.C20 = U(0xC20);
        if (f888 != 0 && ((long)f888 & 7) == 0 && IsReadable(f888 + 0x60, 8))
            v.Health = MemoryUtil.Read<float>(f888 + 0x64);
        v.Ok = true;
        return v;
    }

    // =====================================================================
    // OnUpdate
    // =====================================================================

    private int _updateErrors;

    public void OnUpdate(float deltaTime)
    {
        try
        {
            UpdateCore();
        }
        catch (Exception e)
        {
            // nothing may escape into the game (StepFrame and the status step have their own handling, OnException)
            if (++_updateErrors <= MaxExceptions)
                Note("EXCEPTION", $"EXCEPTION OnUpdate {e.GetType().Name}: {e.Message}");
        }
        DrainSplLog();
    }

    private void UpdateCore()
    {
        if (_state == ModState.NotEnabled)
        {
            if (_config is not null)
                _config.ClearNow = false;   // a clear asked from the menu does nothing then
            return;
        }
        var t0 = Stopwatch.GetTimestamp();
        if (_updateTid == 0)
            _updateTid = GetCurrentThreadId();
        var frame = Interlocked.Increment(ref _frameNo);
        if (_broken || _state != ModState.Ready)
        {
            DropClearRequest(_broken ? "the mod stopped in this start" : $"the mod is not ready ({_state})");
            PublishStatus(t0);
            if (_flushNow == 1 || (Pending.Count > 0 && Ms(t0 - Interlocked.Read(ref _lastFlushTs)) >= FlushEveryMs))
                Flush();
            return;
        }
        try
        {
            StepFrame(frame, t0);
        }
        catch (Exception e)
        {
            OnException("StepFrame", e, frame);
        }
        var cost = Ms(Stopwatch.GetTimestamp() - t0);
        RecordFrame(t0, cost);
        try
        {
            PublishStatus(t0);
            Heartbeat(t0, frame);
        }
        catch (Exception e)
        {
            OnException("status", e, frame);
        }
        if (_flushNow == 1 || (Pending.Count > 0 && Ms(Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastFlushTs)) >= FlushEveryMs))
            Flush();
    }

    private void OnException(string where, Exception e, long frame)
    {
        Note("EXCEPTION", $"EXCEPTION {where} {e.GetType().Name}: {e.Message}");
        try
        {
            _chain.ChainOff(OffClass.ForStart, $"exception in {where} ({e.GetType().Name})", frame);
        }
        catch
        {
            // the chain could not be turned off, so the hooks go inert at once (as ModOff does; they stay installed)
            _broken = true;
            _modReady = 0;
            _scanRoots = 0;
            Note("MOD", $"MOD off for this start: the chain could not be turned off after an exception in {where} (hooks left installed, inert)");
        }
        // the RUN end line in its own try, so a failure there is only noted and never reported as "could not be turned off"
        try
        {
            TakeEnded(frame);
        }
        catch (Exception te)
        {
            Note("EXCEPTION", $"EXCEPTION RUN end line after an exception in {where} {te.GetType().Name}: {te.Message}");
        }
        if (++_exceptions >= MaxExceptions)
        {
            _broken = true;
            ModOff($"{MaxExceptions} exceptions", null);
        }
    }

    private void StepFrame(long frame, long now)
    {
        _updStart = now;
        // 1. fps sample
        if (_fpsWindowStart == 0)
            _fpsWindowStart = now;
        _fpsWindowFrames++;
        if (Ms(now - _fpsWindowStart) >= 1000)
        {
            _fps = _fpsWindowFrames * 1000.0 / Ms(now - _fpsWindowStart);
            _fpsWindowStart = now;
            _fpsWindowFrames = 0;
        }
        // 2. flags first, no reads
        StepQuestCallbacks(frame, now);
        // 3. pre-JIT in the hub
        if (!_prejitDone && !_inQuest)
            Prejit();
        if (_solo is not null && !_soloOk && _soloLoadState == "pending sPlayer")
        {
            if (frame % 60 == 0)
                CheckSPlayer(atLoad: false);
            // a pending cross-check does not stay pending for ever
            if (_soloLoadState == "pending sPlayer" && _mainPlayer != 0 &&
                PluginRules.SPlayerPendingTimedOut(++_sPlayerPendingFrames, questEntered: false))
                SPlayerPendingFailed($"still pending after {PluginRules.SPlayerPendingFrames} OnUpdates with a main player", frame);
        }
        // 4. area
        StepArea(frame, now);
        if (_state != ModState.Ready)
        {
            DropClearRequest($"the mod is not ready ({_state})");
            return;
        }
        // 4b. the Guiding Lands (no quest callbacks there): treated as a quest with id 0 (Plugin.Field.cs)
        StepField(frame, now);
        // 5. player
        RefreshPlayer(frame, now);
        NoteSoloFirstRead();
        // 6. quest state
        StepQuestState(frame, now);
        // 7. toggle
        StepToggle(frame, now);
        // 8. creates -> table
        DrainCreates(frame, now);
        ApplyFlightOff(frame);   // a flying barrel released since (DrainCreates, StepTracked) turns the chain off now
        var busy = _busyReason is not null;
        // 9. blasts and roots
        StepBlasts(frame, now, busy);
        // 9b. the speed-ups ChainLoop asked for at the near blasts read in step 9 (only the flights' own timing changes here;
        // the next write is still FlightStep's, with all its checks; Plugin.Create.cs). Off  (StreamRules.RetimeInFlight false):
        // ChainLoop asks nothing and this step is not run
        if (_chain.RetimeInFlight)
            StepRetimes(frame, now);
        // 10. hit judge (a quest callback that arrived during this OnUpdate makes it a frame without reads, like an
        // area-busy frame; the callback is acted on first at the next OnUpdate, step 2)
        StepHitJudge(frame, now, busy || !QuestCbQueue.IsEmpty);
        // 10b. homing (the monster positions step 10 read; ChainLoop moves the spot; no read, no write, no game call)
        if (!busy && QuestCbQueue.IsEmpty)
            StepHoming(now);
        // 11. run (no monster read after this; CallTimeProblem checks the callback queue, and DoCreate checks it once more after the
        // known-live set, right before the call: PluginRules.LastCallProblem). 
        // skipped while a quest callback waits, as steps 12-14 are (no reads); a due link ends with L2 and the callback is acted on at
        // the next OnUpdate, step 2
        if (!busy && QuestCbQueue.IsEmpty)
            StepRun(frame, now);
        else if (!busy)
            _chain.LinkSkippedForCallback(frame);
        _chain.Tick(frame, Stopwatch.GetTimestamp());
        TakeEnded(frame);
        PublishHookFlags();
        // 12-13. own barrels and release reads (skipped while a quest callback waits: the table may be about to be dropped)
        if (!busy && QuestCbQueue.IsEmpty)
        {
            StepOwnBarrels(frame, now);
            // 12b. flights of own barrels whose +1 setup check passed in an earlier frame (Plugin.Create.cs)
            StepFlights(frame, now);
            // 12b'. at most one re-throw of a standing member per frame (ChainLoop picks it; Plugin checks the barrel and
            // starts a new flight from where it stands; its writes are FlightStep's from the next frame, with all its checks)
            if (_chain.Stream && _windDown is null)
            {
                _chain.PlanRethrows(Stopwatch.GetTimestamp());
                StepRethrows(frame, now);
            }
            // 12c. the read-only watch of standing barrels and the ID table (Plugin.Volley.cs)
            StepWatch(frame, now);
            TakeEnded(frame);   // a watch surprise turns the chain off (its RUN line now)
            // 12e. a clear asked from the menu (Config.ClearNow) clears the own barrels that stand (Plugin.Clear.cs)
            StepClearKey(frame, now);
        }
        else
            StopAllFlights(busy ? $"area busy ({_busyReason})" : "a quest callback waits");   // no flight goes on over a skipped frame
        // 12d. the quest-state wind-down drops the pointers once no flight is out (after this frame's flight steps)
        StepWindDown(frame, now);
        if (!busy && QuestCbQueue.IsEmpty)
        {
            StepTracked(frame, now);
        }
        // 14. solo check once per second for the status line
        if (_chain.ToggleOn && _inQuest && !busy && QuestCbQueue.IsEmpty && now >= _nextSoloStatus)
        {
            _nextSoloStatus = now + Stopwatch.Frequency;
            _lastSoloWhy = SoloNow(out var rf, "status");
            _lastSoloRf = rf;
        }
    }

    private void PublishHookFlags()
    {
        _scanRoots = ModNotReady() is null && _chain.CanAct && !_chain.RunActive && !_chain.CreateCapReached ? 1 : 0;   // not when broken or inert; not after the create cap
    }

    /// <summary>a quest begins (the enter callback, or the Guiding Lands, which is treated as a quest with id 0).</summary>
    private void BeginQuest(string reason, int questId, long frame, long now)
    {
        NewEpochV1(reason, clear: true, frame, now);
        _inQuest = true;
        _questCompleted = false;
        _questId = questId;
        Volatile.Write(ref _questIdShared, questId);
        _questEnterTs = now;
        _qsHave = false;
        _qsOk = false;
        _createdThisQuest = false;
        _questIdleFrameMs.Clear();
        _trackIncomplete = null;
        // the singletons are looked up again for each quest (a pointer kept from the hub is not trusted),
        // and the solo line of the last quest is not shown in this one
        _questInst = 0;
        _questInstNextTry = 0;
        // the out-of-range quest state is logged once per quest (not only per start; no key read any more)
        _qsOutOfRangeNoted = false;
        _lastSoloWhy = null;
        _lastSoloRf = false;
        _chain.NewQuest();
        _hit.NewQuest();
        if (_solo is not null && !_soloOk && _soloLoadState == "pending sPlayer")
        {
            CheckSPlayer(atLoad: false);
            if (_soloLoadState == "pending sPlayer")
                SPlayerPendingFailed("still pending at the first quest enter", frame);
        }
    }

    /// <summary>a quest ends (a leave / fail / cancel / abandon / return callback, or leaving the Guiding Lands).</summary>
    private void EndQuest(string reason, long frame, long now)
    {
        // after a quest (or the Guiding Lands) ends, the Guiding Lands is not entered again before an area change (Plugin.Field.cs)
        _fieldWaitBusy = true;
        NewEpochV1(reason, clear: true, frame, now);
        _inQuest = false;
        _inField = false;
        _questEnterTs = 0;
        _qsOk = false;
    }

    // ---- step 2: quest callbacks ----
    private void StepQuestCallbacks(long frame, long now)
    {
        while (QuestCbQueue.TryDequeue(out var cb))
        {
            var reason = $"quest {cb.What} {cb.Id}";
            switch (cb.What)
            {
                case "enter":
                    _inField = false;   // a real quest is never the Guiding Lands
                    BeginQuest(reason, cb.Id, frame, now);
                    break;
                case "accept":
                case "depart":
                    // log only (the QUEST line); no epoch. The quest itself starts with "enter".
                    break;
                case "complete":
                    _questCompleted = true;
                    // the target is done (quest state 0x3 follows in 1-2 frames): no new launch or root, the flights
                    // already out finish, then the pointers are dropped (StepWindDown); not while the quest state was not 0x2 and ok
                    if (_qsOk)
                        BeginWindDown(reason, frame, now);
                    else
                        NewEpochV1(reason, clear: false, frame, now);
                    break;
                case "leave":
                case "fail":
                case "cancel":
                case "abandon":
                case "return":
                    EndQuest(reason, frame, now);
                    break;
                default:
                    NewEpochV1(reason, clear: false, frame, now);
                    break;
            }
        }
    }

    // the quest-state wind-down (null = none): why it began, and when
    private string? _windDown;
    private long _windDownTs;

    /// <summary>
    /// the target is done (quest state 0x2 -> 0x3, or the complete callback 1-2 frames before it). No new launch
    /// (the run ends now, as switching the chain off ends it) and no new root (QuestOk is false); the flights already out go on to
    /// their arrival and final upright write with the per-frame verification of StepFlights, as after switching off. StepWindDown drops the pointers
    /// (NewEpochV1) once no flight is out, at the latest WindDownMaxMs later; 0x4 (any other quest state), a quest callback, area busy
    /// or a player change drop them at once as before.
    /// </summary>
    private void BeginWindDown(string reason, long frame, long now)
    {
        _windDown = reason;
        _windDownTs = now;
        _chain.End($"{reason}: no new launches, the flights already out finish", dropAll: false, frame);
        TakeEnded(frame);
        var outNow = FlightsOut();
        Note("QUESTSTATE", $"QUESTSTATE wind-down: {reason}; no new launches or roots, {outNow} flight{(outNow == 1 ? "" : "s")} already out finish to their arrival " +
                           $"(verified every frame as before), then every pointer is dropped (at the latest {WindDownMaxMs:0} ms from now; another quest state, " +
                           $"a quest callback, area busy or a player change drop them at once)");
        if (outNow == 0)
            NewEpochV1($"{reason} (no flight out)", clear: false, frame, now);
    }

    /// <summary>ends the wind-down once no flight is out (or after WindDownMaxMs, setting verified tumbling barrels upright).</summary>
    private void StepWindDown(long frame, long now)
    {
        if (_windDown is not { } why)
            return;
        var outNow = FlightsOut();
        var ms = Ms(now - _windDownTs);
        if (outNow > 0 && ms <= WindDownMaxMs)
            return;
        NewEpochV1(outNow > 0 ? $"{why} (the wind-down bound of {WindDownMaxMs:0} ms passed with {outNow} flight{(outNow == 1 ? "" : "s")} still out)"
                              : $"{why} (the flights out finished, {ms:0} ms)", clear: false, frame, now, upright: outNow > 0);
    }

    // flights not stopped yet (flying, or made and not started)
    private int FlightsOut()
    {
        var n = 0;
        foreach (var t in _table)
            if (t.Flight is { Stopped: false })
                n++;
        return n;
    }

    /// <summary>The "stop and drop all pointers" actions: end the run, HitJudge reset with no reads, table to maybe-live or cleared.</summary>
    private void NewEpochV1(string reason, bool clear, long frame, long now, bool upright = false)
    {
        // a stop read from the quest state (on the OnUpdate thread, no area change) first sets each verified
        // tumbling barrel upright once (StopUpright: reads first, one quat write); everything else stops as before, with no write
        if (upright)
            StopAllFlightsUpright($"epoch: {reason}");
        _windDown = null;   // any epoch ends a wind-down
        StopAllFlights($"epoch: {reason}");   // before any pointer is dropped, no flight writes again
        IdTableRebase(reason);                // a new ID table baseline at the next read
        _chain.DropAll(reason, frame);
        TakeEnded(frame);
        _hit.Reset("epoch");
        _epoch++;
        Volatile.Write(ref _epochShared, _epoch);
        _barrelHold = reason;
        _readyFrames = 0;
        _readySinceTs = now;
        string tableText;
        if (clear)
        {
            tableText = $"{_table.Count} cleared";
            _table.Clear();
            _byAddr.Clear();
            TrackedAddr.Clear();
        }
        else
        {
            foreach (var t in _table)
            {
                if (t.State != TrackState.MaybeLive)
                {
                    t.State = TrackState.MaybeLive;
                    t.MaybeSinceEpoch = _epoch;
                }
            }
            tableText = $"{_table.Count} kept as maybe-live";
        }
        MemberAddr.Clear();
        PublishHookFlags();
        Note("EPOCH", $"EPOCH {_epoch}: {reason}, track table: {tableText}");
    }

    // ---- step 4: area ----
    private void StepArea(long frame, long now)
    {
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
        {
            if (_busyReason is null)
            {
                Note("AREA", $"AREA busy ({busy})");
                _busyReason = busy;
                NewEpochV1($"area busy ({busy})", clear: false, frame, now);
            }
            _busyReason = busy;
            _readyFrames = 0;
            _readySinceTs = now;
            _lastSoloWhy = null;   // the solo text of before the area change is not shown after it
            _lastSoloRf = false;
            return;
        }
        _busyReason = null;
        _readyFrames++;
        if (_barrelHold is not null && _readyFrames >= AreaReadyFrames && Ms(now - _readySinceTs) >= AreaReadySeconds * 1000)
        {
            _barrelHold = null;
            Note("AREA", $"AREA ready (epoch {_epoch})");
        }
    }

    private static string? AreaBusy()
    {
        var area = SingletonManager.GetSingleton("sMhArea");
        var a = area?.Instance ?? 0;
        if (a == 0 || !IsReadable(a + 0xD2E8, 0x50) || !IsReadable(a + 0x803C, 0x4C))
            return "area unreadable";
        if (MemoryUtil.Read<byte>(a + 0xD330) != 0) return "stage change requested";
        if (MemoryUtil.Read<byte>(a + 0xD2E8) != 0) return "areas rebuilding";
        if (MemoryUtil.Read<byte>(a + 0xD314) != 0) return "returning to title";
        if (MemoryUtil.Read<long>(a + 0x8040) != 0) return "area jump pending";
        if (MemoryUtil.Read<int>(a + 0xD334) != MemoryUtil.Read<int>(a + 0xD328)) return "stage just changed";
        var n = MemoryUtil.Read<int>(a + 0x803C);
        if (n < 1) return "no area";
        var last = MemoryUtil.Read<nint>(a + 0x8048 + (Math.Min(n, 8) - 1) * 8);
        if (last == 0 || ((long)last & 7) != 0 || !IsReadable(last + 0x38, 1)) return "area loading (no last area)";
        if (MemoryUtil.Read<byte>(last + 0x38) == 0) return "area loading (not ready)";
        return null;
    }

    // ---- step 5: player ----
    private void RefreshPlayer(long frame, long now)
    {
        nint p;
        try
        {
            p = Player.MainPlayer?.Instance ?? 0;
        }
        catch
        {
            p = 0;
        }
        if (p != _mainPlayer)
        {
            var old = _mainPlayer;
            _mainPlayer = p;
            var leftQuest = p == 0 && _inQuest;
            Note("PLAYER", $"PLAYER main player 0x{old:X} -> 0x{p:X}{(leftQuest ? " (no quest callback came: treated as leaving the quest)" : "")}");
            NewEpochV1("the player changed", clear: leftQuest, frame, now);
            if (leftQuest)
            {
                _inQuest = false;
                _inField = false;
                _fieldWaitBusy = true;
                _qsOk = false;
            }
        }
        _playerPos = p != 0 && _busyReason is null && IsReadable(p + CoordPositionOffset, 12) ? MemoryUtil.Read<Vector3>(p + CoordPositionOffset) : null;
        if (_playerPos is { } pp && !ChainRules.IsFinite(pp))
            _playerPos = null;
    }

    // ---- step 6: quest state ----
    private void StepQuestState(long frame, long now)
    {
        if (!_inQuest)
        {
            _qsOk = false;
            _questWhy = "not in a quest";
            return;
        }
        if (_inField)
        {
            // the Guiding Lands has no quest state: ok once it was entered QuestBaselineAfterS ago (area ready is QuestOk's own check)
            var fieldS = _questEnterTs != 0 ? Ms(now - _questEnterTs) / 1000 : 0;
            _qsOk = fieldS >= QuestBaselineAfterS;
            _questWhy = _qsOk ? "ok" : $"Guiding Lands entered {fieldS:0.0} s ago (need {QuestBaselineAfterS:0} s)";
            return;
        }
        if (_questInst == 0 && frame >= _questInstNextTry)
        {
            _questInstNextTry = frame + 600;
            _questInst = SingletonManager.GetSingleton(QuestSingleton)?.Instance ?? 0;
        }
        var q = _questInst;
        if (q == 0 || !IsReadable(q + QuestStateOffset, 4))
        {
            if (_qsOk || _windDown is not null)   // also ends a wind-down at once
                NewEpochV1("quest state not readable", clear: false, frame, now);
            _qsOk = false;
            _questWhy = "quest state not readable";
            return;
        }
        var v = MemoryUtil.Read<uint>(q + QuestStateOffset);
        if (v > QuestStateMax)
        {
            // a value far outside the states seen (0x0, 0x1, 0x2, 0x6) means the pointer is stale: look sQuest up again
            if (_qsOk || _windDown is not null)   // also ends a wind-down at once
                NewEpochV1($"quest state out of range (0x{v:X})", clear: false, frame, now);
            if (!_qsOutOfRangeNoted)
            {
                _qsOutOfRangeNoted = true;
                Note("QUESTSTATE", $"QUESTSTATE 0x{v:X} out of range (above 0x{QuestStateMax:X}): sQuest is looked up again; treated as not readable");
            }
            _questInst = 0;
            _questInstNextTry = frame + 60;
            _qsOk = false;
            _questWhy = "quest state not readable (out of range)";
            return;
        }
        if (!_qsHave || v != _qsValue)
        {
            Note("QUESTSTATE", $"QUESTSTATE 0x{v:X} ({(_qsHave ? $"was 0x{_qsValue:X}" : "first read")})");
            var wasOk = _qsOk;
            _qsHave = true;
            _qsValue = v;
            _qsSinceTs = now;
            // 0x2 -> 0x3 (the target is done) winds down (no new launch or root; the flights already out finish,
            // then the pointers are dropped, StepWindDown); any other change away from 0x2, or a change during the wind-down (0x4),
            // stops at once as before, setting verified tumbling barrels upright first
            if (wasOk && v == QuestStateTargetDone)
            {
                _qsOk = false;
                if (_windDown is null && !_questCompleted)   // the complete callback 1-2 frames before began it (or stopped at once)
                    BeginWindDown($"quest state left 0x2 (now 0x{v:X}: the target is done)", frame, now);
            }
            else if (wasOk && v != QuestStateRunning)
            {
                _qsOk = false;
                NewEpochV1($"quest state left 0x2 (now 0x{v:X})", clear: false, frame, now, upright: true);
            }
            else if (_windDown is { } wd)
                NewEpochV1($"quest state 0x{v:X} during the wind-down ({wd})", clear: false, frame, now, upright: true);
        }
        var sinceEnter = _questEnterTs != 0 ? Ms(now - _questEnterTs) / 1000 : 0;
        var stable = Ms(now - _qsSinceTs) / 1000;
        _qsOk = v == QuestStateRunning && sinceEnter >= QuestBaselineAfterS && stable >= QuestStableS;
        _questWhy = v != QuestStateRunning ? $"quest state 0x{v:X}, not 0x2"
            : sinceEnter < QuestBaselineAfterS ? $"quest entered {sinceEnter:0.0} s ago (need {QuestBaselineAfterS:0} s)"
            : stable < QuestStableS ? $"quest state stable {stable:0.0} s (need {QuestStableS:0} s)" : "ok";
    }

    /// <summary>QuestOk: in quest, not completed, quest state 0x2 and stable, area ready, no hold, no tracking problem, no pending callback.</summary>
    private bool QuestOk(out string why)
    {
        why = !_inQuest ? "not in a quest"
            : _questCompleted ? "the quest was completed"
            : !QuestCbQueue.IsEmpty ? "a quest callback is pending"
            : _busyReason is { } b ? $"area busy ({b})"
            : _barrelHold is { } h ? $"waiting for the area after: {h}"
            : _trackIncomplete is { } ti ? $"tracking incomplete ({ti})"
            : !_qsOk ? _questWhy
            : "ok";
        return why == "ok";
    }

    // ---- step 7: toggle ----
    // the on/off is the Enabled setting; no key is read. A change since the last OnUpdate is applied by ChainLoop.OnEnabled (one
    // TOGGLE line; a running run ends on OFF). With Enabled true the chain is switched on at the first frame after the load checks
    // passed (StepFrame runs only in state Ready).
    private void StepToggle(long frame, long now)
    {
        var ctx = $"quest {(_inQuest ? _questId.ToString() : "none")}";
        var r = _chain.OnEnabled(_config.Enabled, frame, ctx);
        if (r is ToggleResult.TurnedOn or ToggleResult.TurnedOff)
        {
            _statusToggleUntil = now + 5 * Stopwatch.Frequency;
            if (r == ToggleResult.TurnedOff)
            {
                _lastSoloWhy = null;   // no stale solo text after the chain is turned off
                _lastSoloRf = false;
            }
            if (r == ToggleResult.TurnedOn && (_state != ModState.Ready || _chain.Off != OffClass.None))
                Note("TOGGLE", $"TOGGLE on, but chain is off for this {(_chain.Off == OffClass.ForStart ? "start" : "quest")}: {_chain.OffReason}");
        }
        TakeEnded(frame);
        PublishHookFlags();
    }

    private bool IsForeground(out string text)
    {
        var h = GetForegroundWindow();
        if (h == 0)
        {
            text = "no foreground window";
            return false;
        }
        GetWindowThreadProcessId(h, out var pid);
        text = $"foreground pid {pid}, game pid {_processId}";
        return pid == (uint)_processId;
    }

    // ---- step 8: creates -> table ----
    private void DrainCreates(long frame, long now)
    {
        try
        {
            // the GIMMICK lines of hook calls that were not queued as creates (capped per start)
            while (UntrackedQueue.TryDequeue(out var u))
                NoteGimmick(PluginRules.UntrackedGimmickText(u.Frame, u.Tid, u.Tid != _updateTid, u.A1, u.A2, u.Ret, u.BarrelVt, u.Reason));
            if (Interlocked.Exchange(ref _createDropped, 0) != 0)
                TrackIncomplete("a create was not queued (queue full or a hook error)", frame);
            while (CreateQueue.TryDequeue(out var c))
            {
                Interlocked.Decrement(ref _createQueued);
                if (_byAddr.TryGetValue(c.Addr, out var old))
                {
                    if (old.Key.CreateFrame == c.Frame && c.Own != 0 && old.OwnNo == c.Own)
                        continue; // our own create, already recorded by DoCreate
                    Release(old, $"its address was returned by a later create (frame {c.Frame})", frame, now);
                }
                if (!c.VtOk)
                {
                    // a 0x41 call that did not return a uGm017: nothing to track (one GIMMICK line)
                    NoteGimmick(PluginRules.UntrackedGimmickText(c.Frame, c.Tid, c.Tid != _updateTid, c.A1, c.A2, c.Addr, false,
                        $"a 0x{BarrelCreateA1:X} call that did not return a uGm017 (nothing to track)"));
                    continue;
                }
                if (_table.Count >= TrackCapacity)
                {
                    TrackIncomplete($"the track table is full ({TrackCapacity})", frame);
                    NoteGimmick(PluginRules.UntrackedGimmickText(c.Frame, c.Tid, c.Tid != _updateTid, c.A1, c.A2, c.Addr, true, $"the track table is full ({TrackCapacity})"));
                    continue;
                }
                var e = new TrackEntry
                {
                    Key = new BarrelKey(c.Addr, c.Frame), OwnNo = c.Own, CreateTs = c.Ts,
                    ByMain = _mainPlayer == 0 ? null : c.A3 == _mainPlayer,
                    State = _busyReason is not null || _barrelHold is not null ? TrackState.MaybeLive : TrackState.Standing, MaybeSinceEpoch = _epoch,
                };
                if (c.Own != 0)
                    e.Label = $"own#{c.Own}";
                else
                    e.Label = $"game #{++_gameNo}";
                e.GameNo = c.Own == 0 ? _gameNo : 0;
                AddEntry(e);
                if (c.Own == 0)
                    Note("TRACK", $"TRACK {e.Label} 0x{c.Addr:X} created f={c.Frame} tid {c.Tid}{(c.Tid != _updateTid ? " (worker thread)" : "")} " +
                                  $"{(e.State == TrackState.MaybeLive ? "as maybe-live" : "standing")}, made for {(e.ByMain is null ? "unknown (no main player)" : e.ByMain.Value ? "the main player" : $"another hunter (a3 0x{c.A3:X})")}");
            }
        }
        catch (Exception e)
        {
            TrackIncomplete($"exception in DrainCreates ({e.GetType().Name})", frame);
        }
    }

    /// <summary>one GIMMICK line, capped at MaxGimmickLines per start, then one limit line.</summary>
    private void NoteGimmick(string text)
    {
        switch (_gimmickCap.Take())
        {
            case LineCap.Answer.Write:
                Note("GIMMICK", text);
                break;
            case LineCap.Answer.Limit:
                Note("GIMMICK", PluginRules.GimmickLimitText(PluginRules.MaxGimmickLines));
                break;
        }
    }

    private void AddEntry(TrackEntry e)
    {
        _table.Add(e);
        _byAddr[e.Key.Addr] = e;
        TrackedAddr[e.Key.Addr] = 1;
    }

    private void Release(TrackEntry e, string why, long frame, long now)
    {
        _table.Remove(e);
        if (_byAddr.TryGetValue(e.Key.Addr, out var cur) && ReferenceEquals(cur, e))
        {
            _byAddr.Remove(e.Key.Addr);
            TrackedAddr.TryRemove(e.Key.Addr, out _);
            MemberAddr.TryRemove(e.Key.Addr, out _);   // bounded in a run with no count cap (the barrel is gone)
        }
        if (++_releaseLines <= MaxReleaseLines)
        {
            var after = e.BlownFrame >= 0 ? $"at f+{frame - e.BlownFrame} ({Ms(now - e.BlownTs):0} ms) after its blast" : "without a blast seen";
            Note("RELEASE", $"RELEASE {e.Label} {e.Key} {after} ({why})" + (_releaseLines == MaxReleaseLines ? $"; limit of {MaxReleaseLines} RELEASE lines reached" : ""));
        }
        var wasFlying = e.Flight is { Flying: true, Stopped: false };
        if (e.Flight is { } fl)
            FlightReleased(e, fl, why, frame, now);   // arc probe (never turns the chain off here; see FlightReleased)
        VolleyReleased(e, why, frame, wasFlying);     // volley probe (never turns the chain off here either; Plugin.Volley.cs)
    }

    private void TrackIncomplete(string why, long frame)
    {
        if (_trackIncomplete is not null)
            return;
        _trackIncomplete = why;
        Note("TRACK", $"TRACK incomplete: {why}");
        _chain.ChainOff(OffClass.ForQuest, $"TRACK incomplete: {why}", frame);
        TakeEnded(frame);
    }

    // ---- step 9: blasts and roots ----
    private readonly Dictionary<(nint, long), Shell01Event> _owners = new();

    private void StepBlasts(long frame, long now, bool busy)
    {
        _owners.Clear();
        while (Shell01Queue.TryDequeue(out var s1))
        {
            Interlocked.Decrement(ref _shell01Queued);
            _owners[(s1.Barrel, s1.Frame)] = s1;
        }
        var lostOwners = Interlocked.Exchange(ref _shell01Dropped, 0) != 0;
        var lostBlasts = Interlocked.Exchange(ref _blastDropped, 0) != 0;
        if (lostBlasts || lostOwners)
            Note("BLAST", $"BLAST queue overflow or hook error ({(lostBlasts ? "blast" : "")}{(lostOwners ? " owner" : "")} events lost; those blasts are unknown)");
        var events = new List<BlastEvent>();
        while (BlastQueue.TryDequeue(out var e))
        {
            Interlocked.Decrement(ref _blastQueued);
            events.Add(e);
        }
        if (events.Count == 0)
            return;
        events.Sort((a, b) => a.Frame.CompareTo(b.Frame));
        var candidates = new List<BlastRead>();
        foreach (var e in events)
        {
            var tracked = _byAddr.TryGetValue(e.Barrel, out var entry);
            var b = ToBlastRead(e, tracked ? entry : null);
            if (tracked)
            {
                entry!.State = TrackState.Blown;
                entry.BlownFrame = e.Frame;
                entry.BlownTs = e.Ts;
                entry.Be4AtBlast = e.Vals.BE4;
                entry.SetupAtBlast = b.SetupAtBlastOk;
                // the +0 pre-setup rule for every tracked own barrel, whether or not its run is still active
                if (entry.OwnNo != 0)
                    entry.PreSetupText = ChainRules.PreSetupText(b, entry.PlanSpot, entry.CreateTs, entry.WritesEndTs, Stopwatch.Frequency);
                // the blast of a barrel with a flight stops it (before any flight write of this OnUpdate) and gets its ARRIVE line
                if (entry.Flight is { } fl)
                    FlightBlast(entry, fl, b, b.AllReadable, frame);
            }
            if (e.Scan is not null && _chain.RunActive)
            {
                _runScanCount++;
                _runScanUsSum += e.Scan.Us;
                _runScanUsMax = Math.Max(_runScanUsMax, e.Scan.Us);
            }
            string role;
            if (_chain.IsMember(b.Key))
            {
                var wasChild = _chain.State == RunState.WaitChild && b.Key == _chain.ChildKey;
                role = wasChild ? $"member {_chain.RunNo}.{_chain.Link + 1}" : $"member {_chain.RunNo} (not the child)";
                try
                {
                    if (_chain.OnMemberBlast(b, frame))
                        _hit.OpenBlast(_chain.RunNo, _chain.Stream ? _chain.StreamBlastNo + 1 : _chain.Link, b.Ts, b.Frame, _chain.Stream ? _chain.HomeSpot : _chain.Spot, null,   // the homing spot
                            _chain.Stream ? _chain.StreamBlastWho : null);   // a stream member blast is judged as blast (member blast no. + 1)
                }
                catch (Exception ex)
                {
                    OnException("OnMemberBlast", ex, frame);
                }
            }
            else if (_chain.ToggleOn)
            {
                role = "root-candidate";
                candidates.Add(b);
            }
            else
                role = tracked && entry!.OwnNo != 0 ? "tracked-own" : "foreign";
            var log = _chain.ToggleOn || _chain.RunActive || _hit.NeedsReads(now) || (tracked && entry!.OwnNo != 0);
            if (log)
                NoteBlast(e, b, role);
            if (!b.OnUpdateThread && role is "foreign" or "tracked-own")
                Note("BLAST", $"BLAST {b.Label} {role} off-thread (tid {e.Tid}), logged only");
        }
        TakeEnded(frame);
        ApplyFlightOff(frame);   // a pending flight surprise turns the chain off before any root is accepted (R1 refuses)
        if (candidates.Count > 0 && !busy)
        {
            try
            {
                var ok = QuestOk(out var qwhy);
                var ctx = new RootContext
                {
                    ModReady = ModNotReady() is null, QuestOk = ok, QuestWhy = qwhy, Epoch = _epoch, QuestId = _questId, Frame = frame, NowTs = Stopwatch.GetTimestamp(),
                    PlayerPos = _playerPos,
                    WindDown = _windDown is not null,   // no own leftover is a root during the quest-end wind-down
                };
                var r = _chain.OnRootCandidates(candidates, ctx, () =>
                {
                    var why = SoloNow(out var rf, "root");
                    return (why, rf);
                });
                if (r.Accepted)
                {
                    StartRunStats();
                    // a stream counts its member blasts only and stops after StreamRules.MissStreakStop misses in a row
                    // with pairs 2 x MissStreakStop member blasts (10 slots of two; StreamRules.MissStopFor)
                    // joined: the root's hunter slot (+0xC20) is not 0, a room someone else posted, where the health arrives late in batches
                    _hit.RunStarted(r.Run, _chain.Stream ? StreamRules.MissStopFor(_chain.Pairs) : 3, _chain.Stream ? 2 : 1, stream: _chain.Stream,
                        joined: r.Root!.C20 != 0);   // the stream band
                    _hit.OpenBlast(r.Run, 1, r.Root!.Ts, r.Root.Frame, r.Root.Pos, r.Overlap);
                    if (_chain.Stream)
                        StartRunBudget(r.Run);   // the per-run line budget of the per-link / per-member kinds
                    MemberAddr.Clear();
                    MemberAddr[r.Root.Key.Addr] = 1;
                    if (_byAddr.TryGetValue(r.Root.Key.Addr, out var re))
                    {
                        re.Run = r.Run;
                        re.Link = 0;
                    }
                }
            }
            catch (Exception ex)
            {
                OnException("OnRootCandidates", ex, frame);
            }
        }
        else if (candidates.Count > 0)
            _chain.RootRefusedBusy(candidates.Select(c => c.Label));   // counted against the per-quest ROOT line cap
        TakeEnded(frame);
        PublishHookFlags();
    }

    private BlastRead ToBlastRead(BlastEvent e, TrackEntry? entry)
    {
        var (cause, site, _) = CauseOf(e.Scan);
        var owner = OwnerKind.Unknown;
        if (_owners.TryGetValue((e.Barrel, e.Frame), out var o) && o.OwnerOk)
            owner = o.Owner != 0 && o.Owner == _mainPlayer ? OwnerKind.Main : OwnerKind.Other;
        var v = e.Vals;
        var setupOk = v.Ok && v.St == 8 && v.F878 != 0 && v.FB98 != 0 && (v.F928 & 6) == 6 && v.F8D8 == 0x41;
        return new BlastRead
        {
            Key = entry?.Key ?? new BarrelKey(e.Barrel, -1), Label = entry?.Label ?? $"untracked 0x{e.Barrel:X}", Tracked = entry is not null,
            IsOwn = entry is { OwnNo: > 0 }, ByMain = entry?.ByMain, Frame = e.Frame, Ts = e.Ts, OnUpdateThread = e.Tid == _updateTid, Epoch = e.Epoch, QuestId = e.QuestId,
            Cause = e.Scan is null ? BlastCause.Unknown : cause, SiteRva = site, Owner = owner, AllReadable = v.Ok && float.IsFinite(v.Health),
            Pos = v.Pos, Quat = v.Quat, BE4 = v.BE4, BF0 = v.BF0, C20 = v.C20, C08 = v.C08, F928 = v.F928, Health = v.Health, St = (int)v.St,
            SetupAtBlastOk = setupOk,
            OwnUnlanded = OwnUnlandedText(entry),
        };
    }

    /// <summary>
    /// for an own barrel, how its flight ended when it did not end by arriving (on the ground); null when it
    /// arrived or the barrel is not own. Read before FlightBlast marks the blast (pure bookkeeping, no game read).
    /// </summary>
    private static string? OwnUnlandedText(TrackEntry? entry) =>
        entry is not { OwnNo: > 0 } ? null
        : entry.RemovedByGame ? $"being removed by the game (92C bit 0x800{(entry.ClearedByKey ? ", set by a clear from the menu" : "")})"
        : entry.Flight is not { } f ? "never started (no flight)"
        : f.Stopped ? f.StopWhy == "arrived" ? null : $"stopped before it arrived ({f.StopWhy})"
        : f.Flying ? "was still flying"
        : "had not started";

    private void NoteBlast(BlastEvent e, BlastRead b, string role)
    {
        var (_, _, why) = CauseOf(e.Scan);
        var scanText = e.Scan is null ? "no-scan" : $"scan {e.Scan.Us:0} us{(why.Length > 0 ? $" ({why})" : "")}";
        var ownerText = b.Owner.ToString().ToLowerInvariant();
        Note("BLAST", $"BLAST {b.Key} {b.Label} {role} f={b.Frame} at=+{Ms(e.Ts - _lastUpdateTs):0.0} ms after OnUpdate f started, tid {e.Tid}" +
                      $"{(b.OnUpdateThread ? "" : " (off-thread)")} cause {(e.Scan is null ? "no-scan" : b.CauseText)} {scanText} owner {ownerText} " +
                      $"pos {V3(b.Pos)} BE4 0x{b.BE4:X} st {b.St} hp {b.Health:0.0}{(e.Vals.Ok ? "" : " (values unreadable)")}");
        // for a blast whose cause is not 0DC/19F/262 (0x12DB202 included), one CAUSE line with every level the cause scan
        // already collected (no new reads), capped at MaxCauseLines per start
        if (e.Scan is { } scan && PluginRules.NeedsCauseLevels(true, b.Cause))
        {
            switch (_causeCap.Take())
            {
                case LineCap.Answer.Write:
                    Note("CAUSE", PluginRules.CauseLevelsText(b.Label, b.Key.ToString(), b.Frame, b.CauseText, CauseLevels(scan), scan.Why, scan.End));
                    break;
                case LineCap.Answer.Limit:
                    Note("CAUSE", PluginRules.CauseLimitText(PluginRules.MaxCauseLines));
                    break;
            }
        }
    }

    // ---- step 10: hit judge ----
    private readonly List<MonsterSample> _samples = new();

    private void StepHitJudge(long frame, long now, bool busy)
    {
        if (!(_hit.NeedsReads(now) || _hit.CensusDue))
        {
            _hit.Idle(now);   // nothing open, so no stale watch entry survives into a later run
            return;
        }
        var t0 = Stopwatch.GetTimestamp();
        if (busy)
        {
            _homingSeen.Clear();   // nothing read on a busy frame; homing waits for fresh reads
            _hit.Step(frame, now, true, null, null, _questId);
        }
        else
        {
            _samples.Clear();
            var census = _hit.CensusDue;
            try
            {
                var all = Monster.GetAllMonsters();
                if (all is null)
                    throw new InvalidOperationException("the monster list is null");
                foreach (var m in all)
                {
                    var inst = m?.Instance ?? 0;
                    var s = new MonsterSample { Inst = inst };
                    if (inst != 0 && (census || _hit.IsWatched(inst)))
                    {
                        var tr = Stopwatch.GetTimestamp();
                        ReadMonster(s);
                        _hbMonsterReads++;
                        _hbMonsterReadUs += Us(Stopwatch.GetTimestamp() - tr);
                    }
                    _samples.Add(s);
                }
                NoteHomingSeen(now);   // the positions just read, for homing (no new read)
            }
            catch (Exception e)
            {
                // level 2
                _homingSeen.Clear();
                Note("EXCEPTION", $"EXCEPTION monster list {e.GetType().Name}: {e.Message}");
                _chain.ChainOff(OffClass.ForQuest, $"monster list could not be read ({e.GetType().Name})", frame);
                TakeEnded(frame);
                _hit.Reset("monster list error");
                return;
            }
            _hit.Step(frame, now, false, _samples, _playerPos, _questId);
            if (census)
            {
                var us = Us(Stopwatch.GetTimestamp() - t0);
                _hit.LastCensusUs = us;
                if (_chain.RunActive)
                {
                    _runCensusCount++;
                    _runCensusUsSum += us;
                }
            }
        }
        if (_hit.Overflow is { } of)
        {
            _chain.ChainOff(OffClass.ForQuest, of, frame);
            TakeEnded(frame);
            _hit.Reset("hit judge cap overflow");
        }
    }

    // ---- step 10b: homing ----
    // The live large monsters as the hit judge read them in step 10 (ReadMonster: the same validated reads, nothing else is read and
    // no game call is made): instance -> (position, the time it was read). An entry read again but no longer a candidate (health 0,
    // position not readable, ...) goes; one not read for StreamRules.HomingFreshMs is not used. Cleared on busy frames and errors.
    private readonly Dictionary<nint, (Vector3 Pos, long Ts)> _homingSeen = new();
    private readonly List<Vector3> _homingNow = new();

    private void NoteHomingSeen(long now)
    {
        var parked = HitJudge.ParkedStacks(_samples);
        foreach (var s in _samples)
        {
            if (s.Inst == 0 || !s.Read)
                continue;
            if (!parked.Contains(s.Inst) && StreamRules.HomingCandidate(s.Read, s.PosReadable, s.PosOk, s.Pos, s.HealthOk, s.Health, s.Em))
                _homingSeen[s.Inst] = (s.Pos, now);
            else
                _homingSeen.Remove(s.Inst);
        }
        if (_homingSeen.Count > 64)
            _homingSeen.Clear();   // a bound only (a quest has a handful of large monsters)
    }

    /// <summary>
    /// Step 10b: while a stream run is active, the fresh candidates go to ChainLoop.StepHoming, which moves the spot the
    /// members converge on (StreamRules.HomingStep). Pure bookkeeping: no read, no write, no game call.
    /// </summary>
    private void StepHoming(long now)
    {
        if (!_chain.Stream || !_chain.RunActive)
            return;
        _homingNow.Clear();
        foreach (var v in _homingSeen.Values)
            if (Ms(now - v.Ts) <= StreamRules.HomingFreshMs)
                _homingNow.Add(v.Pos);
        _chain.StepHoming(now, _homingNow);
    }

    private static void ReadMonster(MonsterSample s)
    {
        s.Read = true;
        var inst = s.Inst;
        if (((long)inst & 7) != 0)
            return;
        if (IsReadable(inst + CoordPositionOffset, 12))
        {
            s.PosReadable = true;   // readable; PosOk adds "finite"
            s.Pos = MemoryUtil.Read<Vector3>(inst + CoordPositionOffset);
            s.PosOk = ChainRules.IsFinite(s.Pos);
        }
        s.Em = IsReadable(inst + MonsterTypeOffset, 4) ? MemoryUtil.Read<int>(inst + MonsterTypeOffset) : -1;
        var hc = IsReadable(inst + MonsterHealthPtr, 8) ? MemoryUtil.Read<nint>(inst + MonsterHealthPtr) : 0;
        if (hc != 0 && ((long)hc & 7) == 0 && IsReadable(hc + MonsterMaxHealth, 8))
        {
            s.Max = MemoryUtil.Read<float>(hc + MonsterMaxHealth);
            s.Health = MemoryUtil.Read<float>(hc + MonsterHealth);
            s.HealthOk = float.IsFinite(s.Max) && float.IsFinite(s.Health);
        }
    }

    // ---- step 11: the link decision and the create ----
    private void StepRun(long frame, long now)
    {
        if (ApplyFlightOff(frame))   // the OFF of a pending flight surprise ends the run before any link
        {
            TakeEnded(frame);
            return;
        }
        if (_chain.State != RunState.LinkDue)
            return;
        try
        {
            var p = _chain.Parent!;
            var nowTs = Stopwatch.GetTimestamp();
            // the foreign-create sequence is read before the gate inputs, so a game create that runs while the inputs are
            // read is seen as "after the gates" by CallTimeProblem
            var seqAtGate = Interlocked.Read(ref _foreignCreateSeq);
            var x = BuildLinkInputs(frame, nowTs, p);
            var d = _chain.EvaluateLink(x);
            if (d.Go)
                DoCreate(d.Plan, d.Live, frame, seqAtGate);
            TakeEnded(frame);
        }
        catch (Exception e)
        {
            OnException("StepRun", e, frame);
        }
    }

    private LinkInputs BuildLinkInputs(long frame, long nowTs, BlastRead p)
    {
        var ok = QuestOk(out var qwhy);
        var vtBarrel = _modBase + (nint)BarrelVtableRva;
        // a waiting link is evaluated again at every OnUpdate, so the parent is re-checked every time: still tracked under the same
        // key (not released, address not reused) and its vtable still uGm017 (the age bound is ChainLoop's, so null here).
        // pre-deploy a parent-free stream link (S2..) does not read the parent at all (the game may have freed the
        // root by then): ParentVtOk = true, "not re-checked (stream)", ParentSetupOk false (L4 does not apply to it)
        var parentFree = _chain.Stream && _chain.Link >= 2;
        var pReadable = !parentFree && IsReadable(p.Key.Addr, 8);
        var pvt = pReadable ? MemoryUtil.Read<nint>(p.Key.Addr) : 0;
        TrackEntry? pEntry = null;
        var pSameKey = !parentFree && _byAddr.TryGetValue(p.Key.Addr, out pEntry) && pEntry.Key == p.Key;
        var pProblem = parentFree ? null : PluginRules.ParentRecheckProblem(null, pSameKey, pReadable, pvt == vtBarrel);
        var soloWhy = SoloNow(out var soloRf, "link");
        var x = new LinkInputs
        {
            Frame = frame, NowTs = nowTs, ModReady = ModNotReady() is null, QuestOk = ok, QuestWhy = qwhy, Epoch = _epoch, QuestId = _questId,
            ThreeMisses = _hit.ThreeMissesInRow(_chain.RunNo), StreamMissStop = _hit.StreakStop(_chain.RunNo), StreakText = _hit.StreakText(_chain.RunNo),
            ParentVtOk = pProblem is null,
            ParentVtText = parentFree ? "not re-checked (stream)"
                : pProblem is null ? "uGm017" : pvt != vtBarrel && pReadable ? $"now {CodeText(pvt)}" : $"not usable: {pProblem}",
            SoloWhy = soloWhy, SoloReadFailure = soloRf, PlayerPos = _playerPos,
            FreeEntries = TrackCapacity - _table.Count, CreateKnown = _gimmick?.Target != 0 && _gimmickHook is not null,
            AddUnitKnown = _addUnitMgrGlobal != 0 && _addUnitFlagGlobal != 0,
            InFlight = Volatile.Read(ref _gm017InFlight), ForeignCreateRecent = Interlocked.Read(ref _foreignCreateFrame) >= frame - 1,
            QueueEmpty = CreateQueue.IsEmpty, Fps = _fps, CensusUs = _hit.LastCensusUs,
            // L4: the parent's own +1 setup check passed (same key), for a child that blew after +1
            ParentSetupOk = pSameKey && pEntry!.SetupDone && pEntry.SetupOk,
        };
        x.Foreground = IsForeground(out var fgText);
        x.ForegroundText = fgText;
        CountLive(out x.OwnBlown, out x.OwnStanding, out x.Foreign, out x.Maybe);
        // the BE4 rule: a fresh +0xBE4 read of every Standing or MaybeLive entry (vtable check first; a non-uGm017 entry is released)
        foreach (var t in _table.ToList())
        {
            if (t.State == TrackState.Blown || t.Key == p.Key || t.RemovedByGame)   // a barrel the game is removing does not stand
                continue;
            var a = t.Key.Addr;
            if (!IsReadable(a, 8))
            {
                x.Be4Reads.Add((t.Label, null));
                continue;
            }
            if (MemoryUtil.Read<nint>(a) != vtBarrel)
            {
                Release(t, "its vtable is no longer uGm017 (BE4 read at a link)", frame, Stopwatch.GetTimestamp());
                continue;
            }
            x.Be4Reads.Add((t.Label, IsReadable(a + FieldBE4, 4) ? MemoryUtil.Read<uint>(a + FieldBE4) : null));
            // Standing game barrels near the spot count for the stand cap (a fresh +0x160 read; unreadable counts
            // as near); own barrels that are not members of the active run are the leftovers of earlier runs (named, not counted there)
            if (t.State == TrackState.Standing && t.OwnNo == 0)
            {
                Vector3? pos = IsReadable(a + CoordPositionOffset, 12) ? MemoryUtil.Read<Vector3>(a + CoordPositionOffset) : null;
                if (StreamRules.NearSpot(pos, _chain.Stream ? _chain.HomeSpot : _chain.Spot))   // the homing spot
                    x.GameStandingNear++;
            }
            else if (t.State == TrackState.Standing && t.OwnNo != 0 && !_chain.VolleyStanding.Contains(t.Key))
                x.OwnLeftovers++;
        }
        // counts again after the releases above
        CountLive(out x.OwnBlown, out x.OwnStanding, out x.Foreign, out x.Maybe);
        x.FreeEntries = TrackCapacity - _table.Count;
        return x;
    }

    /// <summary>L8: own blown-unreleased, own standing, foreign standing or blown-unreleased, maybe-live.</summary>
    private void CountLive(out int ownBlown, out int ownStanding, out int foreign, out int maybe)
    {
        ownBlown = ownStanding = foreign = maybe = 0;
        foreach (var t in _table)
        {
            if (t.State == TrackState.MaybeLive)
                maybe++;
            else if (t.OwnNo != 0)
            {
                if (t.State == TrackState.Blown)
                    ownBlown++;
                else
                    ownStanding++;
            }
            else
                foreign++;
        }
    }

    // ---- run end ----
    private void StartRunStats()
    {
        _runFrameMs.Clear();
        _runCostMs.Clear();
        _runScanCount = 0;
        _runScanUsSum = 0;
        _runScanUsMax = 0;
        _runCensusCount = 0;
        _runCensusUsSum = 0;
    }

    private void TakeEnded(long frame)
    {
        while (_chain.TryTakeEnded(out var e))
        {
            var (h, m, p) = _hit.Counts(e.No);
            var dur = e.LastBlastTs > e.StartTs ? Ms(e.LastBlastTs - e.StartTs) / 1000 : 0;
            var spacing = e.SpacingN > 0 ? $"{e.SpacingMin}/{(double)e.SpacingSum / e.SpacingN:0.0}" : "n/a";
            var gaps = e.BlastGapN > 0 ? $"{e.BlastGapMinMs:0.0}/{e.BlastGapSumMs / e.BlastGapN:0.0}" : "n/a";
            EndRunBudget(e.No);   // the LOG line of what the per-run budget held back, then the RUN line
            // "children by 0x12DB202 N" = this run's children set off by the site 0x12DB202 (allowed by L4 )
            Note("RUN", $"RUN {e.No} end: {e.Reason}, wait {e.WaitMs:0} ms, links {e.Links}, blasts {e.Blasts}, children by 0x12DB202 {e.Children202}, hits {h}, misses {m}, pending {p}, duration {dur:0.00} s, " +
                        $"peak live {e.PeakLive}, cap waits {e.CapWaitLinks}, stand-cap waits {e.StandWaitLinks}, blast gaps min/mean {gaps} ms, " +
                        $"spacing min/mean {spacing} frames, {(e.StreamSummary is { } ss ? $"{ss}, " : "")}{StreamVerdictText(e)}frame time during run {_runFrameMs.Text} ms " +
                        $"(non-run frames of this quest {_questIdleFrameMs.Text} ms), our cost mean/max {_runCostMs.Mean:0.00}/{_runCostMs.Max:0.00} ms, " +
                        $"scans {_runScanCount} mean/max {(_runScanCount > 0 ? _runScanUsSum / _runScanCount : 0):0}/{_runScanUsMax:0} us, " +
                        $"census {_runCensusCount} mean {(_runCensusCount > 0 ? _runCensusUsSum / _runCensusCount : 0):0} us{(e.DropAll ? " (drop-all stop: no tail)" : "")}");
            NoteWatchPeak(e.No);   // the most standing barrels at once in this run
            if (!e.DropAll)
                _hit.RunEnded(e.No, e.LastBlastTs);
            MemberAddr.Clear();
            _lastRunStopText = StopText(e);
            _lastRunStopTs = Stopwatch.GetTimestamp();
        }
    }

    // the member blasts' verdicts (hits, misses, pending at the run end, the longest miss streak) and why the launching
    // stopped, for the RUN line ("" outside the stream). Pending verdicts settle after the RUN line (their VERDICT lines say "after run end").
    private string StreamVerdictText(EndedRun e)
    {
        if (e.StreamStopWhy is not { } why)
            return "";
        var (h, m, u, p, longest, stop) = _hit.StreakStats(e.No);
        return $"member blasts judged: hits {h}, misses {m}, unseen {u}, pending {p}, longest miss streak {longest:0.##} (stop at {stop}), launching stopped: {why}, ";
    }

    // the text is PluginRules.StopStatusText (with the run's wait W); the "blasts too close together" text is gone with the L7 END
    private static string StopText(EndedRun e) => PluginRules.StopStatusText(e.No, e.Reason, e.Blasts, e.WaitMs);

    private void RecordFrame(long t0, double costMs)
    {
        if (_lastUpdateTs != 0)
        {
            var dt = Ms(t0 - _lastUpdateTs);
            if (_chain.RunActive)
            {
                _runFrameMs.Add(dt);
                _runCostMs.Add(costMs);
            }
            else if (_inQuest)
                _questIdleFrameMs.Add(dt);
            _hbFrameMs.Add(dt);
            _hbCostMs.Add(costMs);
        }
        _lastUpdateTs = t0;
    }

    // ---- solo ----
    // null = may go on. Without SoloOnly nothing is refused for not being solo and nothing is read (root, link, the last check before the
    // create, and the once-per-second status check).
    private string? SoloNow(out bool readFailure, string where)
    {
        readFailure = false;
        if (!_config.SoloOnly)
            return null;
        string? why;
        if (_solo is null || !_soloOk)
        {
            why = $"solo check not ready ({_soloLoadState})";
        }
        else
        {
            why = _solo.SoloWhy(_mainPlayer, out readFailure);
            if (_solo.HubInfo != _soloHubInfo)
            {
                _soloHubInfo = _solo.HubInfo;
                Note("SOLO", $"SOLO info: {_soloHubInfo}");
            }
        }
        var line = why is null ? "SOLO ok" : $"SOLO NOT solo: {why}";
        if (line != _soloLastLine || (why is not null && where != "status"))
        {
            _soloLastLine = line;
            Note("SOLO", $"{line} ({where})");
        }
        return why;
    }

    // ---- pre-JIT ----
    private void Prejit()
    {
        _prejitDone = true;
        var t0 = Stopwatch.GetTimestamp();
        int done = 0, failed = 0;
        foreach (var type in typeof(Plugin).Assembly.GetTypes())
        {
            if (type.ContainsGenericParameters)
                continue;
            foreach (var m in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() is null)
                    continue;
                try
                {
                    RuntimeHelpers.PrepareMethod(m.MethodHandle);
                    done++;
                }
                catch
                {
                    failed++;
                }
            }
        }
        Note("PREJIT", $"PREJIT {done} methods in {Ms(Stopwatch.GetTimestamp() - t0):0.0} ms ({failed} could not be prepared)");
    }

    // ---- step 15: status line and heartbeat ----
    private static string? _overlayLine;

    private void PublishStatus(long now)
    {
        var line = PluginRules.StatusText(new StatusInputs
        {
            Enabled = _state != ModState.NotEnabled,
            ModOff = _state == ModState.Off || _broken,
            SoloUnavailable = _chain.Off == OffClass.ForStart && (_chain.OffReason ?? "").StartsWith("solo check unavailable"),
            InQuest = _inQuest,
            ToggleRecent = now <= _statusToggleUntil,
            ToggleOn = _chain.ToggleOn,
            Off = _chain.Off,
            RunActive = _chain.RunActive,
            RunText = !_chain.RunActive ? ""
                : _chain.Stream        // the stream's own text
                    ? PluginRules.StreamStatusText(_chain.RunNo, _chain.VolleyMade, _chain.VolleyN, _chain.VolleyStanding.Count, _chain.State == RunState.Watching,
                                                   StreamRules.StandCapFor(_chain.Pairs))
                : _chain.VolleyProbe   // the volley's own text
                    ? PluginRules.VolleyStatusText(_chain.RunNo, _chain.VolleyMade, _chain.VolleyN, _chain.VolleyStanding.Count, _chain.State == RunState.Watching, _chain.RunWaitMs)
                    : PluginRules.RunStatusText(_chain.RunNo, _chain.BlastsThisRun, _hit.StreakText(_chain.RunNo), _chain.RunWaitMs),
            LastStopText = _lastRunStopText,
            LastStopRecent = _lastRunStopText is not null && Ms(now - _lastRunStopTs) <= 5000,
            QuestOk = !_inQuest || QuestOk(out _),
            SoloWhy = _lastSoloWhy,
            SoloReadFailure = _lastSoloRf,
            SoloReady = _soloOk,
            CreateCapReached = _chain.CreateCapReached,
        });
        Volatile.Write(ref _overlayLine, line);
    }

    public void OnImGuiFreeRender()
    {
        try
        {
            if (!_config.ShowStatus)
                return;
            var line = Volatile.Read(ref _overlayLine);
            if (string.IsNullOrEmpty(line))
                return;
            ImGui.SetNextWindowPos(new Vector2(10f, 10f));
            ImGui.SetNextWindowBgAlpha(0.6f);
            const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoInputs |
                                           ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoSavedSettings |
                                           ImGuiWindowFlags.NoMove;
            ImGui.Begin("##MultiplyingMegaBarrelsStatus", flags);
            try
            {
                ImGui.TextUnformatted(line);
            }
            finally
            {
                ImGui.End();
            }
        }
        catch
        {
            // a status line only
        }
    }

    private void Heartbeat(long now, long frame)
    {
        if (_nextHeartbeat == 0)
            _nextHeartbeat = now + 30 * Stopwatch.Frequency;
        if (now < _nextHeartbeat)
            return;
        _nextHeartbeat = now + (_inQuest ? 30 : 120) * Stopwatch.Frequency;
        CountLive(out var ob, out var os, out var fo, out var mb);
        var dropped = Interlocked.Read(ref _droppedTotal);
        var limited = KindCounts.Where(kv => kv.Value > MaxLinesPerKind).Sum(kv => (long)kv.Value - MaxLinesPerKind);
        Note("FRAME", $"FRAME heartbeat: frames {_hbFrameMs.Count}, fps {_fps:0}, frame time {_hbFrameMs.Text} ms, over 16.7 ms {_hbFrameMs.Over16}, over 33 ms {_hbFrameMs.Over33}, " +
                      $"our OnUpdate mean/max {_hbCostMs.Mean:0.00}/{_hbCostMs.Max:0.00} ms, hooks gimmick {GimmickCost.Text}, shell {ShellCost.Text}, " +
                      $"monster reads {_hbMonsterReads} mean {(_hbMonsterReads > 0 ? _hbMonsterReadUs / _hbMonsterReads : 0):0} us, " +
                      $"log lines dropped so far {dropped} (queue full) and {limited} (kind limits), " +
                      $"scans {Interlocked.Read(ref _scanCount)} mean/max {(Interlocked.Read(ref _scanCount) > 0 ? Us(Interlocked.Read(ref _scanTicks)) / Interlocked.Read(ref _scanCount) : 0):0}/" +
                      $"{Us(Interlocked.Read(ref _scanMaxTicks)):0} us, census last {_hit.LastCensusUs:0} us, log queue {Pending.Count}, " +
                      $"toggle {(_chain.ToggleOn ? "on" : "off")} (Enabled {(_config.Enabled ? "on" : "off")}, solo only {(_config.SoloOnly ? "on" : "off")}), chain off {_chain.OffReasonText ?? "no"}, tracked {_table.Count} (own blown {ob}, own standing {os}, " +
                      $"foreign {fo}, maybe-live {mb}), own creates this start {_dsOwnCreates}, in quest {(_inQuest ? _questId.ToString() : "no")}, epoch {_epoch}");
        _hbFrameMs.Clear();
        _hbCostMs.Clear();
        _hbMonsterReads = 0;
        _hbMonsterReadUs = 0;
    }
}
