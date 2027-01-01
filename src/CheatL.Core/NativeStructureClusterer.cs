using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace CheatL.Core;

/// <summary>
/// A plausible aligned scalar neighbor discovered near a target address.
/// </summary>
public sealed record NativeNeighborSlot(
    int OffsetBytes,
    string RelativeOffset,
    ulong Address,
    NumberKind Kind,
    string Value,
    double NumericValue);

/// <summary>
/// A 1-level static pointer slot inside a loaded module pointing to a target address or nearby base address.
/// </summary>
public sealed record NativePointerLead(
    string ModuleName,
    ulong ModuleBase,
    ulong StaticOffset,
    ulong BaseAddress,
    int Displacement,
    int PointerWidthBytes,
    string Expression);

/// <summary>
/// Compact read-only structure report for a converged native scan candidate.
/// </summary>
public sealed record NativeCandidateStructure(
    string FieldId,
    string FieldName,
    ulong TargetAddress,
    NumberKind TargetKind,
    int PointerWidthBytes,
    IReadOnlyList<NativeNeighborSlot> Neighbors,
    IReadOnlyList<NativePointerLead> PointerLeads,
    string Summary);

/// <summary>
/// Bounded read-only native struct neighbor clustering and 1-level static module pointer backtracing.
/// </summary>
public static class NativeStructureClusterer
{
    const ulong NativeAddressLimit = 1UL << 47;
    const ulong MinPointerAddress = 0x1000UL;
    const ulong MinHeapPointerProbe = 0x10000UL;
    const int MaxWindowBytes = 65536;
    const int MaxStructOffsetLimit = 0x100000;
    const int ChunkSize = 65536;

    readonly record struct ModuleSlice(int Priority, int ModuleOrder, ModuleInfo Module, ulong Address, int Length);

    /// <summary>
    /// Detects the target process pointer width in bytes (4 for PE32/WoW64, 8 for PE32+/x64).
    /// </summary>
    public static int DetectPointerSize(IMemorySource memory, ulong? targetAddress = null)
    {
        ArgumentNullException.ThrowIfNull(memory);

        if (memory is NativeMemorySource nms)
            return nms.PointerSize;

        var mainModule = FindMainModule(memory);
        if (mainModule is not null && !string.Equals(mainModule.Path, memory.ExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            if (TryReadPePointerSize(mainModule.Path) is { } moduleWidth)
                return moduleWidth;
        }

        if (TryReadPePointerSize(memory.ExecutablePath) is { } exeWidth)
            return exeWidth;

        if (mainModule is not null && TryReadPePointerSize(mainModule.Path) is { } mainModuleWidth)
            return mainModuleWidth;

        // Check in-memory PE header of main module BEFORE scanning arbitrary modules (avoids WoW64 64-bit host ntdll/wow64.dll)
        if (mainModule is not null && TryReadInMemoryPePointerSize(memory, mainModule) is { } memoryWidth)
            return memoryWidth;

        foreach (var module in memory.Modules)
        {
            if (TryReadPePointerSize(module.Path) is { } width)
                return width;
        }

        if (targetAddress >= NativeMemorySource.Wow64AddressLimit
            || memory.Modules.Any(m => m.Address >= NativeMemorySource.Wow64AddressLimit))
            return 8;

        return Environment.Is64BitProcess ? 8 : 4;
    }

    /// <summary>
    /// Reads a bounded contiguous window around <paramref name="targetAddress"/> and extracts plausible
    /// aligned scalar neighbors (<see cref="NumberKind.Int32"/>, <see cref="NumberKind.Int64"/>,
    /// <see cref="NumberKind.Float32"/>, <see cref="NumberKind.Float64"/>) while excluding zeros, NaNs, and pointer-like values.
    /// </summary>
    public static IReadOnlyList<NativeNeighborSlot> InspectNeighborhood(
        IMemorySource memory,
        ulong targetAddress,
        NumberKind targetKind,
        int beforeBytes = 64,
        int afterBytes = 256)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!Enum.IsDefined(targetKind)) throw new ArgumentOutOfRangeException(nameof(targetKind));
        if (beforeBytes is < 0 or > MaxWindowBytes) throw new ArgumentOutOfRangeException(nameof(beforeBytes));
        if (afterBytes is < 0 or > MaxWindowBytes) throw new ArgumentOutOfRangeException(nameof(afterBytes));
        if (!memory.IsAlive) return [];

