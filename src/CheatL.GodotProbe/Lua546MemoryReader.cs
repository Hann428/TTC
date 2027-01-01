// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers;
using System.Numerics;
using System.Text;

namespace CheatL.GodotProbe;

// Lua 5.4.6 default Win64 ABI. The owned host checks this layout with the C headers.
internal sealed class Lua546MemoryReader(BoundedReader reader)
{
    internal const int StateGlobal = 24, GlobalRegistry = 64, GlobalSeed = 96, GlobalMainThread = 264, ObjectTag = 8;
    internal const int ValueTag = 8, ValueSize = 16;
    internal const int TableFlags = 10, TableNodeSizeLog = 11, TableArrayLimit = 12;
    internal const int TableArray = 16, TableNode = 24, TableLastFree = 32;
    internal const int NodeSize = 24, NodeKeyTag = 9, NodeNext = 12, NodeKeyValue = 16;
    internal const int StringShortLength = 11, StringLongLength = 16, StringData = 24;
    internal const byte TableTag = 0x45, ThreadTag = 0x48;
    internal const byte ShortStringTag = 0x44, LongStringTag = 0x54, IntegerTag = 3, FloatTag = 0x13;
    internal const byte TrueTag = 0x11;
    const byte Collectable = 0x40, ArrayLimitIsHint = 0x80;
    const int MaxNodeSizeLog = 13;
    const int MaxShortStringBytes = 40, MaxHashLinks = 64;
    const int MaxNameCharacters = 64, MaxNameBytes = 4 * MaxNameCharacters;
    static readonly UTF8Encoding ExactUtf8 = new(false, true);
    uint? seed;

    internal ulong Globals(ulong mainState)
    {
        if (Read(Pointer(mainState) + ObjectTag, 1)[0] != (ThreadTag & ~Collectable))
            throw new InvalidDataException("Lua state has the wrong object type.");
        byte[] globalPointer = reader.Raw(mainState + StateGlobal, sizeof(ulong))
            ?? throw new InvalidDataException("Lua global state is unavailable.");
        ulong global = Pointer(BoundedReader.U64(globalPointer));
        if (BoundedReader.U64(Read(global + GlobalMainThread, sizeof(ulong))) != mainState)
            throw new InvalidDataException("Lua global state did not identify this main thread.");
        Table registry = TableAt(ValueAt(global + GlobalRegistry).TableAddress());
        var thread = ArrayValue(registry, 1);
        if (thread.Tag != ThreadTag || thread.Payload != mainState)
            throw new InvalidDataException("Lua registry did not identify this main thread.");
        ulong globals = ArrayValue(registry, 2).TableAddress();
        seed = BoundedReader.U32(Read(global + GlobalSeed, sizeof(uint)));
        return globals;
    }

    internal Value Field(ulong address, string name) => Fields(address, name)[name];

    internal Dictionary<string, Value> Fields(ulong address, params string[] names)
    {
        var table = TableAt(address);
        return names.ToDictionary(name => name, name => NamedEntry(table, name), StringComparer.Ordinal);
    }

    internal NumericStorage? FindNumericStorage(ulong table, string name)
    {
        var layout = TableAt(table);
        if (NamedNode(layout, name) is not { } slot) return null;
        Value value = Decode(slot.Bytes);
        return value.Tag is IntegerTag or FloatTag ? new(slot.Address, layout.Nodes, value, slot.Bytes) : null;
    }

    internal Godot4MemoryGuard? TableLinkGuard(ulong parent, string name, ulong child)
    {
        var table = TableAt(parent);
        return NamedNode(table, name) is { } slot && Decode(slot.Bytes) == new Value(TableTag, child)
            ? new(slot.Address, slot.Bytes) : null;
    }

