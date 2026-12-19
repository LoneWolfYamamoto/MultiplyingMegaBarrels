// SoloCheck.cs - Mutually Multiplying Mega Barrels: the read-only solo check (used only when the SoloOnly setting is on).
//
// WHAT THIS FILE IS
//   SoloWhy(): null when the hunter plays alone, else why not. Logic as in the author's published mods: the hunter slots, and
//   DoubleConfirmSkip (DCS, RetirePart.cs L463-L486: the quest session, session 1 = SPL SessionIndex.Quest). The hub lobby
//   session (+0x258) is read for information only and never refuses.
//   Any read failure means "not solo". This class never touches game memory itself: every read goes through the IMem given to
//   the constructor (Plugin.cs reads with IsReadable first). It never calls game code.
//   Also the pure checks of the load-time byte-pattern hits (the network global is decoded from the game's own online check).

namespace MultiplyingMegaBarrels;

/// <summary>Fail-safe reads (false / null when the address is not readable).</summary>
public interface IMem
{
    bool TryRead64(nint addr, out long value);
    bool TryRead32(nint addr, out int value);
    bool TryRead8(nint addr, out byte value);
    byte[]? TryReadBlock(nint addr, int length);
}

public sealed class SoloCheck
{
    // The game's own quest-session online check (DCS L131, exe+0x1B02720 in build 421810); the rel32 of mov r8,[rip+rel32] is wildcarded
    public const string OnlineCheckPattern =
        "81 FA 80 00 00 00 75 06 8B 91 BC 49 05 00 83 FA 02 73 60 4C 8B 05 ? ? ? ? 33 C0 49 8B 88 58 02 00 00 48 85 C9 75 04 8B C8 EB 04 " +
        "48 8B 49 10 4D 8B 80 60 02 00 00 4D 85 C0 74 04 49 8B 40 10 83 FA 01 75 0F 48 85 C0 74 29 0F B6 80 F0 BF 00 00 22 C2 C3";
    public const int OnlineCheckLength = 84;
    // The game's own walk over the session member slots (DCS L133, exe+0x1AFE0A0); the rel32 of mov rcx,[rip+rel32] is wildcarded
    public const string MemberWalkPattern =
        "48 83 EC 28 4C 63 CA 85 D2 78 6F 41 81 F8 80 00 00 00 75 07 44 8B 81 BC 49 05 00 48 8B 0D ? ? ? ? 41 8B C0 48 8B 84 C1 58 02 00 00 " +
        "4C 8B 50 10 41 81 F8 80 00 00 00 75 07 44 8B 81 BC 49 05 00 41 8B C0 48 8B 8C C1 58 02 00 00 48 63 91 80 03 00 00 48 85 D2 7E 22 " +
        "33 C0 49 8D 8A D0 66 00 00 80 39 00 74 05 49 3B C1 74 16 48 FF C0 48 81 C1 30 01 00 00 48 3B C2 7C E7";
    public const int MemberWalkLength = 122;
    public const long ExpectedNetRva = 0x51C46B8;     // only compared and logged
    public const long SPlayerRva = 0x500ECA0;         // sPlayer = [exe+0x500ECA0], cross-checked with SingletonManager

    // offsets
    public const int NetHubSession = 0x258, NetQuestSession = 0x260, SessData = 0x10, SessSlots = 0x380;
    public const int DataOnline = 0xBFF0, DataMembers = 0x66D0, MemberSize = 0x130;
    public const int HunterSlots = 24, HunterSlotBase = 0x58, HunterSlotSize = 0x740, UnitState = 0xC;

    private readonly IMem _mem;
    public nint NetGlobal { get; }
    public nint SPlayerGlobal { get; }
    public string HubInfo { get; private set; } = "";

    public SoloCheck(IMem mem, nint netGlobal, nint sPlayerGlobal)
    {
        _mem = mem;
        NetGlobal = netGlobal;
        SPlayerGlobal = sPlayerGlobal;
    }

    /// <summary>
    /// Checks the 84 bytes of the online-check hit: the fixed bytes and the displacements 0x258, 0x10, 0x260 and 0xBFF0 at their places.
    /// Returns null when fine, and the rel32 of mov r8,[rip+rel32] (the global = hit + 0x1A + rel32).
    /// </summary>
    public static string? CheckOnlineBytes(byte[]? b, out int rel32)
    {
        rel32 = 0;
        if (b is null || b.Length < OnlineCheckLength)
            return "online check bytes not readable";
        if (b[0x13] != 0x4C || b[0x14] != 0x8B || b[0x15] != 0x05)
            return "no mov r8,[rip+rel32] at +0x13";
        rel32 = BitConverter.ToInt32(b, 0x16);
        if (b[28] != 0x49 || b[29] != 0x8B || b[30] != 0x88 || BitConverter.ToInt32(b, 31) != NetHubSession)
            return "displacement 0x258 not found at +0x1F";
        if (b[44] != 0x48 || b[45] != 0x8B || b[46] != 0x49 || b[47] != SessData)
            return "displacement 0x10 not found at +0x2F";
        if (b[48] != 0x4D || b[49] != 0x8B || b[50] != 0x80 || BitConverter.ToInt32(b, 51) != NetQuestSession)
            return "displacement 0x260 not found at +0x33";
        if (b[74] != 0x0F || b[75] != 0xB6 || b[76] != 0x80 || BitConverter.ToInt32(b, 77) != DataOnline)
            return "displacement 0xBFF0 not found at +0x4D";
        return null;
    }

