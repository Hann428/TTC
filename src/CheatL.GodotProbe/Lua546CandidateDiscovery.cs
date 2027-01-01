// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core;

namespace CheatL.GodotProbe;

internal enum Lua546DiscoveryStatus { None, Unique, Ambiguous, Incomplete }

internal sealed record Lua546DiscoveryLimits(
    long MaximumBytes = 1L << 20, double MaximumSeconds = 2, int MaximumRootSlots = 4096,
    int MaximumPointers = 1024, int MaximumNativeDepth = 3, int NativeObjectPrefixBytes = 128,
    int MaximumStateChecks = 32);

internal readonly record struct Lua546RootLink(ulong Slot, ulong Value);

internal sealed record Lua546Candidate(ulong MainState, ulong Globals, ulong RootSlot, int NativeDepth,
    IReadOnlyList<Lua546RootLink> RootPath)
{
    internal bool IsRooted(BoundedReader reader) =>
        RootPath.Count > 0 && RootPath.All(link =>
            reader.Raw(link.Slot, sizeof(ulong)) is { } slot && BoundedReader.U64(slot) == link.Value);
}

internal sealed record Lua546DiscoveryResult(
    Lua546DiscoveryStatus Status, IReadOnlyList<Lua546Candidate> Candidates, long ReadBytes,
    int VisitedPointers, int StateChecks, string? IncompleteReason)
{
    internal Lua546Candidate? Unique => Status == Lua546DiscoveryStatus.Unique ? Candidates[0] : null;
}

internal static class Lua546CandidateDiscovery
{
    const int Word = sizeof(ulong);
    const int MaximumSpans = 128;
    const int RootChunkBytes = 16 * 1024;
    const ulong UserAddressEnd = 0x800000000000;
    const byte ThreadObjectTag = Lua546MemoryReader.ThreadTag & ~0x40;
    const byte TableObjectTag = Lua546MemoryReader.TableTag & ~0x40;

    sealed record Edge(ulong Address, ulong Slot, Edge? Parent)
    {
        internal ulong RootSlot => Parent?.RootSlot ?? Slot;
        internal int NativeDepth => Parent is null ? 0 : Parent.NativeDepth + 1;
    }

