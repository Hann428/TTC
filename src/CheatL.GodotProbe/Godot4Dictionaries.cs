// SPDX-License-Identifier: GPL-3.0-or-later
// Godot 4.3 x64 DictionaryPrivate and HashMap<Variant, Variant>.
using System.Text.Encodings.Web;
using System.Text.Json;
using CheatL.Core;
using static CheatL.GodotProbe.BoundedReader;
namespace CheatL.GodotProbe;

public sealed partial class Godot4Reader
{
    const int DictionaryHeaderSize = 64;
    const int MaxDictionaryEntries = 1024;
    const int MaxDictionaryFields = 96;
    const int MaxDictionariesPerObject = 32;
    static readonly int[] DictionaryCapacities = [5, 13, 23, 47, 97, 193, 389, 769, 1543, 3079];
    static readonly JsonSerializerOptions KeyJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    sealed record DictionaryCapture(string Member, IReadOnlySet<string>? Keys, string? ChildNumber = null,
        bool CaptureLocations = false)
    {
        public Dictionary<string, Godot4Storage> Locations { get; } = new(StringComparer.Ordinal);
        public IReadOnlyList<EngineAttribute>? Numbers { get; set; }
    }

    IReadOnlyList<EngineAttribute> ExpandDictionaries(Godot4Table table, EngineAttribute[] fields,
        ulong members, byte[] values, int stride, DictionaryCapture? capture,
        IDictionary<string, Godot4Storage>? directScalars, NumericCoverage? coverage, Godot4Storage? armedPin)
    {
        long startBytes = r.Bytes;
        double startMs = r.Watch.Elapsed.TotalMilliseconds;
        bool HasBudget() => r.Bytes - startBytes < 384 * 1024
            && r.Watch.Elapsed.TotalMilliseconds - startMs < 160;
        var parents = (EngineAttribute[])fields.Clone();
        var children = new List<EngineAttribute>();
        // Configuration dictionaries can be larger than the live state. Spend the
        // shared budget on possible live state first, without reordering the members.
        var dictionaryMembers = Enumerable.Range(0, fields.Length)
            .Where(i => fields[i].Type == "Dictionary" && (capture == null || fields[i].Name == capture.Member)
                && (armedPin == null || members + (ulong)(i * stride) == armedPin.DictionaryMemberAddress))
            .OrderBy(i => EngineFieldNames.IsNonLiveScope(fields[i].Name));
        var rootDictAddresses = new HashSet<ulong>();
        foreach (int idx in dictionaryMembers)
        {
            ulong addr = U64(values, idx * stride + 8);
            if (Pointer(addr)) rootDictAddresses.Add(addr);
        }
        int attempted = 0;
        foreach (int i in dictionaryMembers)
        {
            if (attempted++ >= MaxDictionariesPerObject || !HasBudget())
            {
                if (coverage != null) coverage.Limited = true;
                break;
            }
            int offset = i * stride;
            ulong address = U64(values, offset + 8);
            Dictionary<string, Godot4Storage>? locations = capture is {CaptureLocations:true} || directScalars != null
                ? new(StringComparer.Ordinal) : null;
            bool complete = capture is {Keys:null, CaptureLocations:false};
            var visited = new HashSet<ulong>(rootDictAddresses);
            visited.Remove(address);
            var entries = DictionaryScalars(table, fields[i].Name, address, stride, HasBudget, capture?.Keys, locations,
                complete, capture?.ChildNumber, coverage, armedPin, nestedDepth: 0, visitedDicts: visited);
            var memberAgain = r.Raw(members + (ulong)offset, stride);
            if (entries == null || memberAgain == null || !memberAgain.AsSpan().SequenceEqual(values.AsSpan(offset, stride)))
            {
                if (coverage != null) coverage.Limited = true;
                parents[i] = fields[i] with { Value = "字典（本次未能核验键值）" };
                continue;
            }
            children.AddRange(entries);
            parents[i] = fields[i] with { Value = $"字典（核验 {entries.Count} 个数值键）" };
            if (complete) capture!.Numbers = entries;
            if (locations != null)
            {
                var memberGuard = new Godot4MemoryGuard(members + (ulong)offset, memberAgain);
                foreach (var (key, storage) in locations)
                {
                    var pinned = storage with
                    {
                        DictionaryMemberAddress = memberGuard.Address,
                        ContextGuards = [..storage.ContextGuards!, memberGuard]
                    };
                    if (capture != null) capture.Locations.Add(key, pinned);
                    if (directScalars != null) directScalars.Add(storage.Field.Name, pinned);
                }
            }
        }
        // Preserve the ordinary members and prioritize likely core keys when
        // the bounded display cannot fit every numeric entry of this object.
        var expanded = parents.Concat(children.OrderByDescending(f => AdaptationHints.ReadLiveClue(f) switch
            {
                AdaptationHints.LiveClues.Money or AdaptationHints.LiveClues.Inventory => 2,
                AdaptationHints.LiveClues.None => 0,
                _ => 1
            })
            .Take(MaxDictionaryFields)).ToArray();
        if (coverage != null && children.Count > MaxDictionaryFields
            && children.Count(IsDictionaryNumber) > expanded.Skip(parents.Length).Count(IsDictionaryNumber))
            coverage.Limited = true;
        return expanded;
    }

