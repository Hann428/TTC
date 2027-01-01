// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using CheatL.Core;
using static CheatL.GodotProbe.BoundedReader;

namespace CheatL.GodotProbe.Unity;

// External read-only locator for UnityEngine.TimeManager::m_TimeScale inside UnityPlayer.dll
// via registered icall table ("UnityEngine.Time::get_timeScale" / "set_timeScale"). No calls or injection.
internal static class UnityTimeScaleDiscovery
{
    const int MaxSections = 64;
    const int MaxRdataScanBytes = 16 * 1048576;
    const int MaxDataTableScanBytes = 12 * 1048576;
    const int MaxTableWalkEntries = 16_384;
    const int MethodReadBytes = 192;
    const float MaxSaneScale = 100000f;

    static readonly byte[] GetTimeScaleAscii = Encoding.ASCII.GetBytes("UnityEngine.Time::get_timeScale\0");
    static readonly byte[] SetTimeScaleAscii = Encoding.ASCII.GetBytes("UnityEngine.Time::set_timeScale\0");
    static readonly byte[] UnityPrefixAscii = Encoding.ASCII.GetBytes("Unity");

    internal sealed record PeSection(string Name, ulong Address, uint Size, uint Characteristics)
    {
        public bool Contains(ulong va, int length = 1) => va >= Address && length > 0 && Size >= (uint)length
            && va - Address <= (ulong)Size - (ulong)length;
    }

    internal sealed record Result(ulong ModuleAddress, uint ModuleSize, ulong SlotAddress, int FieldOffset,
        ulong GetterAddress, ulong SetterAddress, byte[] CodeGuardBytes);

    internal static Result? Discover(BoundedReader reader, ModuleInfo unityPlayer)
    {
        if (!Pointer(unityPlayer.Address) || unityPlayer.Length < 0x1000)
            return null;

        var sections = ReadPeSections(reader, unityPlayer.Address, (ulong)unityPlayer.Length);
        if (sections == null || sections.Count == 0)
            return null;

        var textSections = sections.Where(s => (s.Characteristics & 0x20000000) != 0 && s.Size > 0).ToArray();
        var dataSections = sections.Where(s => (s.Characteristics & 0x80000000) != 0 && (s.Characteristics & 0x20000000) == 0 && s.Size > 0).ToArray();
        var rdataSections = sections.Where(s =>
            (s.Characteristics & 0x40000000) != 0
            && (s.Characteristics & 0x20000000) == 0
            && (s.Characteristics & 0x80000000) == 0
            && s.Name is ".rdata" or "_RDATA" or ".rodata")
            .ToArray();
        if (textSections.Length == 0 || dataSections.Length == 0 || rdataSections.Length == 0)
            return null;

        // Read bounded chunks across read-only sections once so string & pointer lookups hit cached memory.
        var rdataBuffers = new List<(PeSection Section, byte[] Bytes)>();
        long scanned = 0;
        foreach (var sec in rdataSections)
        {
            if (scanned >= MaxRdataScanBytes) break;
            int toRead = (int)Math.Min((long)sec.Size, MaxRdataScanBytes - scanned);
            var buf = ReadChunked(reader, sec.Address, toRead);
            if (buf == null) continue;
            rdataBuffers.Add((sec, buf));
            scanned += toRead;
        }
        if (rdataBuffers.Count == 0)
            return null;

        ulong getStrVa = FindAsciiString(rdataBuffers, GetTimeScaleAscii);
        ulong setStrVa = FindAsciiString(rdataBuffers, SetTimeScaleAscii);
        if (getStrVa == 0 || setStrVa == 0)
            return null;

        var match = LocateIcallPair(reader, rdataBuffers, rdataSections, textSections, getStrVa, setStrVa)
            ?? LocateIcallPairInText(reader, textSections, getStrVa, setStrVa)
            ?? LocateIcallPairInSections(reader, dataSections, rdataSections, textSections, getStrVa, setStrVa);
        if (match == null)
            return null;

        var (fnGet, fnSet) = match.Value;
        var getCode = reader.Raw(fnGet, MethodReadBytes);
        var setCode = reader.Raw(fnSet, MethodReadBytes);
        if (getCode == null || setCode == null)
            return null;

        if (!DecodeTimeScaleGetter(reader, textSections, fnGet, getCode, out ulong slotAddr, out int fieldOffset))
            return null;
        if (!dataSections.Any(s => s.Contains(slotAddr, 8)))
            return null;
        if (!ConfirmTimeManagerReference(reader, textSections, fnSet, setCode, slotAddr))
            return null;

        return new Result(unityPlayer.Address, (uint)unityPlayer.Length, slotAddr, fieldOffset,
            fnGet, fnSet, getCode[..16]);
    }

