// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe;

// Win64 UE 4.25-4.27 and UE 5.0-5.5 store FNamePool and the chunked UObject registry in writable image data.
// There are no build-specific image addresses in the reader.
internal sealed record Unreal427Runtime(Unreal427Names Names, ulong ObjectTable, int ItemStride, int ObjectCount,
    IReadOnlyList<MemoryRegion>? DataRegions = null, ulong ImageStart = 0, ulong ImageEnd = 0)
{
    const int PerChunk = 65536;
    const int MaximumChunks = 512;
    const int ImageBytes = 128 * 1048576;
    const int ScanBlock = 64 * 1024;
    const int MaximumPointerChecks = 131072;
    const int MaximumRoots = 64;
    const int ProbeSlots = 48;
    static readonly int[] ItemStrides = [24, 16, 32, 40, 48];

    internal static Unreal427Runtime? Discover(IMemorySource source, BoundedReader reader)
    {
        var images = source.Modules.Where(module => string.Equals(module.Path, source.ExecutablePath,
            StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (images is not [var image] || !source.IsAlive) return null;
        var data = ImageData(image);
        if (data.Count == 0) return null;

        var namePools = new List<Unreal427Names>();
        var objectTables = new List<(ulong Address, ulong Chunks, int Count)>();
        var nameFormats = new Dictionary<ulong, bool?>();
        foreach (var region in data)
        {
            for (int offset = 0; offset <= region.Length - 32; offset += ScanBlock)
            {
                int count = Math.Min(ScanBlock + 24, region.Length - offset);
                ulong start = region.Address + (uint)offset;
                if (reader.Raw(start, count) is not { } bytes)
                {
                    if (!source.IsAlive) return null;
                    continue;
                }
                for (int slot = 0; slot < ScanBlock && slot <= bytes.Length - 32; slot += sizeof(ulong))
                {
                    var sample = bytes.AsSpan(slot, 32);
                    ulong address = start + (uint)slot;
                    int block = BinaryPrimitives.ReadInt32LittleEndian(sample[8..]);
                    int cursor = BinaryPrimitives.ReadInt32LittleEndian(sample[12..]);
                    ulong firstBlock = BinaryPrimitives.ReadUInt64LittleEndian(sample[16..]);
                    if (block is >= 0 and < Unreal427Names.MaximumBlocks && cursor is >= 0 and <= 4 * PerChunk
                        && (block > 0 || cursor >= 128)
                        && (cursor & 1) == 0 && BoundedReader.Pointer(firstBlock))
                    {
                        bool hasFormat = nameFormats.TryGetValue(firstBlock, out bool? casePreserving);
                        if (!hasFormat && nameFormats.Count < MaximumPointerChecks)
                        {
                            casePreserving = Unreal427Names.MatchPrefix(reader, firstBlock);
                            nameFormats.Add(firstBlock, casePreserving);
                        }
                        if (casePreserving is { } format && cursor <= Unreal427Names.EntryStride(format) * PerChunk
                            && (cursor % Unreal427Names.EntryStride(format)) == 0)
                        {
                            ulong current = reader.Q(address + 16 + (uint)block * sizeof(ulong));
                            if (BoundedReader.Pointer(current) && (block == 0 || current != firstBlock))
                            {
                                if (namePools.Count < MaximumRoots)
                                    namePools.Add(new(address, block, cursor, format));
                            }
                        }
                    }

                    ulong chunks = BinaryPrimitives.ReadUInt64LittleEndian(sample);
                    int maximum = BinaryPrimitives.ReadInt32LittleEndian(sample[16..]);
                    int used = BinaryPrimitives.ReadInt32LittleEndian(sample[20..]);
                    int maximumChunks = BinaryPrimitives.ReadInt32LittleEndian(sample[24..]);
                    int usedChunks = BinaryPrimitives.ReadInt32LittleEndian(sample[28..]);
                    if (maximumChunks is >= 1 and <= MaximumChunks && maximum == maximumChunks * PerChunk
                        && used >= ProbeSlots && used <= maximum && usedChunks == (used + PerChunk - 1) / PerChunk
                        && BoundedReader.Pointer(chunks))
                    {
                        if (objectTables.Count < MaximumRoots)
                            objectTables.Add((address, chunks, used));
                    }
                }
            }
        }

        Unreal427Runtime? result = null;
        foreach (var (address, chunks, count) in objectTables)
        {
            ulong first = reader.Q(chunks);
            if (!BoundedReader.Pointer(first)) continue;
            foreach (int stride in ItemStrides)
            {
                if (reader.Raw(first, stride * ProbeSlots) is not { } items) continue;
                foreach (var names in namePools)
                {
                    if (!MatchesObjects(reader, names, items, stride)) continue;
                    if (result != null) return null;
                    result = new(names, address, stride, count, data, image.Address, image.Address + (ulong)image.Length);
                }
            }
        }
        return source.IsAlive ? result : null;
    }

    static bool MatchesObjects(BoundedReader reader, Unreal427Names names, byte[] items, int stride)
    {
        int matches = 0;
        var distinctNames = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < ProbeSlots; index++)
        {
            ulong address = BoundedReader.U64(items, index * stride);
            if (address == 0) continue;
            if (!BoundedReader.Pointer(address) || reader.Read(address, names.CasePreserving ? 36 : 32) is not { } obj
                || BoundedReader.U32(obj, 12) != (uint)index || !BoundedReader.Pointer(BoundedReader.U64(obj, 16))
                || names.Resolve(reader, BoundedReader.U32(obj, 24)) is not { } name)
                return false;
            distinctNames.Add(name);
            matches++;
        }
        return matches >= 12 && distinctNames.Count >= 8;
    }

    static IReadOnlyList<MemoryRegion> ImageData(ModuleInfo image)
    {
        if (!BoundedReader.Pointer(image.Address) || image.Length <= 0 || !Path.IsPathFullyQualified(image.Path)) return [];
        try
        {
            using var file = File.OpenRead(image.Path);
            using var pe = new PEReader(file);
            var headers = pe.PEHeaders;
            if (headers.CoffHeader.Machine != Machine.Amd64 || headers.PEHeader is not { Magic: PEMagic.PE32Plus } optional
                || optional.SizeOfImage != image.Length || headers.SectionHeaders.Length is < 1 or > 96)
                return [];
            var spans = new List<MemoryRegion>();
            int remaining = ImageBytes;
            foreach (var section in headers.SectionHeaders)
            {
                const SectionCharacteristics data = SectionCharacteristics.MemRead | SectionCharacteristics.MemWrite;
                var access = section.SectionCharacteristics;
                if ((access & data) != data || (access & SectionCharacteristics.MemExecute) != 0 || section.VirtualSize < 32)
                    continue;
                if (section.VirtualAddress <= 0 || (long)section.VirtualAddress + section.VirtualSize > image.Length)
                    return [];
                if (remaining < 32) break;
                int take = Math.Min(section.VirtualSize, remaining);
                remaining -= take;
                spans.Add(new(image.Address + (uint)section.VirtualAddress, take));
            }
            return spans;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return [];
        }
    }
}

internal sealed record Unreal427Names(ulong Pool, int CurrentBlock, int CurrentBytes, bool CasePreserving)
{
    internal const int MaximumBlocks = 8192;
    const int BlockEntryBits = 16;
    const int MaximumNameLength = 256;
    static readonly byte[][] BuiltIns = ["None"u8.ToArray(), "ByteProperty"u8.ToArray(), "IntProperty"u8.ToArray()];

    internal static int EntryStride(bool casePreserving) => casePreserving ? 4 : 2;
    static int HeaderOffset(bool casePreserving) => casePreserving ? 4 : 0;
    static int Length(ushort header, bool casePreserving) => header >> (casePreserving ? 1 : 6);

    internal Unreal427Names? Refresh(BoundedReader reader)
    {
        if (reader.Read(Pool + 8, 8) is not { } bounds) return null;
        int block = BitConverter.ToInt32(bounds);
        int bytes = BitConverter.ToInt32(bounds, 4);
        int stride = EntryStride(CasePreserving);
        if (block < CurrentBlock || block >= MaximumBlocks || bytes < 0 || bytes > stride << BlockEntryBits
            || bytes % stride != 0 || block == CurrentBlock && bytes < CurrentBytes)
            return null;
        return this with { CurrentBlock = block, CurrentBytes = bytes };
    }

    internal static bool? MatchPrefix(BoundedReader reader, ulong block)
    {
        if (reader.Raw(block, 64) is not { } sample) return null;
        if (Matches(sample, false)) return false;
        return Matches(sample, true) ? true : null;

        static bool Matches(byte[] bytes, bool preserving)
        {
            int offset = 0, stride = EntryStride(preserving);
            foreach (byte[] name in BuiltIns)
            {
                int header = offset + HeaderOffset(preserving);
                int text = header + sizeof(ushort);
                ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(header));
                if ((tag & 1) != 0 || Length(tag, preserving) != name.Length
                    || !bytes.AsSpan(text, name.Length).SequenceEqual(name))
                    return false;
                offset = (text + name.Length + stride - 1) & -stride;
            }
            return true;
        }
    }

    internal string? Resolve(BoundedReader reader, uint id)
    {
        uint block = id >> BlockEntryBits;
        if (block > CurrentBlock) return null;
        ulong origin = reader.Q(Pool + 16 + block * sizeof(ulong));
        if (!BoundedReader.Pointer(origin)) return null;
        int stride = EntryStride(CasePreserving);
        int available = block == CurrentBlock ? CurrentBytes : stride << BlockEntryBits;
        int offset = (int)(id & 65535) * stride + HeaderOffset(CasePreserving);
        if (offset > available - sizeof(ushort)) return null;
        ulong header = origin + (uint)offset;
        if (reader.Read(header, sizeof(ushort)) is not { } encoded) return null;
        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(encoded);
        int length = Length(tag, CasePreserving);
        bool wide = (tag & 1) != 0;
        int byteCount = length * (wide ? 2 : 1);
        if (length is < 1 or > MaximumNameLength || byteCount > available - offset - sizeof(ushort)
            || reader.Read(header + sizeof(ushort), byteCount) is not { } raw)
            return null;
        var name = (wide ? Encoding.Unicode : Encoding.Latin1).GetString(raw);
        return name.Any(char.IsControl) ? null : name;
    }
}