    internal IReadOnlyList<Godot4MemoryGuard>? EmptyTableGuards(ulong address, int maximumSlots)
    {
        var table = TableAt(address, out var header);
        if (table.ArrayLength + table.NodeCount > maximumSlots) return null;
        var guards = new List<Godot4MemoryGuard> { new(address + TableFlags, header[TableFlags..]) };
        return Check(table.Array, (int)table.ArrayLength, ValueSize) && Check(table.Nodes, table.NodeCount, NodeSize)
            ? guards : null;

        bool Check(ulong start, int count, int stride)
        {
            if (count == 0) return true;
            byte[] slots = Read(start, count * stride);
            for (int offset = 0; offset < slots.Length; offset += stride)
                if (!Decode(slots.AsSpan(offset, stride)).IsNil) return false;
            guards.Add(new(start, slots));
            return true;
        }
    }

    Value NamedEntry(Table table, string name) =>
        NamedNode(table, name) is { } slot ? Decode(slot.Bytes) : default;

    HashNode? NamedNode(Table table, string name)
    {
        if (table.NodeCount == 0) return null;
        byte[] keyBytes;
        try { keyBytes = ExactUtf8.GetBytes(name); }
        catch (EncoderFallbackException error)
        {
            throw new InvalidDataException("Lua short string lookup requires a valid UTF-8 key.", error);
        }
        if (keyBytes.Length is 0 or > MaxShortStringBytes)
            throw new InvalidDataException("Named lookup requires a supported Lua short string.");
        uint hash = (seed ?? throw new InvalidDataException("Lua main thread was not verified.")) ^ (uint)keyBytes.Length;
        for (int index = keyBytes.Length - 1; index >= 0; index--)
            hash ^= unchecked((hash << 5) + (hash >> 2) + keyBytes[index]);
        return FindHashNode(table, (int)(hash & (uint)(table.NodeCount - 1)), node =>
        {
            if (node[NodeKeyTag] != ShortStringTag) return false;
            var key = new Value(ShortStringTag, BoundedReader.U64(node, NodeKeyValue));
            var (address, length) = StringHeader(key);
            return length == (ulong)keyBytes.Length
                && Read(address + StringData, keyBytes.Length).AsSpan().SequenceEqual(keyBytes);
        });
    }

    internal Value IntegerEntry(ulong address, long index)
    {
        Table table = TableAt(address);
        if (index > 0 && index <= table.ArrayLength) return ArrayValue(table, index);
        if (table.NodeCount == 0) return default;
        ulong key = unchecked((ulong)index);
        int bucket = (int)(key % (uint)((table.NodeCount - 1) | 1));
        return HashValue(table, bucket, node => node[NodeKeyTag] == IntegerTag
            && BoundedReader.U64(node, NodeKeyValue) == key);
    }

    internal Value TableKeyEntry(ulong address, ulong keyAddress)
    {
        Table table = TableAt(address);
        if (table.NodeCount == 0) return default;
        ulong key = Pointer(keyAddress);
        int bucket = (int)(unchecked((uint)key) % (uint)((table.NodeCount - 1) | 1));
        return HashValue(table, bucket, node => node[NodeKeyTag] == TableTag
            && BoundedReader.U64(node, NodeKeyValue) == key);
    }

    internal IReadOnlyList<Value> Values(ulong address, int maximumSlots)
    {
        var table = TableAt(address);
        if (maximumSlots is < 1 or > 256 || table.ArrayLength + table.NodeCount > maximumSlots)
            throw new InvalidDataException("Lua table exceeds the enumeration bound.");
        // Lua pairs walks the array first and then occupied hash nodes in storage order.
        var values = new List<Value>();
        if (table.ArrayLength > 0) Append(Read(table.Array, (int)table.ArrayLength * ValueSize), ValueSize);
        if (table.NodeCount > 0) Append(Read(table.Nodes, table.NodeCount * NodeSize), NodeSize);
        return values;

        void Append(byte[] entries, int stride)
        {
            for (int offset = 0; offset < entries.Length; offset += stride)
            {
                Value value = Decode(entries.AsSpan(offset, stride));
                if (!value.IsNil) values.Add(value);
            }
        }
    }