    // The caller supplies section-verified module slots and read-only vtable spans for Win64.
    // Uniqueness applies only within these ranges and prefix/depth bounds. It says nothing about player ownership.
    internal static Lua546DiscoveryResult Discover(IMemorySource source, IReadOnlyList<MemoryRegion> moduleRootSlots,
        IReadOnlyList<MemoryRegion> nativeVtableSpans, Lua546DiscoveryLimits? limits = null,
        IReadOnlyList<MemoryRegion>? nativeCodeSpans = null)
    {
        limits ??= new();
        ValidateLimits(limits);
        var rootSlots = CheckedRanges(moduleRootSlots);
        var vtableSpans = CheckedRanges(nativeVtableSpans);
        var codeSpans = nativeCodeSpans is null ? null : CheckedRanges(nativeCodeSpans);
        if (rootSlots.Any(root => vtableSpans.Any(table => Overlaps(root, table))))
            throw new ArgumentException("Root slots and vtable spans must be disjoint.");

        using var readOnly = new ReadOnlySource(source);
        var reader = new BoundedReader(readOnly, limits.MaximumBytes, limits.MaximumSeconds);
        var lua = new Lua546MemoryReader(reader);
        var candidates = new List<Lua546Candidate>();
        var pending = new Queue<Edge>();
        var scheduled = new HashSet<ulong>();
        var vtables = new Dictionary<ulong, bool>();
        string? reason = null;
        int visited = 0, stateChecks = 0;

        if (rootSlots.Sum(range => (long)range.Length / Word) > limits.MaximumRootSlots)
            return Incomplete("Root-slot budget exhausted.");

        try
        {
            if (!source.IsAlive) return Incomplete("Memory source is no longer available.");
            foreach (var range in rootSlots)
            {
                for (int chunkOffset = 0; chunkOffset < range.Length; chunkOffset += RootChunkBytes)
                {
                    ulong chunkAddress = range.Address + (ulong)chunkOffset;
                    int count = Math.Min(RootChunkBytes, range.Length - chunkOffset);
                    var slots = reader.Raw(chunkAddress, count);
                    if (slots is null)
                    {
                        reason ??= "A supplied module root span was unreadable.";
                        continue;
                    }

                    for (int offset = 0; offset < slots.Length; offset += Word)
                    {
                        ulong rootSlot = chunkAddress + (ulong)offset;
                        if (!Enqueue(BoundedReader.U64(slots, offset), rootSlot, null))
                            return Incomplete("Pointer budget exhausted.");
                    }
                }
            }

            while (pending.TryDequeue(out var edge))
            {
                ++visited;
                var header = reader.Raw(edge.Address, Lua546MemoryReader.ObjectTag + 1);
                // A word resembling an address supplies no object evidence if it has no readable header.
                if (header is null) continue;

                if (header[Lua546MemoryReader.ObjectTag] == ThreadObjectTag)
                {
                    if (stateChecks == limits.MaximumStateChecks)
                        return Incomplete("Lua-state proof budget exhausted.");
                    ++stateChecks;
                    CheckState(edge);
                }

                ulong vtable = BoundedReader.U64(header);
                if (edge.NativeDepth >= limits.MaximumNativeDepth || !IsNativeVtable(vtable))
                    continue;

                var fields = reader.Raw(edge.Address, limits.NativeObjectPrefixBytes);
                if (fields is null)
                {
                    reason ??= "A native object prefix was unreadable.";
                    continue;
                }
                if (BoundedReader.U64(fields) != vtable)
                {
                    reason ??= "A native object prefix changed during discovery.";
                    continue;
                }

                for (int offset = Word; offset < fields.Length; offset += Word)
                {
                    if (!Enqueue(BoundedReader.U64(fields, offset), edge.Address + (ulong)offset, edge))
                        return Incomplete("Pointer budget exhausted.");
                }
            }

            if (reader.Watch.Elapsed.TotalSeconds > limits.MaximumSeconds)
                return Incomplete("Time budget exhausted.");
            if (!source.IsAlive) return Incomplete("Memory source is no longer available.");
        }
        catch (TimeoutException)
        {
            return Incomplete("Byte or time budget exhausted.");
        }
        catch (ObjectDisposedException)
        {
            return Incomplete("Memory source is no longer available.");
        }
        catch (IOException)
        {
            return Incomplete("Memory source could not complete discovery.");
        }

        if (reason is not null) return Incomplete(reason);
        var status = candidates.Count switch
        {
            0 => Lua546DiscoveryStatus.None,
            1 => Lua546DiscoveryStatus.Unique,
            _ => Lua546DiscoveryStatus.Ambiguous
        };
        return Result(status, null);

        Lua546DiscoveryResult Incomplete(string message) => Result(Lua546DiscoveryStatus.Incomplete, message);

        Lua546DiscoveryResult Result(Lua546DiscoveryStatus status, string? message) =>
            new(status, candidates.AsReadOnly(), reader.Bytes, visited, stateChecks, message);

        bool Enqueue(ulong address, ulong slot, Edge? parent)
        {
            if (!BoundedReader.Pointer(address) || scheduled.Contains(address)) return true;
            if (scheduled.Count == limits.MaximumPointers) return false;
            scheduled.Add(address);
            pending.Enqueue(new(address, slot, parent));
            return true;
        }

        bool IsNativeVtable(ulong address)
        {
            if (!BoundedReader.Pointer(address) || !vtableSpans.Any(span => ContainsWord(span, address)))
                return false;
            if (vtables.TryGetValue(address, out bool valid)) return valid;

            var entry = reader.Raw(address, Word);
            if (entry is null) reason ??= "A scoped vtable entry was unreadable.";
            // Win64 function entry points may be unaligned.
            ulong function = entry is null ? 0 : BoundedReader.U64(entry);
            valid = function is >= 0x10000 and < UserAddressEnd
                && (codeSpans is null || codeSpans.Any(span => function >= span.Address && function < End(span)));
            vtables.Add(address, valid);
            return valid;
        }

        void CheckState(Edge edge)
        {
            bool firstProof = false;
            try
            {
                ulong globals = lua.Globals(edge.Address);
                if (!IsGlobalsTable(globals)) return;
                firstProof = true;
                var path = new List<Lua546RootLink>();
                for (Edge? link = edge; link is not null; link = link.Parent)
                    path.Add(new(link.Slot, link.Address));
                var candidate = new Lua546Candidate(edge.Address, globals, edge.RootSlot, edge.NativeDepth, path.AsReadOnly());
                if (lua.Globals(edge.Address) == globals && IsGlobalsTable(globals) && candidate.IsRooted(reader))
                    candidates.Add(candidate);
                else
                    reason ??= "A Lua-state proof changed during discovery.";
            }
            catch (InvalidDataException)
            {
                if (firstProof) reason ??= "A Lua-state proof changed during discovery.";
            }
        }

        bool IsGlobalsTable(ulong address)
        {
            var tag = reader.Raw(address + Lua546MemoryReader.ObjectTag, 1);
            if (tag is null) reason ??= "A Lua globals header was unreadable.";
            return tag is not null && tag[0] == TableObjectTag;
        }
    }