        int pointerSize = DetectPointerSize(memory, targetAddress);
        ulong addressLimit = AddressLimitFor(pointerSize);
        int targetSize = Numbers.Size(targetKind);
        if (targetAddress == 0 || targetAddress >= addressLimit || (ulong)targetSize > addressLimit - targetAddress)
            return [];

        ulong desiredStart = targetAddress >= (ulong)beforeBytes ? targetAddress - (ulong)beforeBytes : 0;
        int effectiveAfter = Math.Max(afterBytes, targetSize);
        ulong desiredEnd = targetAddress <= addressLimit - (ulong)effectiveAfter
            ? targetAddress + (ulong)effectiveAfter
            : addressLimit;

        if (!TryReadContiguousWindow(memory, targetAddress, targetSize, desiredStart, desiredEnd,
            out ulong windowStart, out byte[] window))
            return [];

        var isPointerByte = BuildPointerMask(memory, windowStart, window, targetAddress, targetSize, pointerSize, addressLimit);
        var slots = new List<NativeNeighborSlot>();
        ulong targetEnd = targetAddress + (ulong)targetSize;

        bool include16Bit = targetKind is NumberKind.Int16 or NumberKind.UInt16;
        for (int offset = 0; offset < window.Length; offset++)
        {
            ulong addr = windowStart + (ulong)offset;
            if ((addr & 1UL) != 0) continue;

            long relative = addr >= targetAddress
                ? (long)(addr - targetAddress)
                : -(long)(targetAddress - addr);
            string relativeLabel = FormatRelativeOffset(relative);

            bool is4Aligned = (addr & 3UL) == 0;
            bool addedInt32Here = false;
            if (is4Aligned
                && offset + 4 <= window.Length
                && !OverlapsTarget(addr, 4, targetAddress, targetEnd)
                && !HasPointerByte(isPointerByte, offset, 4))
            {
                var span4 = window.AsSpan(offset, 4);
                int beforeCount = slots.Count;
                TryAddSlot(slots, (int)relative, relativeLabel, addr, span4, NumberKind.Int32);
                addedInt32Here = slots.Count > beforeCount;
                TryAddSlot(slots, (int)relative, relativeLabel, addr, span4, NumberKind.Float32);
            }

            if (offset + 2 <= window.Length
                && !OverlapsTarget(addr, 2, targetAddress, targetEnd)
                && !HasPointerByte(isPointerByte, offset, 2))
            {
                // Extract 2-byte aligned Int16/UInt16 slots when target is 16-bit OR at packed half-word offsets
                // (or when 4-byte Int32 did not already capture the same small value).
                if (targetKind == NumberKind.UInt16)
                {
                    ushort u16 = BinaryPrimitives.ReadUInt16LittleEndian(window.AsSpan(offset, 2));
                    if (u16 > 0)
                    {
                        slots.Add(new NativeNeighborSlot(
                            (int)relative, relativeLabel, addr, NumberKind.UInt16,
                            u16.ToString(System.Globalization.CultureInfo.InvariantCulture), u16));
                    }
                }
                else
                {
                    short v16 = BinaryPrimitives.ReadInt16LittleEndian(window.AsSpan(offset, 2));
                    if (v16 > 0 && (include16Bit || !is4Aligned || !addedInt32Here))
                    {
                        slots.Add(new NativeNeighborSlot(
                            (int)relative, relativeLabel, addr, NumberKind.Int16,
                            v16.ToString(System.Globalization.CultureInfo.InvariantCulture), v16));
                    }
                }
            }

            if ((addr & 7UL) == 0
                && offset + 8 <= window.Length
                && !OverlapsTarget(addr, 8, targetAddress, targetEnd)
                && !HasPointerByte(isPointerByte, offset, 8))
            {
                var span8 = window.AsSpan(offset, 8);
                TryAddSlot(slots, (int)relative, relativeLabel, addr, span8, NumberKind.Int64);
                TryAddSlot(slots, (int)relative, relativeLabel, addr, span8, NumberKind.Float64);
            }
        }