    internal IReadOnlyList<ulong> IndexedTables(ulong address, int maximumSlots)
    {
        var table = TableAt(address);
        if (maximumSlots is < 1 or > 512 || table.ArrayLength + table.NodeCount > maximumSlots)
            throw new InvalidDataException("Lua index enumeration exceeds the read bound.");
        var result = new List<ulong>();
        if (table.ArrayLength > 0)
        {
            byte[] entries = Read(table.Array, (int)table.ArrayLength * ValueSize);
            for (int offset = 0; offset < entries.Length; offset += ValueSize)
                if (Decode(entries.AsSpan(offset, ValueSize)) is { Tag: TableTag } value)
                    result.Add(value.TableAddress());
        }
        if (table.NodeCount > 0)
        {
            byte[] entries = Read(table.Nodes, table.NodeCount * NodeSize);
            for (int offset = 0; offset < entries.Length; offset += NodeSize)
                if (entries[offset + NodeKeyTag] == IntegerTag
                    && Decode(entries.AsSpan(offset, NodeSize)) is { Tag: TableTag } value)
                    result.Add(value.TableAddress());
        }
        return result;
    }

    internal IReadOnlyList<(string Name, ulong Table)> NamedTables(ulong address, int maximumNodes)
        => NamedEntries(address, maximumNodes, includeScalars: false)
            .Select(entry => (entry.Name, entry.Value.TableAddress())).ToArray();

    internal IReadOnlyList<(string Name, Value Value)> NamedEntries(ulong address, int maximumNodes, bool includeScalars = true)
    {
        if (maximumNodes is < 1 or > (1 << MaxNodeSizeLog))
            throw new InvalidDataException("Lua hash enumeration bound is invalid.");
        var table = TableAt(address);
        if (table.NodeCount > maximumNodes)
            throw new InvalidDataException("Lua table exceeds the named enumeration bound.");
        if (table.NodeCount == 0) return [];

        var names = new HashSet<string>(StringComparer.Ordinal);
        var children = new List<(string Name, Value Value)>();
        byte[] nodes = Read(table.Nodes, table.NodeCount * NodeSize);
        for (int offset = 0; offset < nodes.Length; offset += NodeSize)
        {
            byte tag = nodes[offset + ValueTag];
            if ((tag != TableTag && (!includeScalars || tag is not (IntegerTag or FloatTag)))
                || nodes[offset + NodeKeyTag] is not (ShortStringTag or LongStringTag))
                continue;
            var key = new Value(nodes[offset + NodeKeyTag], BoundedReader.U64(nodes, offset + NodeKeyValue));
            string? name = Name(key);
            if (name is null) continue;
            if (!names.Add(name))
                throw new InvalidDataException("Lua table has duplicate named entries.");
            var value = Decode(nodes.AsSpan(offset, NodeSize));
            if (tag == TableTag) _ = value.TableAddress();
            children.Add((name, value));
        }
        return children.AsReadOnly();
    }

    Value HashValue(Table table, int bucket, Func<byte[], bool> matches) =>
        FindHashNode(table, bucket, matches) is { } slot ? Decode(slot.Bytes) : default;

    HashNode? FindHashNode(Table table, int bucket, Func<byte[], bool> matches)
    {
        long index = bucket;
        for (int visited = 0; visited < MaxHashLinks; visited++)
        {
            if (index < 0 || index >= table.NodeCount)
                throw new InvalidDataException("Lua hash link leaves its table.");
            ulong address = table.Nodes + (ulong)index * NodeSize;
            byte[] node = Read(address, NodeSize);
            if (!Decode(node).IsNil && matches(node)) return new(address, node);
            int next = BitConverter.ToInt32(node, NodeNext);
            if (next == 0) return null;
            index += next;
        }
        throw new InvalidDataException("Lua hash chain exceeds the read bound or contains a cycle.");
    }

    internal long SinglePlayerId(ulong address)
    {
        Table table = TableAt(address);
        if (table.ArrayLength != 1 || table.NodeCount != 0)
            throw new InvalidDataException("Expected one local player.");
        return ArrayValue(table, 1).Integer();
    }

    internal string? String(Value value, int expectedLength)
    {
        if (value.Tag is not (ShortStringTag or LongStringTag)) return null;
        var (address, length) = StringHeader(value);
        if (length != (ulong)expectedLength) return null;
        return Encoding.UTF8.GetString(Read(address + StringData, expectedLength));
    }