    static bool IsDictionaryNumber(EngineAttribute field) => field.Type is "Int64" or "Float64";

    List<EngineAttribute>? DictionaryScalars(Godot4Table table, string parent, ulong address, int stride, Func<bool> hasBudget,
        IReadOnlySet<string>? captureKeys = null, IDictionary<string, Godot4Storage>? locations = null,
        bool complete = false, string? childNumber = null, NumericCoverage? coverage = null, Godot4Storage? armedPin = null,
        int nestedDepth = 0, HashSet<ulong>? visitedDicts = null)
    {
        if (!Pointer(address) || r.Raw(address, DictionaryHeaderSize) is not { } header || U32(header) == 0)
            return null;
        visitedDicts ??= new HashSet<ulong>();
        if (!visitedDicts.Add(address))
            return null;
        ulong elements = U64(header, 24), hashes = U64(header, 32);
        ulong head = U64(header, 40), tail = U64(header, 48);
        uint capacityIndex = U32(header, 56), count = U32(header, 60);
        if (capacityIndex >= DictionaryCapacities.Length || count > MaxDictionaryEntries)
            return null;
        int capacity = DictionaryCapacities[capacityIndex];
        if (count * 4 > capacity * 3 || (count == 0 && (head != 0 || tail != 0)))
            return null;
        if (elements == 0 && hashes == 0 && count == 0)
            return Stable(address + 16, header.AsSpan(16)) ? [] : null;
        if (!Pointer(elements) || !Pointer(hashes)
            || r.Raw(elements, capacity * 8) is not { } slots
            || r.Raw(hashes, capacity * 4) is not { } tags)
            return null;
        var remaining = new HashSet<ulong>();
        for (int slot = 0; slot < capacity; slot++)
        {
            if (U32(tags, slot * 4) == 0) continue;
            ulong node = U64(slots, slot * 8);
            if (!Pointer(node) || !remaining.Add(node)) return null;
        }
        if (remaining.Count != count) return null;

        var topology = new List<(ulong Address, byte[] Bytes)>();
        var candidates = new List<(ulong Address, byte[] Bytes, string Key, EngineAttribute Field, Godot4Storage? Child)>();
        var nestedEntries = new List<(ulong Address, byte[] Bytes, string Key, EngineAttribute Field, Godot4Storage? Child)>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var otherTextKeys = new List<byte[]>();
        int expandedSubDicts = 0;
        ulong current = head, previous = 0;
        for (int i = 0; i < count; i++)
        {
            if (!hasBudget() || !remaining.Remove(current) || r.Raw(current, 16 + 2 * stride) is not { } item
                || U64(item, 8) != previous || U32(item, 16) >= 39 || U32(item, 16 + stride) >= 39)
                return null;
            topology.Add((current, item));
            uint valueTag = U32(item, 16 + stride);
            bool scalar = valueTag is 2 or 3 || (valueTag == 1 && !complete && childNumber == null);
            bool nestedNamed = childNumber != null && valueTag == 27;
            ulong nestedSubAddr = valueTag == 27 ? U64(item, 24 + stride) : 0;
            bool nestedGeneric = childNumber == null && !complete && nestedDepth < 2 && count <= 32
                && !EngineFieldNames.IsNonLiveScope(parent)
                && valueTag == 27 && expandedSubDicts < 16
                && Pointer(nestedSubAddr) && !visitedDicts.Contains(nestedSubAddr);
            bool nested = nestedNamed || nestedGeneric;
            if (!scalar && !nested && !complete && locations != null && U32(item, 16) is (4 or 21))
                otherTextKeys.Add(item);
            string? key = scalar || nested || complete ? ReadDictionaryKey(item) : null;
            if (coverage != null && valueTag is (2 or 3) && string.IsNullOrEmpty(key)) coverage.Limited = true;
            if (key is { Length: > 0 })
            {
                if (!keys.Add(key)) return null;
                EngineAttribute? field = null;
                Godot4Storage? childStorage = null;
                if (childNumber is { } childName && nestedNamed)
                {
                    var childLocations = locations != null && (captureKeys == null || captureKeys.Contains(key))
                        ? new Dictionary<string, Godot4Storage>(StringComparer.Ordinal) : null;
                    var childKeys = childLocations == null ? null : new HashSet<string>(StringComparer.Ordinal) { childName };
                    var child = DictionaryScalars(table, "", U64(item, 24 + stride), stride, hasBudget, childKeys, childLocations, nestedDepth: nestedDepth + 1, visitedDicts: visitedDicts);
                    var cost = child?.SingleOrDefault(f => f.Name == DictionaryPath("", childName));
                    if (cost != null) field = cost with {Name = DictionaryPath(parent, key), SourceName = key};
                    if (child != null && childLocations != null) childLocations.TryGetValue(childName, out childStorage);
                }
                else if (nestedGeneric)
                {
                    expandedSubDicts++;
                    string subParent = DictionaryPath(parent, key);
                    var subLocations = locations != null ? new Dictionary<string, Godot4Storage>(StringComparer.Ordinal) : null;
                    var subList = DictionaryScalars(table, subParent, nestedSubAddr, stride, hasBudget,
                        captureKeys: null, locations: subLocations, complete: false, childNumber: null,
                        coverage: null, armedPin: armedPin, nestedDepth: nestedDepth + 1, visitedDicts: visitedDicts);
                    if (subList is { Count: > 0 })
                    {
                        foreach (var subField in subList.Take(16))
                        {
                            Godot4Storage? subStore = null;
                            if (subLocations != null)
                            {
                                subStore = subLocations.Values.FirstOrDefault(s => string.Equals(s.Field.Name, subField.Name, StringComparison.Ordinal));
                            }
                            nestedEntries.Add((current, item, key, subField, subStore));
                        }
                    }
                }
                else if (childNumber == null && scalar)
                {
                    field = Value(table, DictionaryPath(parent, key), item, 16 + stride);
                    if (coverage != null && field == null && valueTag is (2 or 3)) coverage.Limited = true;
                    if (complete && field != null) field = field with {SourceName = key};
                }
                if (field != null)
                    candidates.Add((current, item, key, field with { Label = "待判断 · " + key,
                        Note = "Godot 4 字典标量键 · 字段路径、类型和存储已核对；游戏含义待确认" }, childStorage));
            }
            previous = current;
            current = U64(item);
        }
        if (current != 0 || previous != tail) return null;

        // Numeric locations must reject duplicate textual keys even when an alias
        // points to a nonnumeric value. A dictionary without candidates has no
        // target to disambiguate.
        if (candidates.Count > 0 || nestedEntries.Count > 0)
            foreach (var item in otherTextKeys)
            {
                if (!hasBudget()) return null;
                if (ReadDictionaryKey(item) is { Length: > 0 } key && !keys.Add(key)) return null;
            }

        var result = new List<EngineAttribute>();
        var headerGuard = new Godot4MemoryGuard(address + 16, header.AsSpan(16).ToArray());
        foreach (var entry in nestedEntries)
        {
            if (armedPin != null && entry.Field.Name != armedPin.Field.Name) continue;
            if (!hasBudget()) return null;
            var before = entry.Bytes.AsSpan(16);
            var after = r.Raw(entry.Address + 16, before.Length);
            if (after == null || !before.SequenceEqual(after) || ReadDictionaryKey(entry.Bytes) != entry.Key)
                continue;
            result.Add(entry.Field);
            if (locations != null && entry.Child is { } subChild)
            {
                var parentGuard = new Godot4MemoryGuard(entry.Address + 16, entry.Bytes.AsSpan(16).ToArray());
                locations.TryAdd(entry.Field.Name, subChild with
                {
                    Field = entry.Field,
                    ContextGuards = [..subChild.ContextGuards!, parentGuard, headerGuard]
                });
            }
        }
        foreach (var entry in candidates)
        {
            // The entire dictionary still participates in reachability and alias
            // checks. Only the explicitly armed field needs a second value read.
            if (armedPin != null && entry.Field.Name != armedPin.Field.Name) continue;
            if (!hasBudget()) return null;
            var before = entry.Bytes.AsSpan(16);
            var after = r.Raw(entry.Address + 16, before.Length);
            bool stable = after != null && before.SequenceEqual(after);
            int payload = stride + 8;
            // An armed pulse may report a race only for its pinned numeric payload.
            // Return the sample with its guards so the caller first checks ownership.
            bool raced = !stable && after != null && armedPin != null
                && IsDictionaryNumber(entry.Field) && entry.Field.Type == armedPin.Field.Type
                && entry.Field.Name == armedPin.Field.Name && entry.Address + 16 + (ulong)payload == armedPin.Address
                && entry.Address + 16 == armedPin.GuardAddress && armedPin.GuardBytes is { } expectedGuard
                && before[..payload].SequenceEqual(expectedGuard) && before[..payload].SequenceEqual(after.AsSpan(0, payload))
                && before[(payload + 8)..].SequenceEqual(after.AsSpan(payload + 8))
                && (entry.Field.Type == "Int64" || double.IsFinite(BitConverter.ToDouble(after, payload)));
            if ((stable || raced) && ReadDictionaryKey(entry.Bytes) == entry.Key)
            {
                result.Add(entry.Field);
                if (locations != null && (captureKeys == null || captureKeys.Contains(entry.Key)))
                {
                    if (entry.Child is {} child)
                    {
                        var parentGuard = new Godot4MemoryGuard(entry.Address + 16, entry.Bytes.AsSpan(16).ToArray());
                        locations.Add(entry.Key, child with
                        {
                            Field = entry.Field,
                            ContextGuards = [..child.ContextGuards!, parentGuard, headerGuard]
                        });
                        continue;
                    }
                    if (childNumber != null) continue;
                    int valueOffset = 16 + stride;
                    locations.Add(entry.Key, new(entry.Address + (ulong)valueOffset + 8,
                        entry.Bytes.AsSpan(valueOffset + 8, entry.Field.Type == "Bool" ? 1 : 8).ToArray(), entry.Field,
                        entry.Address + 16, entry.Bytes.AsSpan(16, stride + 8).ToArray(), ContextGuards: [headerGuard])
                        { ValueChangedDuringRead = raced });
                }
            }
            else if (coverage != null && IsDictionaryNumber(entry.Field)) coverage.Limited = true;
        }
        foreach (var (node, bytes) in topology)
        {
            if (!hasBudget() || !Stable(node, bytes.AsSpan(0, 16 + stride))) return null;
        }
        return (!complete || result.Count == count) && Stable(elements, slots) && Stable(hashes, tags)
            && Stable(address + 16, header.AsSpan(16)) ? result : null;
    }

    static string DictionaryPath(string parent, string key)
        => parent + "[" + JsonSerializer.Serialize(key, KeyJson) + "]";

    string? ReadDictionaryKey(byte[] item) => U32(item, 16) switch
    {
        4 => Text(U64(item, 24), 128),
        21 => Name(U64(item, 24)),
        _ => null
    };

    bool Stable(ulong address, ReadOnlySpan<byte> before)
        => r.Raw(address, before.Length) is { } after && before.SequenceEqual(after);
}