    internal static Godot4TrialTarget? ReadCurrent(BoundedReader reader, ModuleInfo unityPlayer, Result resolved,
        string identity, bool canEdit)
    {
        if (resolved.ModuleAddress != unityPlayer.Address || resolved.ModuleSize != (uint)unityPlayer.Length)
            return null;
        var currentCode = reader.Raw(resolved.GetterAddress, resolved.CodeGuardBytes.Length);
        if (currentCode == null || !currentCode.AsSpan().SequenceEqual(resolved.CodeGuardBytes))
            return null;

        var slotBytes = reader.Raw(resolved.SlotAddress, 8);
        if (slotBytes == null)
            return null;
        ulong managerAddr = U64(slotBytes);
        if (!Pointer(managerAddr))
            return null;

        ulong fieldAddr = managerAddr + (uint)resolved.FieldOffset;
        var scaleBytes = reader.Raw(fieldAddr, 4);
        if (scaleBytes == null)
            return null;
        float scale = BitConverter.ToSingle(scaleBytes, 0);
        if (!float.IsFinite(scale) || scale < 0f || scale > MaxSaneScale)
            return null;

        string formatted = scale.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var field = new EngineAttribute("engine.TimeScale", formatted, "Float32",
            Label: "全局游戏倍速",
            Note: "Unity 引擎 TimeManager::m_TimeScale（纯数据倍速，范围 0.001x–10000x，无注入）",
            CanTrialWrite: canEdit,
            EditUnit: "x",
            EditScope: canEdit ? "直接成员" : "",
            Meaning: new("M-TIME-SCALE", "current_state", "current_object", ["attributes"], "adapter_contract"),
            EvidenceRank: 10,
            CanLock: canEdit,
            WriteUnavailableReason: canEdit ? "" : "进程兼容性尚未确认或发现环境证据限制。")
        {
            ShowInQuickPanel = true,
            LiveLockTarget = canEdit,
            Group = "核心状态",
            Structure = new("timemanager", "player_core", "runtime", false, false)
        };

        Godot4MemoryGuard[] guards =
        [
            new(resolved.GetterAddress, resolved.CodeGuardBytes),
            new(resolved.SlotAddress, slotBytes),
        ];
        var storage = new Godot4Storage(fieldAddr, scaleBytes, field, ContextGuards: guards);
        var trial = new Godot4TrialTarget(identity,
            FormattableString.Invariant($"unity:timescale:{resolved.ModuleAddress:X}:{resolved.SlotAddress:X}:{resolved.FieldOffset}"),
            storage, 0.001, 10000.0, IntegerOnly: false);
        return trial with
        {
            Storage = storage with
            {
                Field = field with { StorageBinding = canEdit ? Godot4Trial.StorageBinding(trial) : null }
            }
        };
    }

    static List<PeSection>? ReadPeSections(BoundedReader reader, ulong moduleBase, ulong moduleLength)
    {
        var dos = reader.Raw(moduleBase, 0x1000);
        if (dos == null || BitConverter.ToUInt16(dos, 0) != 0x5A4D)
            return null;
        uint lfanew = U32(dos, 0x3C);
        if (lfanew < 0x40 || lfanew > 0xE00 || lfanew + 24 > (uint)dos.Length)
            return null;
        if (U32(dos, (int)lfanew) != 0x00004550) // "PE\0\0"
            return null;

        ushort numSections = BitConverter.ToUInt16(dos, (int)lfanew + 6);
        ushort optSize = BitConverter.ToUInt16(dos, (int)lfanew + 20);
        int optOffset = (int)lfanew + 24;
        if (numSections == 0 || numSections > MaxSections || optSize < 24 || optOffset + optSize > dos.Length)
            return null;
        if (BitConverter.ToUInt16(dos, optOffset) != 0x020B) // PE32+
            return null;

        int secTable = optOffset + optSize;
        if (secTable + numSections * 40 > dos.Length)
            return null;

        var list = new List<PeSection>(numSections);
        for (int i = 0; i < numSections; i++)
        {
            int o = secTable + i * 40;
            string name = Encoding.ASCII.GetString(dos, o, 8).TrimEnd('\0');
            uint vsz = U32(dos, o + 8);
            uint rva = U32(dos, o + 12);
            uint chars = U32(dos, o + 36);
            if (rva == 0 || vsz == 0 || (ulong)rva + vsz > moduleLength)
                continue;
            list.Add(new(name, moduleBase + rva, vsz, chars));
        }
        return list;
    }

