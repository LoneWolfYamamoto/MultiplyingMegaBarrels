// Plugin.Scan.cs - Mutually Multiplying Mega Barrels: memory checks, load-time byte-pattern scans and the blast-cause scan.
//
//   IsReadable / IsWritable / IsExecutable, ReadSections, NoteGameModule, ScanOne, FindOne, CallTarget, FindAddUnitGlobals and the
//   AddUnit lock reads, the store-width checks, HookStartProblem, the solo-check scans (SoloCheck.cs holds the pure byte checks),
//   GameMem (IMem over IsReadable), and the cause scan (ScanForCallers, ScanStack, WalkUnwind, UnwindFrameSize, CallKind).
//   Nothing in this file calls game code. There is no type lookup through game code at all (no type-info call through the vtable,
//   no ClassOf).

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Memory;

namespace MultiplyingMegaBarrels;

public partial class Plugin
{
    // ---- byte patterns ----
    private const string GimmickSpawnPattern = "44 8B E2 8B E9 48 85 FF 74 30 33 F6 8B DE";
    private const int GimmickSpawnBack = 34;
    private const string ShellCreatePattern = "4D 8B F9 4D 8B E8 4C 8B F2 48 8B F9 48 85 C9";
    private const int ShellCreateBack = 29;
    private const long KnownGimmickCreateRva = 0x16EB8D0;
    private const int BarrelCreateA1 = 0x41;
    private const long BarrelVtableRva = 0x345BB00;
    private const int CallerScanBytes = 0x10000;
    private const int MaxUnwindLevels = 8;

    private const string AddUnitFlagPattern =
        "80 79 30 00 48 89 74 24 50 4C 89 74 24 58 75 09 80 3D ? ? ? ? 00 74 0A 48 83 C1 08 FF 15 ? ? ? ? 48 69 F5 F8 00 00 00 4C 8B F5";
    private const int AddUnitFlagDisp = 18;
    private const int AddUnitFlagNext = 23;
    private const int AddUnitFlagFromStart = 0x2E;
    private const string AddUnitMgrPattern =
        "8B 4F 20 E8 ? ? ? ? 4C 8B 4F 28 4D 8B C6 48 8B 0D ? ? ? ? 8B D0 40 88 74 24 20 E8";
    private const int AddUnitMgrDisp = 18;
    private const int AddUnitMgrNext = 22;
    private const int AddUnitMgrCall = 29;
    private const long AddUnitMgrRva = 0x51238C8;
    private const long AddUnitFlagRva = 0x51C4108;
    private const int AddUnitMgrByte = 0x30;

    private const string StorePattern =
        "F3 44 0F 11 83 60 01 00 00 48 8B CB F3 44 0F 11 8B 64 01 00 00 F3 0F 11 BB 68 01 00 00 C7 83 6C 01 00 00 00 00 00 00 " +
        "E8 ? ? ? ? 48 8B CE E8 ? ? ? ? 48 8B F8 48 85 C0 0F 84 ? ? ? ? F6 80 38 89 00 00 01 74 0A 81 8B 28 09 00 00 00 00 40 00 " +
        "48 8B 13 48 8B CB FF 52 20 8B 0D ? ? ? ? 39 48 34 75 ? BA 80 00 00 00 48 8B CF E8 ? ? ? ? 89 83 20 0C 00 00";
    private const int StoreQuatCall = 0x27;
    private const int StoreBe4Call = 0xCF;
    private const string QuatStorePattern =
        "8B 02 89 81 70 01 00 00 8B 42 04 89 81 74 01 00 00 8B 42 08 89 81 78 01 00 00 8B 42 0C 89 81 7C 01 00 00 C3";
    private const string Be4StorePattern =
        "8B C2 48 8D 15 ? ? ? ? 8B 04 82 89 81 E4 0B 00 00 C7 81 08 0C 00 00 02 00 00 00 C3";

    // ---- module and sections ----
    private static nint _modBase;
    private static nint _modEnd;
    private static Range _text;
    private static Range _rdata;
    private static Range _data;
    private static bool _sectionsOk;