        slots.Sort(static (a, b) =>
        {
            int byDistance = Math.Abs(a.OffsetBytes).CompareTo(Math.Abs(b.OffsetBytes));
            if (byDistance != 0) return byDistance;
            int byOffset = a.OffsetBytes.CompareTo(b.OffsetBytes);
            return byOffset != 0 ? byOffset : a.Kind.CompareTo(b.Kind);
        });
        return slots;
    }

    /// <summary>
    /// Inspects writable module regions (bounded by <paramref name="maxReadBytes"/>) respecting target pointer width
    /// and returns 1-level static pointers <c>module+offset -&gt; +disp</c> reaching <paramref name="targetAddress"/>.
    /// </summary>
    public static IReadOnlyList<NativePointerLead> FindStaticPointerLeads(
        IMemorySource memory,
        ulong targetAddress,
        int maxStructOffset = 0x400,
        int maxLeads = 16,
        int maxReadBytes = 8 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (maxStructOffset is < 0 or > MaxStructOffsetLimit) throw new ArgumentOutOfRangeException(nameof(maxStructOffset));
        if (maxLeads <= 0) throw new ArgumentOutOfRangeException(nameof(maxLeads));
        if (maxReadBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxReadBytes));
        if (!memory.IsAlive || memory.Modules.Count == 0) return [];

        int pointerSize = DetectPointerSize(memory, targetAddress);
        ulong addressLimit = AddressLimitFor(pointerSize);
        if (targetAddress < MinPointerAddress || targetAddress >= addressLimit)
            return [];

        ulong minBase = targetAddress >= (ulong)maxStructOffset ? targetAddress - (ulong)maxStructOffset : 0;
        if (minBase < MinPointerAddress) minBase = MinPointerAddress;

        var slices = CollectModuleSlices(memory);
        if (slices.Count == 0) return [];

        int collectLimit = Math.Min(Math.Max(maxLeads * 4, 64), 256);
        var collected = new List<(int Priority, NativePointerLead Lead)>();
        var buffer = new byte[ChunkSize];
        int totalRead = 0;

        foreach (var slice in slices)
        {
            if (totalRead >= maxReadBytes || collected.Count >= collectLimit) break;
            if (!memory.IsAlive) break;

            ulong cursor = slice.Address;
            int remainingInSlice = slice.Length;
            while (remainingInSlice >= pointerSize && totalRead < maxReadBytes && collected.Count < collectLimit)
            {
                int alignmentSkip = (int)((pointerSize - (int)(cursor % (ulong)pointerSize)) % pointerSize);
                if (alignmentSkip > 0)
                {
                    if (alignmentSkip >= remainingInSlice) break;
                    cursor += (ulong)alignmentSkip;
                    remainingInSlice -= alignmentSkip;
                }

                int budget = maxReadBytes - totalRead;
                int chunk = Math.Min(ChunkSize, Math.Min(remainingInSlice, budget));
                chunk -= chunk % pointerSize;
                if (chunk < pointerSize) break;

                totalRead += chunk;
                if (!memory.Read(cursor, buffer, chunk))
                {
                    cursor += (ulong)chunk;
                    remainingInSlice -= chunk;
                    continue;
                }

                var span = buffer.AsSpan(0, chunk);
                for (int offset = 0; offset <= chunk - pointerSize; offset += pointerSize)
                {
                    ulong ptr = pointerSize == 4
                        ? BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4))
                        : BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8));

                    if (ptr < minBase || ptr > targetAddress || ptr >= addressLimit) continue;
                    if (ptr != targetAddress && ptr % (ulong)pointerSize != 0) continue;

                    ulong slotAddress = cursor + (ulong)offset;
                    ulong staticOffset = slotAddress - slice.Module.Address;
                    int displacement = (int)(targetAddress - ptr);
                    string expression = $"{slice.Module.Name}+0x{staticOffset:X} -> +0x{displacement:X2}";
                    collected.Add((slice.Priority, new NativePointerLead(
                        slice.Module.Name,
                        slice.Module.Address,
                        staticOffset,
                        ptr,
                        displacement,
                        pointerSize,
                        expression)));
                    if (collected.Count >= collectLimit) break;
                }

                cursor += (ulong)chunk;
                remainingInSlice -= chunk;
            }
        }

        return collected
            .OrderBy(item => item.Priority)
            .ThenBy(item => item.Lead.Displacement)
            .ThenBy(item => item.Lead.ModuleName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Lead.StaticOffset)
            .Take(maxLeads)
            .Select(item => item.Lead)
            .ToArray();
    }

    /// <summary>
    /// Combines neighborhood clustering and 1-level static module pointer backtracing into a compact report.
    /// </summary>
    public static NativeCandidateStructure AnalyzeCandidate(
        IMemorySource memory,
        string fieldId,
        string fieldName,
        ulong targetAddress,
        NumberKind targetKind,
        int beforeBytes = 64,
        int afterBytes = 256,
        int maxStructOffset = 0x400,
        int maxLeads = 16,
        int maxReadBytes = 8 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldId);

        int pointerSize = DetectPointerSize(memory, targetAddress);
        var neighbors = InspectNeighborhood(memory, targetAddress, targetKind, beforeBytes, afterBytes);
        var leads = FindStaticPointerLeads(memory, targetAddress, maxStructOffset, maxLeads, maxReadBytes);
        string leadText = leads.Count > 0 ? $" [{leads[0].Expression}]" : "";
        string summary = $"0x{targetAddress:X} ({targetKind}, {pointerSize}B ptr): {neighbors.Count} neighbor(s), {leads.Count} static pointer lead(s){leadText}";
        return new NativeCandidateStructure(
            fieldId,
            string.IsNullOrWhiteSpace(fieldName) ? fieldId : fieldName,
            targetAddress,
            targetKind,
            pointerSize,
            neighbors,
            leads,
            summary);
    }

    static ulong AddressLimitFor(int pointerSize) =>
        pointerSize == 4 ? NativeMemorySource.Wow64AddressLimit : NativeAddressLimit;

    static ModuleInfo? FindMainModule(IMemorySource memory)
    {
        if (memory.Modules.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(memory.ExecutablePath))
        {
            foreach (var module in memory.Modules)
            {
                if (string.Equals(module.Path, memory.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                    return module;
            }
        }
        return memory.Modules.FirstOrDefault(m => m.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            ?? memory.Modules[0];
    }

    static int? TryReadPePointerSize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var headers = reader.PEHeaders;
            if (headers.PEHeader is not { } header) return null;
            return (headers.CoffHeader.Machine, header.Magic) switch
            {
                (Machine.I386, PEMagic.PE32) => 4,
                (Machine.Amd64, PEMagic.PE32Plus) => 8,
                _ when header.Magic == PEMagic.PE32 => 4,
                _ when header.Magic == PEMagic.PE32Plus => 8,
                _ => null
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            return null;
        }
    }

    static int? TryReadInMemoryPePointerSize(IMemorySource memory, ModuleInfo module)
    {
        if (module.Length < 128) return null;
        int probeLength = Math.Min(4096, module.Length);
        var header = new byte[probeLength];
        if (!memory.Read(module.Address, header, probeLength)) return null;
        if (BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0, 2)) != 0x5A4D) return null;
        int peOffset = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x3C, 4));
        if (peOffset < 0x40 || peOffset > probeLength - 26) return null;
        if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(peOffset, 4)) != 0x00004550) return null;
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(peOffset + 24, 2));
        return magic switch
        {
            0x010B => 4,
            0x020B => 8,
            _ => null
        };
    }

    static bool TryReadContiguousWindow(
        IMemorySource memory,
        ulong targetAddress,
        int targetSize,
        ulong desiredStart,
        ulong desiredEnd,
        out ulong windowStart,
        out byte[] window)
    {
        windowStart = 0;
        window = [];
        if (desiredEnd <= desiredStart) return false;

        int fullLength = (int)(desiredEnd - desiredStart);
        var full = new byte[fullLength];
        if (memory.Read(desiredStart, full, fullLength))
        {
            windowStart = desiredStart;
            window = full;
            return true;
        }

        // Recover the largest contiguous readable span around targetAddress when near page/region edges.
        int maxAfter = (int)(desiredEnd - targetAddress);
        int bestAfter = FindMaxReadableForward(memory, targetAddress, maxAfter, full);
        if (bestAfter < targetSize) return false;

        int maxBefore = (int)(targetAddress - desiredStart);
        int bestBefore = FindMaxReadableBackward(memory, targetAddress, maxBefore, full);

        ulong start = targetAddress - (ulong)bestBefore;
        int total = bestBefore + bestAfter;
        var exact = new byte[total];
        if (!memory.Read(start, exact, total))
        {
            // Fall back to target-onward only if combined read races with a page boundary.
            exact = new byte[bestAfter];
            if (!memory.Read(targetAddress, exact, bestAfter)) return false;
            windowStart = targetAddress;
            window = exact;
            return true;
        }

        windowStart = start;
        window = exact;
        return true;
    }

    static int FindMaxReadableForward(IMemorySource memory, ulong startAddress, int maxLength, byte[] scratch)
    {
        if (maxLength <= 0) return 0;
        if (memory.Read(startAddress, scratch, maxLength)) return maxLength;
        int low = 0, high = maxLength - 1, best = 0;
        while (low <= high)
        {
            int mid = low + (high - low) / 2;
            if (mid == 0) { low = 1; continue; }
            if (memory.Read(startAddress, scratch, mid))
            {
                best = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }
        return best;
    }

    static int FindMaxReadableBackward(IMemorySource memory, ulong targetAddress, int maxBefore, byte[] scratch)
    {
        if (maxBefore <= 0) return 0;
        if (memory.Read(targetAddress - (ulong)maxBefore, scratch, maxBefore)) return maxBefore;
        int low = 1, high = maxBefore - 1, best = 0;
        while (low <= high)
        {
            int mid = low + (high - low) / 2;
            if (memory.Read(targetAddress - (ulong)mid, scratch, mid))
            {
                best = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }
        return best;
    }

    static bool[] BuildPointerMask(
        IMemorySource memory,
        ulong windowStart,
        byte[] window,
        ulong targetAddress,
        int targetSize,
        int pointerSize,
        ulong addressLimit)
    {
        var mask = new bool[window.Length];
        var probe = new byte[4];
        ulong targetEnd = targetAddress + (ulong)targetSize;

        for (int offset = 0; offset <= window.Length - pointerSize; offset++)
        {
            ulong addr = windowStart + (ulong)offset;
            if (addr % (ulong)pointerSize != 0) continue;
            if (OverlapsTarget(addr, (ulong)pointerSize, targetAddress, targetEnd)) continue;

            if (pointerSize == 8)
            {
                ulong qword = BinaryPrimitives.ReadUInt64LittleEndian(window.AsSpan(offset, 8));
                if (LooksLikePointer64(memory, qword, addressLimit, probe))
                    Array.Fill(mask, true, offset, 8);
            }
            else
            {
                uint dword = BinaryPrimitives.ReadUInt32LittleEndian(window.AsSpan(offset, 4));
                if (LooksLikePointer32(memory, dword, probe))
                    Array.Fill(mask, true, offset, 4);
            }
        }

        return mask;
    }

    static bool LooksLikePointer64(IMemorySource memory, ulong value, ulong addressLimit, byte[] probe)
    {
        if (value < MinHeapPointerProbe || value >= addressLimit) return false;
        if (IsInAnyModule(memory.Modules, value)) return true;

        if (value >= NativeMemorySource.Wow64AddressLimit)
        {
            uint high = (uint)(value >> 32);
            uint low = (uint)value;
            if (high is >= 0x7000 and <= 0x7FFF && low >= MinHeapPointerProbe)
                return true;
            if ((low >= MinHeapPointerProbe || high >= 0x100) && memory.Read(value, probe, 4))
                return true;
            return false;
        }

        return memory.Read(value, probe, 4);
    }

    static bool LooksLikePointer32(IMemorySource memory, uint value, byte[] probe)
    {
        if (value < MinHeapPointerProbe) return false;
        return IsInAnyModule(memory.Modules, value) || memory.Read(value, probe, 4);
    }

    static bool IsInAnyModule(IReadOnlyList<ModuleInfo> modules, ulong address)
    {
        foreach (var module in modules)
        {
            if (module.Length <= 0) continue;
            if (address >= module.Address && address - module.Address < (ulong)module.Length)
                return true;
        }
        return false;
    }

    static bool OverlapsTarget(ulong slotAddress, ulong slotSize, ulong targetAddress, ulong targetEnd) =>
        slotAddress < targetEnd && slotAddress + slotSize > targetAddress;

    static bool HasPointerByte(bool[] mask, int offset, int length)
    {
        for (int i = 0; i < length; i++)
            if (mask[offset + i]) return true;
        return false;
    }

    static void TryAddSlot(
        List<NativeNeighborSlot> slots,
        int offsetBytes,
        string relativeOffset,
        ulong address,
        ReadOnlySpan<byte> bytes,
        NumberKind kind)
    {
        // Exclude canonical IEEE 754 float.NaN bit pattern (0xFFC00000) from surfacing as Int32(-4194304).
        if (kind == NumberKind.Int32 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 0xFFC0_0000U)
            return;
        double value = Numbers.Decode(bytes, kind);
        if (!double.IsFinite(value) || value == 0 || !Numbers.Plausible(value))
            return;
        if (kind is NumberKind.Float32 or NumberKind.Float64 && Math.Abs(value) < 0.001)
            return;

        slots.Add(new NativeNeighborSlot(
            offsetBytes,
            relativeOffset,
            address,
            kind,
            Numbers.Format(bytes, kind),
            value));
    }

    static string FormatRelativeOffset(long relative) =>
        relative >= 0 ? $"+0x{relative:X2}" : $"-0x{-relative:X2}";

    static List<ModuleSlice> CollectModuleSlices(IMemorySource memory)
    {
        var mainModule = FindMainModule(memory);
        var orderedModules = memory.Modules
            .Select((module, index) => (Module: module, Index: index, Priority: ModulePriority(module, mainModule)))
            .Where(item => item.Module.Length > 0)
            .OrderBy(item => item.Module.Address)
            .ToArray();

        if (orderedModules.Length == 0) return [];

        var slices = new List<ModuleSlice>();
        var regions = memory is NativeMemorySource native
            ? native.Regions(includeImages: true)
            : memory.Regions();

        foreach (var region in regions)
        {
            if (region.Length <= 0) continue;
            ulong regionStart = region.Address;
            ulong regionEnd = (ulong)region.Length <= ulong.MaxValue - regionStart
                ? regionStart + (ulong)region.Length
                : ulong.MaxValue;

            foreach (var entry in orderedModules)
            {
                ulong modStart = entry.Module.Address;
                if (modStart >= regionEnd) break;

                ulong modEnd = (ulong)entry.Module.Length <= ulong.MaxValue - modStart
                    ? modStart + (ulong)entry.Module.Length
                    : ulong.MaxValue;
                if (modEnd <= regionStart) continue;

                ulong clipStart = Math.Max(regionStart, modStart);
                ulong clipEnd = Math.Min(regionEnd, modEnd);
                while (clipStart < clipEnd)
                {
                    int len = (int)Math.Min((ulong)int.MaxValue, clipEnd - clipStart);
                    slices.Add(new ModuleSlice(entry.Priority, entry.Index, entry.Module, clipStart, len));
                    clipStart += (ulong)len;
                }
            }
        }

        slices.Sort(static (a, b) =>
        {
            int byPriority = a.Priority.CompareTo(b.Priority);
            if (byPriority != 0) return byPriority;
            int byModule = a.ModuleOrder.CompareTo(b.ModuleOrder);
            return byModule != 0 ? byModule : a.Address.CompareTo(b.Address);
        });
        return slices;
    }

    static int ModulePriority(ModuleInfo module, ModuleInfo? mainModule)
    {
        if (ReferenceEquals(module, mainModule)) return 0;
        if (string.IsNullOrWhiteSpace(module.Path)) return 1;

        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(windowsDir)
            && module.Path.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase))
            return 2;

        return 1;
    }
}