    static byte[]? ReadChunked(BoundedReader reader, ulong address, int totalBytes)
    {
        var buf = new byte[totalBytes];
        int offset = 0;
        while (offset < totalBytes)
        {
            int chunk = Math.Min(65536, totalBytes - offset);
            var slice = reader.Raw(address + (ulong)offset, chunk);
            if (slice == null) return null;
            Buffer.BlockCopy(slice, 0, buf, offset, chunk);
            offset += chunk;
        }
        return buf;
    }

    static ulong FindAsciiString(List<(PeSection Section, byte[] Bytes)> buffers, byte[] needle)
    {
        foreach (var (sec, bytes) in buffers)
        {
            int idx = bytes.AsSpan().IndexOf(needle);
            if (idx >= 0)
                return sec.Address + (ulong)idx;
        }
        return 0;
    }

    static (ulong FnGet, ulong FnSet)? LocateIcallPair(BoundedReader reader,
        List<(PeSection Section, byte[] Bytes)> buffers, PeSection[] rdataSections, PeSection[] textSections,
        ulong getStrVa, ulong setStrVa)
    {
        foreach (var (sec, bytes) in buffers)
        {
            for (int off = 0; off + 16 <= bytes.Length; off += 8)
            {
                ulong ptr = BitConverter.ToUInt64(bytes, off);
                if (ptr != getStrVa) continue;

                int setDelta = 0;
                if (off + 8 <= bytes.Length - 8 && BitConverter.ToUInt64(bytes, off + 8) == setStrVa)
                    setDelta = 1;
                else if (off >= 8 && BitConverter.ToUInt64(bytes, off - 8) == setStrVa)
                    setDelta = -1;
                else
                    continue;

                ulong getSlotVa = sec.Address + (ulong)off;
                if (TryResolveFromContiguousTables(reader, sec, bytes, off, setDelta, rdataSections, textSections, out var resolved))
                    return resolved;
                // Even if only part of .rdata was buffered, read backward directly along getSlotVa.
                if (TryResolveUnbuffered(reader, getSlotVa, setDelta, rdataSections, textSections, out var fallback))
                    return fallback;
            }
        }
        return null;
    }

    static bool TryResolveFromContiguousTables(BoundedReader reader, PeSection sec, byte[] bytes, int getOffset, int setDelta,
        PeSection[] rdataSections, PeSection[] textSections, out (ulong FnGet, ulong FnSet) pair)
    {
        pair = default;
        int startOff = getOffset;
        int walked = 0;
        while (startOff >= 8 && walked < MaxTableWalkEntries)
        {
            ulong prevPtr = BitConverter.ToUInt64(bytes, startOff - 8);
            if (!LooksLikeIcallName(reader, prevPtr, rdataSections))
                break;
            startOff -= 8;
            walked++;
        }
        if (walked < 4) return false;

        int endOff = getOffset;
        int forward = 0;
        while (endOff + 16 <= bytes.Length && forward < MaxTableWalkEntries)
        {
            ulong nextPtr = BitConverter.ToUInt64(bytes, endOff + 8);
            if (!LooksLikeIcallName(reader, nextPtr, rdataSections))
                break;
            endOff += 8;
            forward++;
        }

        int namesCount = (endOff - startOff) / 8 + 1;
        int idxGet = (getOffset - startOff) / 8;
        int idxSet = idxGet + setDelta;
        if (idxGet < 0 || idxSet < 0 || idxGet >= namesCount || idxSet >= namesCount)
            return false;

        // Support both [funcs][pad][names] (Unity 6/2019) and [names][pad][funcs] (Unity 2021.1).
        bool TryFuncRange(int funcsStart, int funcsEnd, out (ulong FnGet, ulong FnSet) resolved)
        {
            resolved = default;
            if (funcsStart < 0 || funcsEnd + 8 > bytes.Length) return false;
            ulong fnGet = BitConverter.ToUInt64(bytes, funcsStart + idxGet * 8);
            ulong fnSet = BitConverter.ToUInt64(bytes, funcsStart + idxSet * 8);
            ulong fnFirst = BitConverter.ToUInt64(bytes, funcsStart);
            ulong fnLast = BitConverter.ToUInt64(bytes, funcsEnd);
            if (!textSections.Any(t => t.Contains(fnGet, 16))
                || !textSections.Any(t => t.Contains(fnSet, 16))
                || !textSections.Any(t => t.Contains(fnFirst, 8))
                || !textSections.Any(t => t.Contains(fnLast, 8)))
                return false;
            resolved = (fnGet, fnSet);
            return true;
        }

        int funcsEndBefore = startOff - 8;
        int zeroSkipBefore = 0;
        while (funcsEndBefore >= 8 && zeroSkipBefore < 8 && BitConverter.ToUInt64(bytes, funcsEndBefore) == 0)
        {
            funcsEndBefore -= 8;
            zeroSkipBefore++;
        }
        if (TryFuncRange(funcsEndBefore - (namesCount - 1) * 8, funcsEndBefore, out pair))
            return true;

        int funcsStartAfter = endOff + 8;
        int zeroSkipAfter = 0;
        while (funcsStartAfter + 8 <= bytes.Length && zeroSkipAfter < 8 && BitConverter.ToUInt64(bytes, funcsStartAfter) == 0)
        {
            funcsStartAfter += 8;
            zeroSkipAfter++;
        }
        return TryFuncRange(funcsStartAfter, funcsStartAfter + (namesCount - 1) * 8, out pair);
    }