    /// <summary>Checks the member-walk hit: displacements 0x380, 0x66D0 and 0x130. Returns the rel32 of mov rcx,[rip+rel32] (global = hit + 0x22 + rel32).</summary>
    public static string? CheckMemberWalkBytes(byte[]? b, out int rel32)
    {
        rel32 = 0;
        if (b is null || b.Length < MemberWalkLength)
            return "member walk bytes not readable";
        if (b[27] != 0x48 || b[28] != 0x8B || b[29] != 0x0D)
            return "no mov rcx,[rip+rel32] at +0x1B";
        rel32 = BitConverter.ToInt32(b, 30);
        if (b[76] != 0x48 || b[77] != 0x63 || b[78] != 0x91 || BitConverter.ToInt32(b, 79) != SessSlots)
            return "displacement 0x380 not found at +0x4F";
        if (b[90] != 0x49 || b[91] != 0x8D || b[92] != 0x8A || BitConverter.ToInt32(b, 93) != DataMembers)
            return "displacement 0x66D0 not found at +0x5D";
        if (b[110] != 0x48 || b[111] != 0x81 || b[112] != 0xC1 || BitConverter.ToInt32(b, 113) != MemberSize)
            return "displacement 0x130 not found at +0x71";
        return null;
    }

    /// <summary>
    /// Null when solo. readFailure is true when a field could not be read (the answer is then "not solo" as well).
    /// Reads: 24 hunter slot pointers (+ their state bytes), the quest session chain and one block of the member slots.
    /// </summary>
    public string? SoloWhy(nint mainPlayer, out bool readFailure)
    {
        readFailure = true;
        // hunter slots
        if (!_mem.TryRead64(SPlayerGlobal, out var sp))
            return "solo check: sPlayer pointer not readable";
        if (sp == 0)
            return "solo check: sPlayer is 0";
        if (mainPlayer == 0)
        {
            readFailure = false;
            return "no main player";
        }
        for (var i = 0; i < HunterSlots; i++)
        {
            if (!_mem.TryRead64((nint)(sp + HunterSlotBase + (long)i * HunterSlotSize), out var p))
                return $"solo check: hunter slot {i} not readable";
            if (p == 0 || p == mainPlayer)
                continue;
            if (!_mem.TryRead8((nint)(p + UnitState), out var st))
                return $"solo check: hunter slot {i} state not readable";
            if ((st & 0xE) != 0)
            {
                readFailure = false;
                return "another hunter in the stage";
            }
        }
        // the network object
        if (!_mem.TryRead64(NetGlobal, out var net) || net == 0)
            return "solo check: network object not readable";
        HubInfo = HubText(net);
        // quest session (DCS L463-L486)
        if (!_mem.TryRead64((nint)(net + NetQuestSession), out var s))
            return "solo check: quest session pointer not readable";
        readFailure = false;
        if (s == 0)
            return null; // no quest session
        readFailure = true;
        if (!_mem.TryRead64((nint)(s + SessData), out var d))
            return "solo check: quest session data not readable";
        readFailure = false;
        if (d == 0)
            return null; // not online
        readFailure = true;
        if (!_mem.TryRead8((nint)(d + DataOnline), out var on))
            return "solo check: online flag not readable";
        readFailure = false;
        if ((on & 1) == 0)
            return null; // not online
        readFailure = true;
        if (!_mem.TryRead32((nint)(s + SessSlots), out var slots))
            return "solo check: member slots not readable";
        if (slots < 1 || slots > 16)
            return $"solo check: member slots {slots} unexpected";
        var block = _mem.TryReadBlock((nint)(d + DataMembers), slots * MemberSize);
        if (block is null || block.Length < slots * MemberSize)
            return "solo check: member slots block not readable";
        readFailure = false;
        var used = 0;
        for (var i = 0; i < slots; i++)
            if (block[i * MemberSize] != 0)
                used++;
        return used > 1 ? $"{used} members in the quest session" : null;
    }

    // +0x258 (the hub lobby): information only
    private string HubText(long net)
    {
        if (!_mem.TryRead64((nint)(net + NetHubSession), out var s0))
            return "hub session not readable";
        if (s0 == 0)
            return "no hub session";
        if (!_mem.TryRead64((nint)(s0 + SessData), out var d0))
            return "hub session data not readable";
        if (d0 == 0)
            return "hub session offline";
        if (!_mem.TryRead8((nint)(d0 + DataOnline), out var on))
            return "hub session online flag not readable";
        if ((on & 1) == 0)
            return "hub session offline";
        if (!_mem.TryRead32((nint)(s0 + SessSlots), out var slots) || slots < 1 || slots > 16)
            return "hub session online, slots unknown";
        var block = _mem.TryReadBlock((nint)(d0 + DataMembers), slots * MemberSize);
        if (block is null)
            return "hub session online, members not readable";
        var used = 0;
        for (var i = 0; i < slots; i++)
            if (block[i * MemberSize] != 0)
                used++;
        return $"hub session online, {used} members";
    }
}