    static void ValidateLimits(Lua546DiscoveryLimits limits)
    {
        if (limits.MaximumBytes is < 1 or > 4L * 1048576
            || !double.IsFinite(limits.MaximumSeconds) || limits.MaximumSeconds is <= 0 or > 5
            || limits.MaximumRootSlots is < 1 or > 262144 || limits.MaximumPointers is < 1 or > 8192
            || limits.MaximumNativeDepth is < 0 or > 4 || limits.NativeObjectPrefixBytes is < 2 * Word or > 512
            || limits.NativeObjectPrefixBytes % Word != 0 || limits.MaximumStateChecks is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(limits));
    }

    static MemoryRegion[] CheckedRanges(IReadOnlyList<MemoryRegion> ranges)
    {
        if (ranges.Count > MaximumSpans) throw new ArgumentException("Too many module ranges.", nameof(ranges));
        var ordered = ranges.OrderBy(range => range.Address).ToArray();
        for (int i = 0; i < ordered.Length; ++i)
        {
            var range = ordered[i];
            if (!BoundedReader.Pointer(range.Address) || range.Length < Word || range.Length % Word != 0
                || (ulong)range.Length > UserAddressEnd - range.Address
                || (i > 0 && Overlaps(ordered[i - 1], range)))
                throw new ArgumentException("Module ranges must contain whole aligned words and must not overlap.", nameof(ranges));
        }
        return ordered;
    }

    static ulong End(MemoryRegion range) => range.Address + (ulong)range.Length;
    static bool Overlaps(MemoryRegion left, MemoryRegion right) => left.Address < End(right) && right.Address < End(left);
    static bool ContainsWord(MemoryRegion range, ulong address) => address >= range.Address && address <= End(range) - Word;

    // The parser receives a source that cannot write or enumerate process memory.
    sealed class ReadOnlySource(IMemorySource source) : IMemorySource
    {
        public int ProcessId => source.ProcessId;
        public long StartTicks => source.StartTicks;
        public string ExecutablePath => source.ExecutablePath;
        public bool IsAlive => source.IsAlive;
        public IReadOnlyList<ModuleInfo> Modules => source.Modules;
        public IEnumerable<MemoryRegion> Regions() => throw new NotSupportedException();

        public bool Read(ulong address, byte[] buffer, int count) => source.Read(address, buffer, count);

        public bool Write(ulong address, byte[] bytes) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