    static (ulong FnGet, ulong FnSet)? LocateIcallPairInSections(BoundedReader reader,
        PeSection[] dataSections, PeSection[] rdataSections, PeSection[] textSections, ulong getStrVa, ulong setStrVa)
    {
        const int chunkBytes = 256 * 1024;
        const int overlap = 128;
        int scanned = 0;
        foreach (var sec in dataSections)
        {
            uint pos = 0;
            while (pos < sec.Size && scanned < MaxDataTableScanBytes && reader.HasReadBudget())
            {
                int toRead = (int)Math.Min(Math.Min(chunkBytes, MaxDataTableScanBytes - scanned), sec.Size - pos);
                if (toRead < 16) break;
                byte[]? buf;
                try { buf = reader.Raw(sec.Address + pos, toRead); }
                catch (TimeoutException) { return null; }
                if (buf == null || buf.Length < 16) break;
                scanned += buf.Length;
                int alignOffset = (int)((sec.Address + pos) & 7UL);
                int startOff = alignOffset == 0 ? 0 : 8 - alignOffset;
                for (int off = startOff; off + 16 <= buf.Length; off += 8)
                {
                    if (BitConverter.ToUInt64(buf, off) != getStrVa) continue;
                    int setDelta = off + 8 <= buf.Length - 8 && BitConverter.ToUInt64(buf, off + 8) == setStrVa ? 1
                        : off >= 8 && BitConverter.ToUInt64(buf, off - 8) == setStrVa ? -1 : 0;
                    if (setDelta == 0) continue;
                    ulong getSlotVa = sec.Address + pos + (ulong)off;
                    if (TryResolveUnbuffered(reader, getSlotVa, setDelta, rdataSections, textSections, out var pair, dataSections))
                        return pair;
                }
                if (pos + (uint)buf.Length >= sec.Size) break;
                pos += (uint)Math.Max(8, buf.Length - overlap);
            }
        }
        return null;
    }