    private readonly struct Range
    {
        public readonly nint Start;
        public readonly nint End;
        public Range(nint start, nint end) { Start = start; End = end; }
        public bool Contains(nint p) => p >= Start && p < End;
    }

    private sealed class PatternResult
    {
        public string Label = "";
        public int Hits;
        public nint Start;
        public nint Target;      // non-zero only when the function start was confirmed
        public string Why = "";
        public byte[]? StartBytes;   // the first 16 bytes at the start, read by the scan
        public string Summary => Hits != 1 ? $"{Hits} hits" : Target != 0 ? "1 hit, start OK" : $"1 hit, start NOT OK ({Why})";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll")]
    private static extern nuint VirtualQuery(nint address, out MemoryBasicInformation buffer, nuint length);

    [DllImport("kernel32.dll")]
    private static extern nint RtlLookupFunctionEntry(ulong controlPc, out ulong imageBase, nint historyTable);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    private static extern void GetCurrentThreadStackLimits(out nuint lowLimit, out nuint highLimit);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    private const ulong UserMin = 0x10000UL;
    private const ulong UserMax = 0x7FFFFFFEFFFFUL;

    /// <summary>True when size bytes from p are committed, readable memory (VirtualQuery only; no read cache ).</summary>
    private static bool IsReadable(nint p, int size)
    {
        if (size <= 0 || (ulong)p < UserMin || (ulong)p > UserMax - (ulong)size)
            return false;
        var start = p;
        var end = p + size;
        while (start < end)
        {
            if (VirtualQuery(start, out var mbi, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
                return false;
            const uint memCommit = 0x1000;
            const uint pageGuard = 0x100;
            const uint pageNoAccess = 0x01;
            if (mbi.State != memCommit || (mbi.Protect & pageGuard) != 0 || (mbi.Protect & 0xFF) == pageNoAccess || mbi.Protect == 0)
                return false;
            var regionEnd = mbi.BaseAddress + mbi.RegionSize;
            if (regionEnd <= start)
                return false;
            start = regionEnd;
        }
        return true;
    }

    /// <summary>size bytes from p are committed and writable (VirtualQuery only; the protection is never changed).</summary>
    private static bool IsWritable(nint p, int size, out string why)
    {
        why = "";
        if (size <= 0 || ((long)p & 3) != 0 || (ulong)p < UserMin || (ulong)p > UserMax - (ulong)size)
        {
            why = "outside user space or not 4-byte aligned";
            return false;
        }
        if (VirtualQuery(p, out var mbi, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
        {
            why = "VirtualQuery failed";
            return false;
        }
        const uint memCommit = 0x1000;
        const uint pageGuard = 0x100;
        var prot = mbi.Protect & 0xFF;
        var writable = prot is 0x04 or 0x08 or 0x40 or 0x80;
        if (mbi.State != memCommit || (mbi.Protect & pageGuard) != 0 || !writable || p + size > mbi.BaseAddress + mbi.RegionSize)
        {
            why = $"state 0x{mbi.State:X} protect 0x{mbi.Protect:X} region 0x{mbi.BaseAddress:X}+0x{mbi.RegionSize:X}";
            return false;
        }
        return true;
    }

    private static bool IsExecutable(nint p)
    {
        if (!_text.Contains(p) || !IsReadable(p, 1))
            return false;
        if (VirtualQuery(p, out var mbi, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
            return false;
        return (mbi.Protect & 0xF0) != 0;
    }

    private static bool InModule(nint p) => p >= _modBase && p < _modEnd;

    private static string CodeText(nint p) => InModule(p) ? $"+0x{(long)(p - _modBase):X}" : $"0x{p:X}";

    private static string Hex(byte[] bytes) => string.Join(" ", bytes.Select(x => x.ToString("X2")));

    /// <summary>Fail-safe reads for SoloCheck (IsReadable first, never a game call).</summary>
    private sealed class GameMem : IMem
    {
        public bool TryRead64(nint addr, out long value)
        {
            value = 0;
            if (!IsReadable(addr, 8))
                return false;
            value = MemoryUtil.Read<long>(addr);
            return true;
        }

        public bool TryRead32(nint addr, out int value)
        {
            value = 0;
            if (!IsReadable(addr, 4))
                return false;
            value = MemoryUtil.Read<int>(addr);
            return true;
        }

        public bool TryRead8(nint addr, out byte value)
        {
            value = 0;
            if (!IsReadable(addr, 1))
                return false;
            value = MemoryUtil.Read<byte>(addr);
            return true;
        }

        public byte[]? TryReadBlock(nint addr, int length) => length > 0 && IsReadable(addr, length) ? MemoryUtil.ReadBytes(addr, length) : null;
    }

    // =====================================================================
    // module, sections and pattern scans (load time)
    // =====================================================================

    private static void NoteGameModule()
    {
        using var proc = Process.GetCurrentProcess();
        var m = proc.MainModule;
        if (m is null)
        {
            Note("LOAD", "LOAD game main module not found");
            return;
        }
        _modBase = m.BaseAddress;
        _modEnd = m.BaseAddress + m.ModuleMemorySize;
        Note("LOAD", $"LOAD game {m.ModuleName} base=0x{_modBase:X} size=0x{m.ModuleMemorySize:X} file version={m.FileVersionInfo.FileVersion}");
    }

    private static void ReadSections()
    {
        if (_modBase == 0 || !IsReadable(_modBase, 0x1000))
        {
            Note("CHECK", "CHECK sections FAILED: module header not readable");
            return;
        }
        var lfanew = MemoryUtil.Read<int>(_modBase + 0x3C);
        if (lfanew <= 0 || lfanew > 0x800)
        {
            Note("CHECK", "CHECK sections FAILED: PE header not found");
            return;
        }
        var pe = _modBase + lfanew;
        if (MemoryUtil.Read<uint>(pe) != 0x00004550)
        {
            Note("CHECK", "CHECK sections FAILED: PE header not found");
            return;
        }
        var count = MemoryUtil.Read<ushort>(pe + 6);
        var optSize = MemoryUtil.Read<ushort>(pe + 20);
        var sec = pe + 24 + optSize;
        var parts = new List<string>();
        for (var i = 0; i < count && i < 32; i++, sec += 40)
        {
            if (!IsReadable(sec, 40))
                break;
            var nameBytes = MemoryUtil.ReadBytes(sec, 8);
            var len = Array.IndexOf(nameBytes, (byte)0);
            var secName = Encoding.ASCII.GetString(nameBytes, 0, len < 0 ? 8 : len);
            var vsize = MemoryUtil.Read<uint>(sec + 8);
            var va = MemoryUtil.Read<uint>(sec + 12);
            var range = new Range(_modBase + (nint)va, _modBase + (nint)va + (nint)vsize);
            parts.Add($"{secName} +0x{va:X} size 0x{vsize:X}");
            switch (secName)
            {
                case ".text": _text = range; break;
                case ".rdata": _rdata = range; break;
                case ".data": _data = range; break;
            }
        }
        _sectionsOk = _text.End > _text.Start && _rdata.End > _rdata.Start && _data.End > _data.Start;
        Note("CHECK", $"CHECK sections {(_sectionsOk ? "ok" : "FAILED")}: {string.Join(", ", parts)}");
    }

    /// <summary>Unique hit, back offset, in .text, 16-aligned, CC/C3 before, a real first byte, the .pdata begin equals the start, not chained.</summary>
    private static PatternResult ScanOne(string label, string pattern, int back)
    {
        var result = new PatternResult { Label = label };
        var hits = PatternScanner.Scan(pattern) ?? new List<nint>();
        result.Hits = hits.Count;
        if (hits.Count != 1 || back <= 0)
        {
            result.Why = $"{hits.Count} hits";
            return result;
        }
        var hit = hits[0];
        var target = hit - back;
        result.Start = target;
        if (!_text.Contains(target - 16) || !_text.Contains(target + 48) || !IsReadable(target - 16, 64))
        {
            result.Why = "outside .text";
            return result;
        }
        var bytes = MemoryUtil.ReadBytes(target - 16, 64);
        result.StartBytes = bytes[16..32];
        var before = bytes[15];
        var first = bytes[16];
        var aligned = ((long)target & 0xF) == 0;
        var beforeOk = before is 0xCC or 0xC3;
        var firstOk = first is not (0xCC or 0xC3 or 0x90);
        var pdataOk = false;
        var rf = RtlLookupFunctionEntry((ulong)hit, out var imageBase, 0);
        if (rf != 0 && (nint)(long)imageBase == _modBase && IsReadable(rf, 12))
        {
            var begin = MemoryUtil.Read<uint>(rf);
            var end = MemoryUtil.Read<uint>(rf + 4);
            var unwind = MemoryUtil.Read<uint>(rf + 8);
            var chained = false;
            var unwindPtr = _modBase + (nint)unwind;
            if (IsReadable(unwindPtr, 1))
                chained = ((MemoryUtil.Read<byte>(unwindPtr) >> 3) & 0x4) != 0;
            var hitRva = (long)(hit - _modBase);
            pdataOk = begin == (uint)(target - _modBase) && hitRva < end && !chained;
        }
        if (aligned && beforeOk && firstOk && pdataOk)
            result.Target = target;
        else
            result.Why = !pdataOk ? "function table" : !aligned ? "alignment" : !beforeOk ? "byte before" : "first byte";
        return result;
    }

    private static nint FindOne(string pattern, out int hits)
    {
        var list = PatternScanner.Scan(pattern) ?? new List<nint>();
        hits = list.Count;
        return list.Count == 1 && _text.Contains(list[0]) ? list[0] : 0;
    }

    private static nint CallTarget(nint at) =>
        IsReadable(at, 5) && MemoryUtil.Read<byte>(at) == 0xE8 ? at + 5 + MemoryUtil.Read<int>(at + 1) : 0;

    /// <summary>
    /// NEW: refuse to hook a function whose first bytes look like another plugin's detour or changed since
    /// the load scan read them. The byte rules are PluginRules.HookStartProblem; this only reads 16 bytes.
    /// </summary>
    private static string? HookStartProblem(nint fn, byte[]? atScan)
    {
        var now = fn != 0 && IsReadable(fn, 16) ? MemoryUtil.ReadBytes(fn, 16) : null;
        return PluginRules.HookStartProblem(now, atScan);
    }

    /// <summary>The first bytes at fn for the HOOK installed line (16 bytes, or "unreadable").</summary>
    private static string StartBytesText(nint fn) => fn != 0 && IsReadable(fn, 16) ? Hex(MemoryUtil.ReadBytes(fn, 16)) : "unreadable";

    // ---- AddUnit lock ----
    private static nint _addUnitFlagGlobal;
    private static nint _addUnitMgrGlobal;

    private static string? FindAddUnitGlobals()
    {
        var flagHits = PatternScanner.Scan(AddUnitFlagPattern) ?? new List<nint>();
        var mgrHits = PatternScanner.Scan(AddUnitMgrPattern) ?? new List<nint>();
        if (flagHits.Count != 1 || !IsReadable(flagHits[0], AddUnitFlagNext))
            return $"addunit-flag pattern: {flagHits.Count} hits";
        if (mgrHits.Count != 1 || !IsReadable(mgrHits[0], AddUnitMgrCall + 5))
            return $"addunit-mgr pattern: {mgrHits.Count} hits";
        var fh = flagHits[0];
        var flag = fh + AddUnitFlagNext + MemoryUtil.Read<int>(fh + AddUnitFlagDisp);
        var addUnit = fh - AddUnitFlagFromStart;
        var mh = mgrHits[0];
        var mgr = mh + AddUnitMgrNext + MemoryUtil.Read<int>(mh + AddUnitMgrDisp);
        var callAt = mh + AddUnitMgrCall;
        var callTarget = MemoryUtil.Read<byte>(callAt) == 0xE8 ? callAt + 5 + MemoryUtil.Read<int>(callAt + 1) : 0;
        Note("CHECK", $"CHECK addunit: flag +0x{(long)(flag - _modBase):X} (expected +0x{AddUnitFlagRva:X}), mgr +0x{(long)(mgr - _modBase):X} " +
                      $"(expected +0x{AddUnitMgrRva:X}), the mgr call goes to {CodeText(callTarget)}, AddUnit start from the flag pattern {CodeText(addUnit)}");
        if (!InModule(flag) || !InModule(mgr))
            return "an AddUnit global is outside the game module";
        if (callTarget != addUnit)
            return "the mgr pattern's call does not go to the AddUnit start of the flag pattern";
        _addUnitFlagGlobal = flag;
        _addUnitMgrGlobal = mgr;
        return null;
    }

    private static int ReadAddUnitFlag()
    {
        var f = _addUnitFlagGlobal;
        return f != 0 && IsReadable(f, 1) ? MemoryUtil.Read<byte>(f) : -1;
    }

    private static (int Byte, int Flag) ReadAddUnitLock()
    {
        var mb = -1;
        var g = _addUnitMgrGlobal;
        if (g != 0 && IsReadable(g, 8))
        {
            var mgr = MemoryUtil.Read<nint>(g);
            if (mgr != 0 && IsReadable(mgr + AddUnitMgrByte, 1))
                mb = MemoryUtil.Read<byte>(mgr + AddUnitMgrByte);
        }
        return (mb, ReadAddUnitFlag());
    }

    /// <summary>The write widths of the 12 fields, from the game's own store instructions.</summary>
    private static string? CheckStoreWidths()
    {
        var store = FindOne(StorePattern, out var storeHits);
        var quat = FindOne(QuatStorePattern, out var quatHits);
        var be4 = FindOne(Be4StorePattern, out var be4Hits);
        if (store == 0 || quat == 0 || be4 == 0)
            return $"the store patterns were not each found once in the code (store {storeHits}, quat {quatHits}, BE4/C08 {be4Hits} hits)";
        var quatCall = CallTarget(store + StoreQuatCall);
        var be4Call = CallTarget(store + StoreBe4Call);
        Note("CHECK", $"CHECK store widths: stores at +0x{(long)(store - _modBase):X} (4-byte movss/mov/or), its quat call goes to {CodeText(quatCall)} " +
                      $"(quat store found at {CodeText(quat)}), its BE4/C08 call goes to {CodeText(be4Call)} (store found at {CodeText(be4)})");
        if (quatCall != quat || be4Call != be4)
            return "the calls in the store block do not go to the quat and BE4/C08 stores found by pattern";
        return null;
    }

    // ---- solo check scans ----

    /// <summary>Finds the network global from the game's online check and confirms it with the member walk. Returns null and the global, or the failure.</summary>
    private static string? ScanSolo(out nint netGlobal)
    {
        netGlobal = 0;
        var onHits = PatternScanner.Scan(SoloCheck.OnlineCheckPattern) ?? new List<nint>();
        if (onHits.Count != 1 || !_text.Contains(onHits[0]))
            return $"online check pattern: {onHits.Count} hits";
        var on = onHits[0];
        var onBytes = IsReadable(on, SoloCheck.OnlineCheckLength) ? MemoryUtil.ReadBytes(on, SoloCheck.OnlineCheckLength) : null;
        if (SoloCheck.CheckOnlineBytes(onBytes, out var rel) is { } p1)
            return $"online check bytes: {p1}";
        var g1 = on + 0x1A + rel;
        var walkHits = PatternScanner.Scan(SoloCheck.MemberWalkPattern) ?? new List<nint>();
        if (walkHits.Count != 1 || !_text.Contains(walkHits[0]))
            return $"member walk pattern: {walkHits.Count} hits";
        var wk = walkHits[0];
        var wkBytes = IsReadable(wk, SoloCheck.MemberWalkLength) ? MemoryUtil.ReadBytes(wk, SoloCheck.MemberWalkLength) : null;
        if (SoloCheck.CheckMemberWalkBytes(wkBytes, out var relw) is { } p2)
            return $"member walk bytes: {p2}";
        var g2 = wk + 0x22 + relw;
        Note("CHECK", $"CHECK solo scan: online check at {CodeText(on)} reads the global {CodeText(g1)}, member walk at {CodeText(wk)} reads {CodeText(g2)}, " +
                      $"expected +0x{SoloCheck.ExpectedNetRva:X}");
        if (g1 != g2)
            return "the online check and the member walk read different globals";
        if ((long)(g1 - _modBase) != SoloCheck.ExpectedNetRva)
            return $"the network global {CodeText(g1)} is not the expected +0x{SoloCheck.ExpectedNetRva:X} (game build changed?)";
        if (!_data.Contains(g1) && !InModule(g1))
            return "the network global is outside the game module";
        netGlobal = g1;
        return null;
    }

    // =====================================================================
    // the blast-cause scan: stack walk of the shell-create hook, the L8 return site
    // =====================================================================

    private static readonly string[] RegNames =
        { "rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15" };

    private sealed class CallerScan
    {
        public string Why = "";
        public long DirectRva = -1;
        public int Nested;
        public bool Bounded;
        public double Us;
        public readonly List<(int Off, long Rva, long Fn, int Frame, bool Fp)> Levels = new();
        public string End = "";
    }

    [ThreadStatic] private static int _hookDepth;
    [ThreadStatic] private static nint _hookFrameOnThread;

    private static CallerScan ScanForCallers(nint hookedFn)
    {
        var t0 = Stopwatch.GetTimestamp();
        var s = new CallerScan();
        var depth = _hookDepth;
        s.Nested = depth;
        ScanStack(s, hookedFn, depth > 0 ? _hookFrameOnThread : 0);
        s.Us = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency;
        return s;
    }

    private static unsafe void ScanStack(CallerScan s, nint hookedFn, nint outerFrame)
    {
        ulong marker = 0;
        var sp = (nint)(&marker) & ~(nint)7;
        s.Bounded = outerFrame != 0;
        nuint lowU, highU;
        try
        {
            GetCurrentThreadStackLimits(out lowU, out highU);
        }
        catch (Exception e)
        {
            s.Why = $"stack limits not available ({e.GetType().Name})";
            return;
        }
        var low = (nint)lowU;
        var high = (nint)highU;
        if (high <= sp || sp < low)
        {
            s.Why = "the scan start is outside the stack limits";
            return;
        }
        var end = high - sp > CallerScanBytes ? sp + CallerScanBytes : high;
        for (var p = sp; p + 8 <= end; p += 8)
        {
            var q = *(nint*)p;
            if (!_text.Contains(q) || !_text.Contains(q - 8))
                continue;
            var kind = CallKind(q, hookedFn, out var direct);
            if (kind is null)
                continue;
            if (direct && outerFrame != 0 && p >= outerFrame)
                direct = false;
            if (direct)
            {
                s.DirectRva = (long)(q - _modBase);
                WalkUnwind(s, sp, high, p, q);
                return;
            }
        }
        s.Why = "no direct call to the hooked function found";
    }

    private static unsafe void WalkUnwind(CallerScan s, nint sp, nint high, nint slot, nint ret)
    {
        for (var level = 1; ; level++)
        {
            var frame = UnwindFrameSize(ret, out var fn, out var fp, out var why);
            s.Levels.Add(((int)(slot - sp), (long)(ret - _modBase), fn, frame, fp));
            if (frame < 0)
            {
                s.End = $"the frame size of L{level} is not known ({why})";
                return;
            }
            if (fp)
            {
                s.End = $"L{level} sets a frame pointer; the walk stops here";
                return;
            }
            if (level >= MaxUnwindLevels)
            {
                s.End = $"{MaxUnwindLevels} levels (the limit)";
                return;
            }
            var next = slot + 8 + frame;
            if (next <= slot || next + 8 > high)
            {
                s.End = $"the next slot sp+0x{(long)(next - sp):X} is outside the stack limits";
                return;
            }
            var q = *(nint*)next;
            if (!_text.Contains(q) || !_text.Contains(q - 8))
            {
                s.End = $"the next slot holds {CodeText(q)}, not an address in the game's code";
                return;
            }
            if (CallKind(q, 0, out _) is null)
            {
                s.End = $"the next slot holds +0x{(long)(q - _modBase):X}, not preceded by a call instruction";
                return;
            }
            slot = next;
            ret = q;
        }
    }

    private static int UnwindFrameSize(nint ret, out long fn, out bool fp, out string why)
    {
        fn = -1;
        fp = false;
        why = "";
        var rf = RtlLookupFunctionEntry((ulong)(ret - 1), out var imageBase, 0);
        if (rf == 0 || (nint)(long)imageBase != _modBase)
        {
            why = "no function-table entry in the game module";
            return -1;
        }
        if (!IsReadable(rf, 12))
        {
            why = "function-table entry not readable";
            return -1;
        }
        var begin = MemoryUtil.Read<uint>(rf);
        var unwind = MemoryUtil.Read<uint>(rf + 8);
        for (var hop = 0; (unwind & 1) != 0; hop++)
        {
            var ind = _modBase + (nint)(unwind & ~1u);
            if (hop >= 4 || !IsReadable(ind, 12))
            {
                why = "indirect function-table entry not readable";
                return -1;
            }
            begin = MemoryUtil.Read<uint>(ind);
            unwind = MemoryUtil.Read<uint>(ind + 8);
        }
        fn = begin;
        var prologOffset = (long)(ret - _modBase) - begin;
        var info = _modBase + (nint)unwind;
        var total = 0L;
        for (var level = 0; level < 32; level++)
        {
            if (!IsReadable(info, 4))
            {
                why = "unwind info not readable";
                return -1;
            }
            var head = MemoryUtil.Read<byte>(info);
            var version = head & 7;
            var flags = head >> 3;
            if (version is not (1 or 2))
            {
                why = $"unwind info version {version}";
                return -1;
            }
            var prologSize = MemoryUtil.Read<byte>(info + 1);
            int count = MemoryUtil.Read<byte>(info + 2);
            if (level == 0 && prologOffset < prologSize)
            {
                why = "the return address is inside the prolog";
                return -1;
            }
            var codesBytes = ((count + 1) & ~1) * 2;
            var chained = (flags & 4) != 0;
            var need = codesBytes + (chained ? 12 : 0);
            if (need > 0 && !IsReadable(info + 4, need))
            {
                why = "unwind codes not readable";
                return -1;
            }
            var infoBase = info;
            ushort Slot(int k) => MemoryUtil.Read<ushort>(infoBase + 4 + k * 2);
            for (var i = 0; i < count;)
            {
                var c = Slot(i);
                var op = (c >> 8) & 0xF;
                var opInfo = c >> 12;
                switch (op)
                {
                    case 0:
                        total += 8;
                        i += 1;
                        break;
                    case 1:
                        if (i + (opInfo == 0 ? 1 : 2) >= count)
                        {
                            why = "truncated UWOP_ALLOC_LARGE";
                            return -1;
                        }
                        total += opInfo == 0 ? Slot(i + 1) * 8L : Slot(i + 1) | ((long)Slot(i + 2) << 16);
                        i += opInfo == 0 ? 2 : 3;
                        break;
                    case 2:
                        total += opInfo * 8 + 8;
                        i += 1;
                        break;
                    case 3:
                        fp = true;
                        i += 1;
                        break;
                    case 4:
                    case 8:
                        i += 2;
                        break;
                    case 5:
                    case 9:
                        i += 3;
                        break;
                    case 6 when version == 2:
                        i += 2;
                        break;
                    case 10:
                        why = "UWOP_PUSH_MACHFRAME";
                        return -1;
                    default:
                        why = $"unknown unwind code {op}";
                        return -1;
                }
            }
            if (!chained)
            {
                if (total <= 0 || (total & 7) != 0 || total > 0x100000)
                {
                    why = $"odd frame size 0x{total:X}";
                    return -1;
                }
                return (int)total;
            }
            var next = info + 4 + codesBytes;
            fn = MemoryUtil.Read<uint>(next);
            info = _modBase + (nint)(MemoryUtil.Read<uint>(next + 8) & ~1u);
        }
        why = "unwind chain too long";
        return -1;
    }

    private static string? CallKind(nint q, nint hookedFn, out bool direct)
    {
        direct = false;
        if (!IsReadable(q - 8, 8))
            return null;
        var v = MemoryUtil.Read<ulong>(q - 8);
        byte B(int i) => (byte)(v >> (8 * i));
        var d32 = (int)(v >> 32);
        if (B(3) == 0xE8)
        {
            var target = q + d32;
            direct = target == hookedFn;
            return direct ? "direct" : "call rel32";
        }
        if (B(2) == 0xFF && B(3) == 0x15)
            return "call [rip]";
        if (B(1) == 0xFF && B(2) == 0x94 && B(3) == 0x24)
            return "call [rsp+d32]";
        if (B(1) == 0x41 && B(2) == 0xFF && B(3) is >= 0x90 and <= 0x97 and not 0x94)
            return $"call [{RegNames[8 + (B(3) & 7)]}+d32]";
        if (B(2) == 0xFF && B(3) is >= 0x90 and <= 0x97 and not 0x94)
            return $"call [{RegNames[B(3) & 7]}+d32]";
        if (B(4) == 0xFF && B(5) == 0x54 && B(6) == 0x24)
            return "call [rsp+d8]";
        if (B(4) == 0x41 && B(5) == 0xFF && B(6) is >= 0x50 and <= 0x57 and not 0x54)
            return $"call [{RegNames[8 + (B(6) & 7)]}+d8]";
        if (B(5) == 0xFF && B(6) is >= 0x50 and <= 0x57 and not 0x54)
            return $"call [{RegNames[B(6) & 7]}+d8]";
        if (B(5) == 0x41 && B(6) == 0xFF && B(7) is (>= 0x10 and <= 0x13) or 0x16 or 0x17)
            return $"call [{RegNames[8 + (B(7) & 7)]}]";
        if (B(6) == 0xFF && B(7) is (>= 0x10 and <= 0x13) or 0x16 or 0x17)
            return $"call [{RegNames[B(7) & 7]}]";
        if (B(5) == 0x41 && B(6) == 0xFF && B(7) is >= 0xD0 and <= 0xD7)
            return $"call {RegNames[8 + (B(7) & 7)]}";
        if (B(6) == 0xFF && B(7) is >= 0xD0 and <= 0xD7)
            return $"call {RegNames[B(7) & 7]}";
        return null;
    }

    /// <summary>The cause from the eighth unwind-verified return address. Unknown when there is no L8.</summary>
    private static (BlastCause Cause, long Site, string Note) CauseOf(CallerScan? scan)
    {
        if (scan is null)
            return (BlastCause.Unknown, -1, "no-scan");
        if (scan.Why.Length > 0)
            return (BlastCause.Unknown, -1, $"no scan result ({scan.Why})");
        if (scan.Levels.Count < 8)
            return (BlastCause.Unknown, -1, $"no L8 ({scan.Levels.Count} levels, {scan.End})");
        var rva = scan.Levels[7].Rva;
        return (ChainRules.CauseOfSite(rva), rva, "");
    }

    /// <summary>
    /// the levels the cause scan already collected (CallerScan.Levels), as plain values for PluginRules.CauseLevelsText. No memory
    /// is read here: InExe is address arithmetic against the module range found at load.
    /// </summary>
    private static List<CauseLevel> CauseLevels(CallerScan scan) =>
        scan.Levels.Select(l => new CauseLevel(l.Rva, l.Fn, l.Frame, l.Fp, InModule(_modBase + (nint)l.Rva))).ToList();

    private static string ReadResourcePath(nint resource)
    {
        if (!IsReadable(resource + 0xC, 80))
            return "unreadable";
        var bytes = MemoryUtil.ReadBytes(resource + 0xC, 80);
        var len = Array.IndexOf(bytes, (byte)0);
        return Encoding.ASCII.GetString(bytes, 0, len < 0 ? bytes.Length : len);
    }
}