    string? Name(Value value)
    {
        var (address, length) = StringHeader(value);
        if (length > MaxNameBytes) return null;
        if (length == 0) return string.Empty;

        byte[] bytes = Read(address + StringData, (int)length);
        ReadOnlySpan<byte> remaining = bytes;
        for (int characters = 0; !remaining.IsEmpty; ++characters)
        {
            if (characters == MaxNameCharacters
                || Rune.DecodeFromUtf8(remaining, out _, out int consumed) != OperationStatus.Done)
                return null;
            remaining = remaining[consumed..];
        }
        return Encoding.UTF8.GetString(bytes);
    }

    (ulong Address, ulong Length) StringHeader(Value value)
    {
        ulong address = Pointer(value.Payload);
        var header = Read(address, StringData);
        if (header[ObjectTag] != (value.Tag & ~Collectable))
            throw new InvalidDataException("Lua string header is inconsistent.");
        ulong length = value.Tag == ShortStringTag ? header[StringShortLength] : BoundedReader.U64(header, StringLongLength);
        return (address, length);
    }

    Table TableAt(ulong address) => TableAt(address, out _);

    Table TableAt(ulong address, out byte[] header)
    {
        header = Read(Pointer(address), TableLastFree + sizeof(ulong));
        if (header[ObjectTag] != (TableTag & ~Collectable) || header[TableNodeSizeLog] > MaxNodeSizeLog)
            throw new InvalidDataException("Lua table layout is invalid or exceeds the read bound.");
        uint length = BoundedReader.U32(header, TableArrayLimit);
        if (length > 1U << 30) throw new InvalidDataException("Lua array layout is invalid.");
        if ((header[TableFlags] & ArrayLimitIsHint) != 0) length = BitOperations.RoundUpToPowerOf2(length);
        ulong array = BoundedReader.U64(header, TableArray);
        int nodeCount = BoundedReader.U64(header, TableLastFree) == 0 ? 0 : 1 << header[TableNodeSizeLog];
        ulong nodes = BoundedReader.U64(header, TableNode);
        return new(length, length > 0 ? Pointer(array) : 0, nodeCount, nodeCount > 0 ? Pointer(nodes) : 0);
    }

    Value ArrayValue(Table table, long index) => index > 0 && index <= table.ArrayLength
        ? ValueAt(table.Array + (ulong)(index - 1) * ValueSize) : default;

    Value ValueAt(ulong address) => Decode(Read(address, ValueSize));

    byte[] Read(ulong address, int size) => reader.Raw(address, size)
        ?? throw new InvalidDataException("Lua memory was not readable.");

    static Value Decode(ReadOnlySpan<byte> bytes) => new(bytes[ValueTag], BitConverter.ToUInt64(bytes));

    static ulong Pointer(ulong address) => BoundedReader.Pointer(address)
        ? address : throw new InvalidDataException("Lua object pointer is invalid.");

    readonly record struct Table(uint ArrayLength, ulong Array, int NodeCount, ulong Nodes);
    readonly record struct HashNode(ulong Address, byte[] Bytes);

    // The full hash node includes the numeric tag, exact key reference, and chain link.
    internal sealed record NumericStorage(ulong Address, ulong NodeArray, Value Value, byte[] NodeBytes);

    internal readonly record struct Value(byte Tag, ulong Payload)
    {
        internal bool IsNil => (Tag & 0x0f) == 0;

        internal ulong TableAddress() => Tag == TableTag
            ? Pointer(Payload) : throw new InvalidDataException("Expected a Lua table.");

        internal long Integer() => Tag == IntegerTag
            ? (long)Payload : throw new InvalidDataException("Expected a Lua integer.");

        internal double Number() => Tag switch
        {
            IntegerTag => (long)Payload,
            FloatTag => BitConverter.Int64BitsToDouble((long)Payload),
            _ => throw new InvalidDataException("Expected a Lua number.")
        };
    }
}