    static (ulong FnGet, ulong FnSet)? LocateIcallPairInText(BoundedReader reader,
        PeSection[] textSections, ulong getStrVa, ulong setStrVa)
    {
        const int chunkBytes = 256 * 1024;
        const int overlap = 64;
        const long maxTextScanBytes = 16 * 1024 * 1024;
        long totalScanned = 0;
        ulong fnGet = 0;
        ulong fnSet = 0;

        foreach (var sec in textSections)
        {
            uint pos = 0;
            while (pos < sec.Size && totalScanned < maxTextScanBytes && reader.HasReadBudget())
            {
                int toRead = (int)Math.Min(chunkBytes, Math.Min(sec.Size - pos, maxTextScanBytes - totalScanned));
                byte[]? buf;
                try { buf = reader.Raw(sec.Address + pos, toRead); }
                catch (TimeoutException) { return null; }
                if (buf == null || buf.Length < 14) break;
                totalScanned += buf.Length;
                ulong baseVa = sec.Address + pos;

                for (int i = 0; i <= buf.Length - 7; i++)
                {
                    if ((buf[i] != 0x48 && buf[i] != 0x4C) || buf[i + 1] != 0x8D || (buf[i + 2] & 0xC7) != 0x05)
                        continue;
                    int disp = BitConverter.ToInt32(buf, i + 3);
                    ulong target = (ulong)((long)baseVa + i + 7 + disp);
                    if (target != getStrVa && target != setStrVa)
                        continue;

                    ulong? fn = FindNearbyRdxFunction(buf, baseVa, i, textSections);
                    if (fn == null) continue;
                    if (target == getStrVa && fnGet == 0) fnGet = fn.Value;
                    else if (target == setStrVa && fnSet == 0) fnSet = fn.Value;
                    if (fnGet != 0 && fnSet != 0)
                        return (fnGet, fnSet);
                }

                if (pos + (uint)buf.Length >= sec.Size) break;
                pos += (uint)Math.Max(1, buf.Length - overlap);
            }
        }
        return null;

        static ulong? FindNearbyRdxFunction(byte[] buf, ulong baseVa, int leaIdx, PeSection[] textSections)
        {
            int min = Math.Max(0, leaIdx - 28);
            int max = Math.Min(buf.Length - 7, leaIdx + 24);
            for (int j = leaIdx - 7; j >= min; j--)
            {
                if (CheckRdxLea(buf, baseVa, j, textSections) is { } found) return found;
            }
            for (int j = leaIdx + 7; j <= max; j++)
            {
                if (buf[j] == 0xE8) break;
                if (CheckRdxLea(buf, baseVa, j, textSections) is { } found) return found;
            }
            return null;
        }

        static ulong? CheckRdxLea(byte[] buf, ulong baseVa, int idx, PeSection[] textSections)
        {
            if (idx < 0 || idx + 7 > buf.Length) return null;
            if (buf[idx] is not (0x48 or 0x49) || buf[idx + 1] != 0x8D || buf[idx + 2] != 0x15)
                return null;
            int disp = BitConverter.ToInt32(buf, idx + 3);
            ulong fn = (ulong)((long)baseVa + idx + 7 + disp);
            return textSections.Any(t => t.Contains(fn, 16)) ? fn : null;
        }
    }

    static bool TryResolveUnbuffered(BoundedReader reader, ulong getSlotVa, int setDelta,
        PeSection[] rdataSections, PeSection[] textSections, out (ulong FnGet, ulong FnSet) pair,
        PeSection[]? tableSections = null)
    {
        pair = default;
        ulong startVa = getSlotVa;
        int back = 0;
        while (back < MaxTableWalkEntries && reader.Raw(startVa - 8, 8) is { } b
            && LooksLikeIcallName(reader, U64(b), rdataSections))
        {
            startVa -= 8;
            back++;
        }
        if (back < 4) return false;

        ulong endVa = getSlotVa;
        int fwd = 0;
        while (fwd < MaxTableWalkEntries && reader.Raw(endVa + 8, 8) is { } b
            && LooksLikeIcallName(reader, U64(b), rdataSections))
        {
            endVa += 8;
            fwd++;
        }

        int namesCount = (int)((endVa - startVa) / 8) + 1;
        int idxGet = (int)((getSlotVa - startVa) / 8);
        int idxSet = idxGet + setDelta;
        if (idxSet < 0 || idxSet >= namesCount) return false;

        var funcTableSections = tableSections ?? rdataSections;
        bool TryFuncRangeVa(ulong funcsStartVa, ulong funcsEndVa, out (ulong FnGet, ulong FnSet) resolved)
        {
            resolved = default;
            if (!funcTableSections.Any(r => r.Contains(funcsStartVa, 8) && r.Contains(funcsEndVa, 8)))
                return false;
            ulong fnGet = reader.Raw(funcsStartVa + (ulong)idxGet * 8, 8) is { } gb ? U64(gb) : 0;
            ulong fnSet = reader.Raw(funcsStartVa + (ulong)idxSet * 8, 8) is { } sb ? U64(sb) : 0;
            ulong fnFirst = reader.Raw(funcsStartVa, 8) is { } fb ? U64(fb) : 0;
            ulong fnLast = reader.Raw(funcsEndVa, 8) is { } lb ? U64(lb) : 0;
            if (!textSections.Any(t => t.Contains(fnGet, 16)) || !textSections.Any(t => t.Contains(fnSet, 16))
                || !textSections.Any(t => t.Contains(fnFirst, 8)) || !textSections.Any(t => t.Contains(fnLast, 8)))
                return false;
            resolved = (fnGet, fnSet);
            return true;
        }

        ulong funcsEndBefore = startVa - 8;
        int zeroSkipBefore = 0;
        while (zeroSkipBefore < 8 && reader.Raw(funcsEndBefore, 8) is { } zb && U64(zb) == 0)
        {
            funcsEndBefore -= 8;
            zeroSkipBefore++;
        }
        if (TryFuncRangeVa(funcsEndBefore - (ulong)(namesCount - 1) * 8, funcsEndBefore, out pair))
            return true;

        ulong funcsStartAfter = endVa + 8;
        int zeroSkipAfter = 0;
        while (zeroSkipAfter < 8 && reader.Raw(funcsStartAfter, 8) is { } zb && U64(zb) == 0)
        {
            funcsStartAfter += 8;
            zeroSkipAfter++;
        }
        return TryFuncRangeVa(funcsStartAfter, funcsStartAfter + (ulong)(namesCount - 1) * 8, out pair);
    }

    static bool LooksLikeIcallName(BoundedReader reader, ulong ptr, PeSection[] rdataSections)
    {
        if (!rdataSections.Any(r => r.Contains(ptr, 8))) return false;
        var head = reader.Read(ptr, 32);
        if (head == null || head.Length < 8) return false;
        // Require ASCII "Namespace.Type::Method" style signature.
        bool seenColons = false;
        int len = 0;
        for (int i = 0; i < head.Length; i++)
        {
            byte c = head[i];
            if (c == 0) break;
            if (c < 0x20 || c >= 0x7F) return false;
            if (c == ':' && i + 1 < head.Length && head[i + 1] == ':') seenColons = true;
            len++;
        }
        return len >= 6 && (seenColons || head.AsSpan().StartsWith(UnityPrefixAscii));
    }

    static bool DecodeTimeScaleGetter(BoundedReader reader, PeSection[] textSections, ulong fnAddr, byte[] code,
        out ulong slotAddr, out int fieldOffset)
    {
        slotAddr = 0;
        fieldOffset = 0;
        int limit = Math.Min(160, code.Length - 7);
        for (int i = 0; i <= limit; i++)
        {
            ulong candidateSlot = 0;
            int nextIndex = -1;
            int reg = -1;

            if ((code[i] == 0x48 || code[i] == 0x4C) && code[i + 1] == 0x8B && (code[i + 2] & 0xC7) == 0x05)
            {
                int disp = BitConverter.ToInt32(code, i + 3);
                candidateSlot = (ulong)((long)fnAddr + i + 7 + disp);
                reg = ((code[i + 2] >> 3) & 7) + (code[i] == 0x4C ? 8 : 0);
                nextIndex = i + 7;
            }
            else if (code[i] == 0xE8 && i + 5 <= code.Length - 4)
            {
                int rel = BitConverter.ToInt32(code, i + 1);
                ulong callee = (ulong)((long)fnAddr + i + 5 + rel);
                if (TryResolveTimeManagerThunkSlot(reader, textSections, callee, out candidateSlot))
                {
                    reg = 0; // rax
                    nextIndex = i + 5;
                }
            }

            if (nextIndex < 0 || !Pointer(candidateSlot) || reg is < 0 or > 15)
                continue;

            int regLow = reg & 7;
            bool needRexB = reg >= 8;
            for (int j = nextIndex; j <= Math.Min(nextIndex + 28, code.Length - 4); j++)
            {
                int movIdx = -1;
                if (!needRexB && code[j] == 0xF3 && code[j + 1] == 0x0F && code[j + 2] == 0x10)
                    movIdx = j + 3;
                else if (needRexB && j + 5 <= code.Length && code[j] == 0xF3 && (code[j + 1] & 0xF5) == 0x41
                    && code[j + 2] == 0x0F && code[j + 3] == 0x10)
                    movIdx = j + 4;
                if (movIdx < 0 || movIdx >= code.Length) continue;

                byte modrm = code[movIdx];
                int mod = (modrm >> 6) & 3;
                int rm = modrm & 7;
                int dst = (modrm >> 3) & 7;
                if (dst == 0 && rm == regLow && rm != 4 && rm != 5)
                {
                    if (mod == 0) { slotAddr = candidateSlot; fieldOffset = 0; return true; }
                    if (mod == 1 && movIdx + 2 <= code.Length)
                    {
                        int off8 = (sbyte)code[movIdx + 1];
                        if (off8 > 0 && off8 < 0x1000) { slotAddr = candidateSlot; fieldOffset = off8; return true; }
                    }
                    if (mod == 2 && movIdx + 5 <= code.Length)
                    {
                        int off32 = BitConverter.ToInt32(code, movIdx + 1);
                        if (off32 is >= 0 and < 0x4000) { slotAddr = candidateSlot; fieldOffset = off32; return true; }
                    }
                }
            }
        }
        return false;
    }

    static bool ConfirmTimeManagerReference(BoundedReader reader, PeSection[] textSections, ulong fnAddr, byte[] code,
        ulong expectedSlotAddr)
    {
        for (int i = 0; i <= Math.Min(160, code.Length - 5); i++)
        {
            if (i + 7 <= code.Length && (code[i] == 0x48 || code[i] == 0x4C)
                && code[i + 1] == 0x8B && (code[i + 2] & 0xC7) == 0x05)
            {
                int disp = BitConverter.ToInt32(code, i + 3);
                ulong target = (ulong)((long)fnAddr + i + 7 + disp);
                if (target == expectedSlotAddr)
                    return true;
            }
            if ((code[i] == 0xE8 || code[i] == 0xE9) && i + 5 <= code.Length)
            {
                int rel = BitConverter.ToInt32(code, i + 1);
                ulong callee = (ulong)((long)fnAddr + i + 5 + rel);
                if (TryResolveTimeManagerThunkSlot(reader, textSections, callee, out ulong target)
                    && target == expectedSlotAddr)
                    return true;
            }
        }
        return false;
    }

    static bool TryResolveTimeManagerThunkSlot(BoundedReader reader, PeSection[] textSections, ulong callee, out ulong slotAddr)
    {
        slotAddr = 0;
        if (!textSections.Any(t => t.Contains(callee, 8)) || reader.Raw(callee, 16) is not { } thunk)
            return false;
        if (thunk[0] == 0x48 && thunk[1] == 0x8B && thunk[2] == 0x05 && thunk[7] == 0xC3)
        {
            int disp = BitConverter.ToInt32(thunk, 3);
            slotAddr = (ulong)((long)callee + 7 + disp);
            return Pointer(slotAddr);
        }
        // Unity 2019.x: `mov ecx, idx; jmp GetManagerFromContext` -> `movsxd rax, ecx; lea baseReg, [g_Managers]; mov rax, [baseReg+rax*8]; ret`
        if (thunk.Length >= 10 && thunk[0] == 0xB9 && thunk[5] == 0xE9)
        {
            int idx = BitConverter.ToInt32(thunk, 1);
            if (idx is < 0 or >= 64) return false;
            int jmpRel = BitConverter.ToInt32(thunk, 6);
            ulong helper = (ulong)((long)callee + 10 + jmpRel);
            if (!textSections.Any(t => t.Contains(helper, 16)) || reader.Raw(helper, 24) is not { } h)
                return false;
            if (h[0] == 0x48 && h[1] == 0x63 && h[2] == 0xC1
                && (h[3] & 0xFB) == 0x48 && h[4] == 0x8D && (h[5] & 0xC7) == 0x05
                && (h[10] & 0xFE) == 0x48 && h[11] == 0x8B && h[12] == 0x04 && (h[13] & 0xC0) == 0xC0 && h[14] == 0xC3)
            {
                int baseReg = ((h[5] >> 3) & 7) + ((h[3] & 0x04) != 0 ? 8 : 0);
                int sibBase = (h[13] & 7) + ((h[10] & 0x01) != 0 ? 8 : 0);
                int sibIndex = (h[13] >> 3) & 7;
                if (sibBase != baseReg || sibIndex != 0) return false;
                int disp = BitConverter.ToInt32(h, 6);
                ulong tableBase = (ulong)((long)helper + 10 + disp);
                slotAddr = tableBase + (ulong)idx * 8;
                return Pointer(slotAddr);
            }
        }
        return false;
    }
}
