// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe.Unity;

internal static partial class UnityMonoRuntimeDiscovery
{
    const byte MonoTypeString = 0x0E;
    const byte MonoTypePtr = 0x0F;

    /// <summary>
    /// Stores official element names discovered from parallel <c>*Settings/*Config</c> arrays
    /// (e.g. <c>Settings.Resources[i].Name</c>, <c>Settings.AnimalStats[i].Name</c>) so runtime
    /// indexed stat/resource arrays resolve exact official names with zero game hardcoding.
    /// </summary>
    internal sealed class MonoParallelNameCatalog
    {
        readonly Dictionary<string, string[]> byKey = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Dictionary<int, string>> byIdMap = new(StringComparer.OrdinalIgnoreCase);
        readonly List<MonoStringLocTableRef> locTables = [];
        readonly Dictionary<string, string> locResolved = new(StringComparer.Ordinal);
        bool locMaterialized;

        internal readonly record struct MonoStringLocTableRef(
            ulong EntriesPtr,
            int Count,
            int Stride,
            int HashOff,
            bool HashUnsigned,
            int KeyOff,
            int ValOff,
            int TextStrOff,
            bool ValIsDirectString);

        public void RegisterLocTable(MonoStringLocTableRef table)
        {
            if (locTables.Count < 4)
                locTables.Add(table);
        }

        public void ResolveLocalizedEntries(BoundedReader reader)
        {
            if (locMaterialized || locTables.Count == 0 || byIdMap.Count == 0)
                return;
            locMaterialized = true;

            // Collect only the distinct raw keys currently referenced by harvested ID->Name tables
            var wantedKeys = new HashSet<string>(StringComparer.Ordinal);
            var wantedLens = new HashSet<int>();
            foreach (var map in byIdMap.Values)
            {
                foreach (string rawName in map.Values)
                {
                    if (!string.IsNullOrWhiteSpace(rawName) && wantedKeys.Add(rawName))
                        wantedLens.Add(rawName.Length);
                }
            }
            if (wantedKeys.Count == 0) return;

            foreach (var tbl in locTables)
            {
                int scan = Math.Min(tbl.Count, 16384);
                int chunk = 512;
                for (int start = 0; start < scan && locResolved.Count < wantedKeys.Count; start += chunk)
                {
                    int take = Math.Min(chunk, scan - start);
                    byte[]? raw = reader.Raw(tbl.EntriesPtr + ManagedArrayDataOffset + (ulong)(start * tbl.Stride), take * tbl.Stride);
                    if (raw == null) break;

                    for (int i = 0; i < take && locResolved.Count < wantedKeys.Count; i++)
                    {
                        int bo = i * tbl.Stride;
                        if (tbl.HashOff >= 0 && !tbl.HashUnsigned
                            && BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(bo + tbl.HashOff, 4)) < 0)
                            continue;
                        ulong keyStrPtr = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(bo + tbl.KeyOff, 8));
                        if (!BoundedReader.Pointer(keyStrPtr)) continue;
                        if (!TryReadI32(reader, keyStrPtr + 0x10, out int kLen) || !wantedLens.Contains(kLen))
                            continue;
                        string? kStr = ReadMonoString(reader, keyStrPtr);
                        if (kStr == null || !wantedKeys.Contains(kStr) || locResolved.ContainsKey(kStr))
                            continue;

                        ulong valPtr = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(bo + tbl.ValOff, 8));
                        if (!BoundedReader.Pointer(valPtr)) continue;
                        string? display = null;
                        if (tbl.ValIsDirectString)
                        {
                            display = ReadMonoString(reader, valPtr);
                        }
                        else if (tbl.TextStrOff >= MonoObjectHeaderBytes
                            && TryReadU64(reader, valPtr + (uint)tbl.TextStrOff, out ulong textPtr))
                        {
                            display = ReadMonoString(reader, textPtr);
                        }
                        if (!string.IsNullOrWhiteSpace(display) && display.Length <= 48)
                            locResolved[kStr] = display.Trim();
                    }
                }
            }

            if (locResolved.Count == 0) return;
            foreach (var map in byIdMap.Values)
            {
                foreach (int id in map.Keys.ToArray())
                {
                    if (locResolved.TryGetValue(map[id], out string? localized))
                        map[id] = localized;
                }
            }
        }

        public void Register(string arrayFieldName, string[] names)
        {
            if (names.Length < 2) return;
            string norm = NormalizeKey(arrayFieldName);
            if (norm.Length == 0) return;
            if (!byKey.TryGetValue(norm, out var existing) || names.Length > existing.Length)
                byKey[norm] = names;
        }

        public void RegisterIdMap(string ownerClassName, string fieldName, Dictionary<int, string> idToName)
        {
            if (idToName.Count < 2) return;
            string norm = NormalizeKey(ownerClassName);
            if (norm.Length == 0) norm = NormalizeKey(fieldName);
            if (norm.Length == 0) return;
            if (!byIdMap.TryGetValue(norm, out var existing) || idToName.Count > existing.Count)
                byIdMap[norm] = idToName;
        }

        public string? TryResolveById(string runtimeFieldName, string ownerClassName, int id)
        {
            if (byIdMap.Count == 0) return null;
            string fNorm = NormalizeKey(runtimeFieldName);
            string oNorm = NormalizeKey(ownerClassName);
            bool wantsRes = fNorm is "res" or "resources" or "stock" or "goods" or "materials" or "items" or "grids" or "grid" or "slots"
                || fNorm.Contains("resource", StringComparison.Ordinal) || fNorm.Contains("grid", StringComparison.Ordinal)
                || oNorm.Contains("store", StringComparison.Ordinal) || oNorm.Contains("package", StringComparison.Ordinal)
                || oNorm.Contains("warehouse", StringComparison.Ordinal) || oNorm.Contains("storage", StringComparison.Ordinal)
                || oNorm.Contains("inventory", StringComparison.Ordinal) || oNorm.Contains("bag", StringComparison.Ordinal)
                || oNorm.Contains("delivery", StringComparison.Ordinal) || oNorm.Contains("resource", StringComparison.Ordinal);

            string? fallback = null;
            // Pass 1: exact item/resource/material/good tables take strict precedence over non-item foliage/tech/audio protos.
            foreach (var (k, map) in byIdMap)
            {
                if (!map.TryGetValue(id, out string? name) || string.IsNullOrWhiteSpace(name)) continue;
                bool isStrictItemOrResCfg = (k.Contains("item", StringComparison.Ordinal)
                    || k.Contains("resource", StringComparison.Ordinal)
                    || k.Contains("good", StringComparison.Ordinal)
                    || k.Contains("material", StringComparison.Ordinal)
                    || k.Contains("resconfig", StringComparison.Ordinal))
                    && !IsNonItemCatalogKey(k);
                if (wantsRes && isStrictItemOrResCfg) return name;
            }
            // Pass 2: owner/field match or clean fallback.
            foreach (var (k, map) in byIdMap)
            {
                if (IsNonItemCatalogKey(k)) continue;
                if (!map.TryGetValue(id, out string? name) || string.IsNullOrWhiteSpace(name)) continue;
                if (oNorm.Length >= 3 && k.Contains(oNorm, StringComparison.Ordinal)) return name;
                if (fNorm.Length >= 3 && k.Contains(fNorm, StringComparison.Ordinal)) return name;
                if (wantsRes && fallback == null) fallback = name;
            }
            return fallback;
        }

        static bool IsNonItemCatalogKey(string k) =>
            k.Contains("vege", StringComparison.Ordinal) || k.Contains("foliage", StringComparison.Ordinal)
            || k.Contains("vein", StringComparison.Ordinal) || k.Contains("theme", StringComparison.Ordinal)
            || k.Contains("recipe", StringComparison.Ordinal) || k.Contains("tech", StringComparison.Ordinal)
            || k.Contains("enemy", StringComparison.Ordinal) || k.Contains("monster", StringComparison.Ordinal)
            || k.Contains("audio", StringComparison.Ordinal) || k.Contains("sound", StringComparison.Ordinal)
            || k.Contains("midi", StringComparison.Ordinal) || k.Contains("model", StringComparison.Ordinal)
            || k.Contains("signal", StringComparison.Ordinal) || k.Contains("effect", StringComparison.Ordinal)
            || k.Contains("prompt", StringComparison.Ordinal) || k.Contains("tip", StringComparison.Ordinal)
            || k.Contains("tutorial", StringComparison.Ordinal) || k.Contains("achieve", StringComparison.Ordinal)
            || k.Contains("milestone", StringComparison.Ordinal) || k.Contains("journal", StringComparison.Ordinal)
            || k.Contains("goal", StringComparison.Ordinal) || k.Contains("message", StringComparison.Ordinal)
            || k.Contains("doodad", StringComparison.Ordinal) || k.Contains("fleet", StringComparison.Ordinal)
            || k.Contains("vehicle", StringComparison.Ordinal) || k.Contains("abnorm", StringComparison.Ordinal);

        public string? TryResolve(string runtimeFieldName, string ownerClassName, int index, int expectedLength)
        {
            if (index < 0) return null;
            string fNorm = NormalizeKey(runtimeFieldName);
            string oNorm = NormalizeKey(ownerClassName);

            // 1. Exact combined match (e.g. owner="Animal" + field="Stats" -> "animalstats")
            if (TryPick(oNorm + fNorm, index, expectedLength) is { } exactCombined) return exactCombined;
            // 2. Field match (e.g. "resources", "globalresources" -> "resources")
            if (TryPick(fNorm, index, expectedLength) is { } exactField) return exactField;
            // 3. Token overlap with matching length
            foreach (var (k, arr) in byKey)
            {
                if (index >= arr.Length) continue;
                bool lenMatch = expectedLength <= 0 || arr.Length == expectedLength || Math.Abs(arr.Length - expectedLength) <= 2;
                if (!lenMatch) continue;
                if ((fNorm.Contains("resource", StringComparison.Ordinal) && k.Contains("resource", StringComparison.Ordinal))
                    || (fNorm.Contains("stat", StringComparison.Ordinal) && k.Contains("stat", StringComparison.Ordinal)
                        && (oNorm.Length == 0 || k.Contains(oNorm, StringComparison.Ordinal)))
                    || (fNorm.Contains("item", StringComparison.Ordinal) && k.Contains("item", StringComparison.Ordinal)))
                {
                    if (!string.IsNullOrWhiteSpace(arr[index]))
                        return arr[index];
                }
            }
            return null;
        }

        string? TryPick(string key, int index, int expectedLength)
        {
            if (!byKey.TryGetValue(key, out var arr) || index >= arr.Length) return null;
            if (expectedLength > 0 && Math.Abs(arr.Length - expectedLength) > 4) return null;
            return string.IsNullOrWhiteSpace(arr[index]) ? null : arr[index];
        }

        static string NormalizeKey(string raw)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                if (char.IsAsciiLetterOrDigit(c))
                    sb.Append(char.ToLowerInvariant(c));
            }
            string s = sb.ToString();
            if (s.StartsWith("global", StringComparison.Ordinal) && s.Length > 8) s = s[6..];
            if (s.EndsWith("slots", StringComparison.Ordinal) && s.Length > 6) s = s[..^5] + "s";
            return s;
        }
    }

    static string? ReadMonoString(BoundedReader reader, ulong strPtr)
    {
        if (!BoundedReader.Pointer(strPtr)) return null;
        if (!TryReadI32(reader, strPtr + 0x10, out int len) || len <= 0 || len > 128) return null;
        byte[]? raw = reader.Raw(strPtr + 0x14, len * 2);
        if (raw == null || raw.Length != len * 2) return null;
        string s = Encoding.Unicode.GetString(raw).Trim();
        if (s.Length == 0 || s.Any(char.IsControl)) return null;
        return s;
    }

    /// <summary>
    /// Harvests official element names from config/settings arrays (e.g. <c>Settings.Resources : ResourceSetting[]</c>,
    /// <c>Settings.AnimalStats : AnimalStatSetting[]</c>) into <paramref name="catalog"/>.
    /// Supports direct <c>string</c> fields, nested localized-string <c>ValueType</c> structs (e.g. <c>TranslationTerm</c>,
    /// <c>LocalizedString</c>), and native Unity <c>ScriptableObject</c> <c>m_CachedPtr -&gt; NamedObject::m_Name</c>.
    /// </summary>
    static void TryHarvestMonoSettingsNameArray(
        BoundedReader reader, MonoLayout layout,
        string ownerClsName, string fieldName, ulong arraySlotAddr,
        MonoParallelNameCatalog catalog)
    {
        string oLow = ownerClsName.ToLowerInvariant();
        string fLow = fieldName.TrimStart('_').ToLowerInvariant();
        bool isProtoOrDbOwner = oLow.Contains("setting", StringComparison.Ordinal) || oLow.Contains("config", StringComparison.Ordinal)
            || oLow.Contains("database", StringComparison.Ordinal) || oLow.Contains("catalog", StringComparison.Ordinal)
            || oLow.Contains("proto", StringComparison.Ordinal) || oLow.Contains("table", StringComparison.Ordinal)
            || oLow.Contains("itemset", StringComparison.Ordinal) || oLow.EndsWith("db", StringComparison.Ordinal);
        if (!isProtoOrDbOwner)
            return;
        bool isNameArrayField = fLow.Contains("resource", StringComparison.Ordinal) || fLow.Contains("stat", StringComparison.Ordinal)
            || fLow.Contains("item", StringComparison.Ordinal) || fLow.Contains("currency", StringComparison.Ordinal)
            || fLow is "dataarray" or "datas" or "data" or "entries" or "list" or "array";
        if (!isNameArrayField)
            return;

        if (!TryReadU64(reader, arraySlotAddr, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr)) return;
        if (!TryReadU64(reader, arrPtr, out ulong arrVt) || !BoundedReader.Pointer(arrVt)) return;
        if (!TryReadU64(reader, arrVt, out ulong arrKlass) || !BoundedReader.Pointer(arrKlass)) return;
        if (!TryReadU64(reader, arrPtr + ManagedArrayLengthOffset, out ulong arrLen) || arrLen < 2 || arrLen > 2048) return;
        if (layout.ClassElementClassOffset < 0
            || !TryReadU64(reader, arrKlass + (uint)layout.ClassElementClassOffset, out ulong elemKlass)
            || !BoundedReader.Pointer(elemKlass))
            return;

        string elemClsName = ReadCString(reader, TryReadU64(reader, elemKlass + (uint)layout.ClassNameOffset, out ulong ecn) ? ecn : 0, 96) ?? "";
        int idFieldOff = FindMonoInt32FieldOffsetWithBase(reader, layout, elemKlass, "ID", "Id", "id", "ItemId", "ConfigId", "ProtoId");
        int directStrOff = FindMonoStringFieldOffsetWithBase(reader, layout, elemKlass, "DisplayName", "LocalizedName", "name", "Title", "Name", "Key");
        int nestedStrOff = directStrOff < MonoObjectHeaderBytes
            ? FindMonoLocalizedStructStringOffset(reader, layout, elemKlass, "DisplayName", "Name", "Title", "Label")
            : -1;
        int cachedPtrOff = -1;
        bool isUnityObj = InheritsFromUnityObject(reader, layout, elemKlass, ref cachedPtrOff);
        if (directStrOff < MonoObjectHeaderBytes && nestedStrOff < MonoObjectHeaderBytes && !isUnityObj)
            return;

        int n = (int)Math.Min(arrLen, 2048UL);
        byte[]? ptrs = reader.Raw(arrPtr + ManagedArrayDataOffset, n * 8);
        if (ptrs == null) return;

        var names = n <= 256 ? new string[n] : null;
        Dictionary<int, string>? idMap = idFieldOff >= MonoObjectHeaderBytes ? new Dictionary<int, string>(Math.Min(n, 512)) : null;
        int valid = 0;
        for (int i = 0; i < n; i++)
        {
            ulong elemPtr = BinaryPrimitives.ReadUInt64LittleEndian(ptrs.AsSpan(i * 8, 8));
            if (!BoundedReader.Pointer(elemPtr)) { if (names != null) names[i] = ""; continue; }

            string? resolved = null;
            if (directStrOff >= MonoObjectHeaderBytes
                && TryReadU64(reader, elemPtr + (uint)directStrOff, out ulong strPtr))
            {
                resolved = NormalizeHarvestedSettingName(ReadMonoString(reader, strPtr));
            }
            if (string.IsNullOrWhiteSpace(resolved) && nestedStrOff >= MonoObjectHeaderBytes
                && TryReadU64(reader, elemPtr + (uint)nestedStrOff, out ulong nStrPtr))
            {
                resolved = NormalizeHarvestedSettingName(ReadMonoString(reader, nStrPtr));
            }
            if (string.IsNullOrWhiteSpace(resolved) && isUnityObj && cachedPtrOff >= MonoObjectHeaderBytes)
            {
                resolved = NormalizeHarvestedSettingName(TryReadMonoUnityObjectNativeName(reader, elemPtr, cachedPtrOff));
            }

            if (!string.IsNullOrWhiteSpace(resolved))
            {
                if (names != null) names[i] = resolved;
                if (idMap != null && TryReadI32(reader, elemPtr + (uint)idFieldOff, out int itemId) && itemId > 0)
                    idMap.TryAdd(itemId, resolved);
                valid++;
            }
            else if (names != null)
            {
                names[i] = "";
            }
        }
        if (valid >= 2)
        {
            if (names != null) catalog.Register(fieldName, names);
            if (idMap is { Count: >= 2 })
            {
                string mapOwner = !string.IsNullOrWhiteSpace(elemClsName) ? elemClsName : ownerClsName;
                catalog.RegisterIdMap(mapOwner, fieldName, idMap);
            }
        }
    }

    static int FindMonoInt32FieldOffsetWithBase(BoundedReader reader, MonoLayout layout, ulong startKlass, params string[] preferredNames)
    {
        int bestRank = int.MaxValue;
        int bestOff = -1;
        ulong cur = startKlass;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadMonoClassFieldCount(reader, layout, cur, out int fCount)
                && fCount > 0 && fCount <= 256
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != cur) break;
                    if (!TryReadU64(reader, fPtr, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
                    if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadI8(reader, tp + (uint)layout.TypeKindOffset, out sbyte tk) || (byte)tk != MonoTypeI4) continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < MonoObjectHeaderBytes) continue;
                    string fn = NormalizeFieldName(ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
                    if (string.IsNullOrEmpty(fn)) continue;
                    string trimmed = fn.TrimStart('_');
                    for (int p = 0; p < preferredNames.Length && p < bestRank; p++)
                    {
                        if (string.Equals(trimmed, preferredNames[p], StringComparison.Ordinal))
                        {
                            bestRank = p;
                            bestOff = fOff;
                            break;
                        }
                    }
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent) || parent == cur)
                break;
            cur = parent;
        }
        return bestOff;
    }

    static int FindMonoStringFieldOffsetWithBase(BoundedReader reader, MonoLayout layout, ulong startKlass, params string[] preferredNames)
    {
        int bestRank = int.MaxValue;
        int bestOff = -1;
        ulong cur = startKlass;
        for (int depth = 0; depth < 3 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadMonoClassFieldCount(reader, layout, cur, out int fCount)
                && fCount > 0 && fCount <= 256
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase)
                && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fPtr = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != cur) break;
                    if (!TryReadU64(reader, fPtr, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
                    if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadI8(reader, tp + (uint)layout.TypeKindOffset, out sbyte tk) || (byte)tk != MonoTypeString) continue;
                    if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < MonoObjectHeaderBytes) continue;
                    string fn = NormalizeFieldName(ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
                    if (string.IsNullOrEmpty(fn)) continue;
                    string trimmed = fn.TrimStart('_');
                    for (int p = 0; p < preferredNames.Length && p < bestRank; p++)
                    {
                        if (string.Equals(trimmed, preferredNames[p], StringComparison.Ordinal))
                        {
                            bestRank = p;
                            bestOff = fOff;
                            break;
                        }
                    }
                }
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent) || parent == cur)
                break;
            cur = parent;
        }
        return bestOff;
    }

    /// <summary>
    /// Harvests official ID -&gt; Name maps from config/database <c>Dictionary&lt;int, ConfigObj&gt;</c>
    /// (e.g. <c>ResourceConfig._datas : Dictionary&lt;int, ResourceConfigData&gt;</c> where each value
    /// object has a <c>Name</c>/<c>DisplayName</c>/<c>Title</c> string field) so runtime
    /// <c>Dictionary&lt;int, int&gt;</c> resource/warehouse maps resolve official names cleanly.
    /// </summary>
    static void TryHarvestMonoConfigIdNameDictionary(
        BoundedReader reader, MonoLayout layout,
        string ownerClsName, string fieldName, ulong dictPtr, ulong dictKlass,
        MonoParallelNameCatalog catalog)
    {
        string oLow = ownerClsName.ToLowerInvariant();
        if (!oLow.Contains("config", StringComparison.Ordinal) && !oLow.Contains("database", StringComparison.Ordinal)
            && !oLow.Contains("catalog", StringComparison.Ordinal) && !oLow.Contains("table", StringComparison.Ordinal)
            && !oLow.Contains("setting", StringComparison.Ordinal))
            return;
        if (!oLow.Contains("resource", StringComparison.Ordinal) && !oLow.Contains("item", StringComparison.Ordinal)
            && !oLow.Contains("good", StringComparison.Ordinal) && !oLow.Contains("material", StringComparison.Ordinal)
            && !oLow.Contains("currency", StringComparison.Ordinal) && !oLow.Contains("res", StringComparison.Ordinal))
            return;
        if (layout.ClassElementClassOffset < 0) return;

        if (!TryFindMonoInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int dictCount) || dictCount < 2 || dictCount > 512)
            return;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr, out ulong entriesVt) || !BoundedReader.Pointer(entriesVt)) return;
        if (!TryReadU64(reader, entriesVt, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass)) return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen)
            || entriesLen < (ulong)dictCount || entriesLen > 2048)
            return;
        if (!TryReadU64(reader, entriesKlass + (uint)layout.ClassElementClassOffset, out ulong entryKlass)
            || !BoundedReader.Pointer(entryKlass))
            return;
        if (!TryReadMonoClassFieldCount(reader, layout, entryKlass, out int entryFieldCount)
            || entryFieldCount < 3 || entryFieldCount > 16)
            return;
        if (!TryReadU64(reader, entryKlass + (uint)layout.ClassFieldsOffset, out ulong entryFieldsPtr)
            || !BoundedReader.Pointer(entryFieldsPtr))
            return;

        int minOff = int.MaxValue;
        var rawFields = new List<(string Name, byte Tk, int Offset)>(entryFieldCount);
        for (int i = 0; i < entryFieldCount; i++)
        {
            ulong fPtr = entryFieldsPtr + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != entryKlass) break;
            if (!TryReadU64(reader, fPtr, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
            if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs)
                || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI8(reader, tp + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
            if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fo) || fo < 0 || fo >= 0x100) continue;
            string? fn = ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64);
            if (string.IsNullOrEmpty(fn)) continue;
            rawFields.Add((fn, (byte)tk, fo));
            if (fo < minOff) minOff = fo;
        }
        if (rawFields.Count < 3) return;

        int headerSub = minOff >= MonoObjectHeaderBytes ? MonoObjectHeaderBytes : 0;
        int hashOff = -1, keyOff = -1, valOff = -1, maxEnd = 0;
        bool hashUnsigned = false;
        foreach (var (fn, tk, fo) in rawFields)
        {
            int uo = fo - headerSub;
            if (uo < 0 || uo > 64) return;
            int sz = EstimateFieldByteSize(tk);
            if (fn is "hashCode" or "_hashCode") { if (tk is not (MonoTypeI4 or MonoTypeU4)) return; hashOff = uo; hashUnsigned = tk == MonoTypeU4; sz = 4; }
            else if (fn is "key" or "_key") { if (tk != MonoTypeI4) return; keyOff = uo; sz = 4; }
            else if (fn is "value" or "_value") { if (tk is not (MonoTypeClass or MonoTypeGenericInst)) return; valOff = uo; sz = 8; }
            if (sz > 0 && uo + sz > maxEnd) maxEnd = uo + sz;
        }
        if (keyOff < 0 || valOff < 0) return;

        int stride = 0;
        if (layout.ClassInstanceSizeOffset >= 0
            && TryReadI32(reader, entryKlass + (uint)layout.ClassInstanceSizeOffset, out int instSz)
            && instSz >= MonoObjectHeaderBytes + 8 && instSz <= MonoObjectHeaderBytes + 64)
            stride = instSz - MonoObjectHeaderBytes;
        else
            stride = (maxEnd + 7) & ~7;
        if (stride < 16 || stride > 64 || valOff + 8 > stride || keyOff + 4 > stride) return;

        int scanCount = Math.Min(dictCount, 256);
        byte[]? raw = reader.Raw(entriesPtr + ManagedArrayDataOffset, scanCount * stride);
        if (raw == null) return;

        int nameStrOff = -1;
        ulong cachedValKlass = 0;
        bool valIsJObject = false;
        MonoJObjectLayout? jObjectLayout = null;
        var map = new Dictionary<int, string>();
        for (int slot = 0; slot < scanCount; slot++)
        {
            int bo = slot * stride;
            if (hashOff >= 0 && !hashUnsigned && BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(bo + hashOff, 4)) < 0)
                continue;
            int keyId = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(bo + keyOff, 4));
            ulong valObj = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(bo + valOff, 8));
            if (!BoundedReader.Pointer(valObj)) continue;
            if (nameStrOff < MonoObjectHeaderBytes && !valIsJObject)
            {
                if (!TryReadU64(reader, valObj, out ulong vVt) || !BoundedReader.Pointer(vVt)) continue;
                if (!TryReadU64(reader, vVt, out ulong vKlass) || !BoundedReader.Pointer(vKlass)) continue;
                if (vKlass != cachedValKlass)
                {
                    cachedValKlass = vKlass;
                    nameStrOff = FindMonoStringFieldOffset(reader, layout, vKlass, "DisplayName", "Name", "Title", "Label");
                    if (nameStrOff < MonoObjectHeaderBytes)
                    {
                        jObjectLayout = ResolveMonoJObjectLayout(reader, layout, valObj, vKlass);
                        valIsJObject = jObjectLayout != null;
                    }
                }
                if (nameStrOff < MonoObjectHeaderBytes && !valIsJObject) return;
            }
            string? resolved = null;
            if (valIsJObject && jObjectLayout is { } jl)
            {
                resolved = NormalizeHarvestedSettingName(TryExtractMonoJObjectDisplayName(reader, valObj, jl));
            }
            else if (TryReadU64(reader, valObj + (uint)nameStrOff, out ulong strPtr))
            {
                resolved = NormalizeHarvestedSettingName(ReadMonoString(reader, strPtr));
            }
            if (!string.IsNullOrWhiteSpace(resolved))
                map[keyId] = resolved;
        }
        if (map.Count >= 2)
            catalog.RegisterIdMap(ownerClsName, fieldName, map);
    }

    internal sealed record MonoJObjectLayout(
        int PropertiesOffset,
        int CollectionItemsOffset,
        int ListItemsOffset,
        int ListSizeOffset,
        int PropNameOffset,
        int PropContentOffset,
        int PropListTokenOffset,
        int JValueTypeOffset,
        int JValueValueOffset);

    static bool TryFindMonoNamedInstanceFieldOffset(
        BoundedReader reader, MonoLayout layout, ulong klassPtr, string targetName, out int fieldOffset)
    {
        fieldOffset = -1;
        ulong cur = klassPtr;
        for (int depth = 0; depth < 6 && BoundedReader.Pointer(cur); depth++)
        {
            if (TryReadMonoClassFieldCount(reader, layout, cur, out int fCount) && fCount > 0 && fCount <= 128
                && TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase) && BoundedReader.Pointer(fBase))
            {
                for (int i = 0; i < fCount; i++)
                {
                    ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
                    if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong fParent) || fParent != cur) break;
                    if (!TryReadU64(reader, fp, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
                    if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs)
                        || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                    if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fo)
                        || fo < MonoObjectHeaderBytes || fo >= 0x200) continue;
                    string? fn = ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64);
                    if (string.Equals(fn, targetName, StringComparison.Ordinal))
                    {
                        fieldOffset = fo;
                        return true;
                    }
                }
            }
            if (layout.ClassParentOffset < 0
                || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong parent)
                || !BoundedReader.Pointer(parent) || parent == cur)
                break;
            cur = parent;
        }
        return false;
    }

    internal static MonoJObjectLayout? ResolveMonoJObjectLayout(
        BoundedReader reader, MonoLayout layout, ulong sampleObjPtr, ulong klass)
    {
        string? cn = ReadCString(reader, TryReadU64(reader, klass + (uint)layout.ClassNameOffset, out ulong cnPtr) ? cnPtr : 0, 64);
        string cns = ReadCString(reader, TryReadU64(reader, klass + (uint)layout.ClassNamespaceOffset, out ulong cnsPtr) ? cnsPtr : 0, 96) ?? "";
        if (!string.Equals(cn, "JObject", StringComparison.Ordinal) || !cns.Contains("Newtonsoft.Json", StringComparison.Ordinal))
            return null;
        if (!TryFindMonoNamedInstanceFieldOffset(reader, layout, klass, "_properties", out int propsOff))
            return null;
        if (!TryReadU64(reader, sampleObjPtr + (uint)propsOff, out ulong propsPtr) || !BoundedReader.Pointer(propsPtr))
            return null;
        if (!TryReadU64(reader, propsPtr, out ulong propsVt) || !BoundedReader.Pointer(propsVt)) return null;
        if (!TryReadU64(reader, propsVt, out ulong propsKlass) || !BoundedReader.Pointer(propsKlass)) return null;
        if (!TryFindMonoNamedInstanceFieldOffset(reader, layout, propsKlass, "items", out int colItemsOff))
            return null;
        if (!TryReadU64(reader, propsPtr + (uint)colItemsOff, out ulong listPtr) || !BoundedReader.Pointer(listPtr))
            return null;
        if (!TryReadU64(reader, listPtr, out ulong listVt) || !BoundedReader.Pointer(listVt)) return null;
        if (!TryReadU64(reader, listVt, out ulong listKlass) || !BoundedReader.Pointer(listKlass)) return null;
        if (!TryFindMonoInstanceFieldOffsets(reader, layout, listKlass, out int listItemsOff, out int listSizeOff,
                "_items", "items", MonoTypeSzArray, "_size", "size"))
            return null;
        if (!TryReadI32(reader, listPtr + (uint)listSizeOff, out int sz) || sz <= 0)
            return null;
        if (!TryReadU64(reader, listPtr + (uint)listItemsOff, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr))
            return null;
        if (!TryReadU64(reader, arrPtr + ManagedArrayDataOffset, out ulong jp0) || !BoundedReader.Pointer(jp0))
            return null;
        if (!TryReadU64(reader, jp0, out ulong jpVt) || !BoundedReader.Pointer(jpVt)) return null;
        if (!TryReadU64(reader, jpVt, out ulong jpKlass) || !BoundedReader.Pointer(jpKlass)) return null;
        if (!TryFindMonoNamedInstanceFieldOffset(reader, layout, jpKlass, "_name", out int propNameOff)
            || !TryFindMonoNamedInstanceFieldOffset(reader, layout, jpKlass, "_content", out int propContentOff))
            return null;
        if (!TryReadU64(reader, jp0 + (uint)propContentOff, out ulong pl0) || !BoundedReader.Pointer(pl0))
            return null;
        if (!TryReadU64(reader, pl0, out ulong plVt) || !BoundedReader.Pointer(plVt)) return null;
        if (!TryReadU64(reader, plVt, out ulong plKlass) || !BoundedReader.Pointer(plKlass)) return null;
        if (!TryFindMonoNamedInstanceFieldOffset(reader, layout, plKlass, "_token", out int plTokenOff))
            return null;

        int jvTypeOff = -1, jvValOff = -1;
        int probeN = Math.Min(sz, 12);
        for (int i = 0; i < probeN && jvTypeOff < 0; i++)
        {
            if (!TryReadU64(reader, arrPtr + ManagedArrayDataOffset + (ulong)(i * 8), out ulong jp) || !BoundedReader.Pointer(jp)) continue;
            if (!TryReadU64(reader, jp + (uint)propContentOff, out ulong pl) || !BoundedReader.Pointer(pl)) continue;
            if (!TryReadU64(reader, pl + (uint)plTokenOff, out ulong tok) || !BoundedReader.Pointer(tok)) continue;
            if (!TryReadU64(reader, tok, out ulong tokVt) || !BoundedReader.Pointer(tokVt)) continue;
            if (!TryReadU64(reader, tokVt, out ulong tokKlass) || !BoundedReader.Pointer(tokKlass)) continue;
            string? tName = ReadCString(reader, TryReadU64(reader, tokKlass + (uint)layout.ClassNameOffset, out ulong tnPtr) ? tnPtr : 0, 64);
            if (!string.Equals(tName, "JValue", StringComparison.Ordinal)) continue;
            if (TryFindMonoNamedInstanceFieldOffset(reader, layout, tokKlass, "_valueType", out int vtOff)
                && TryFindMonoNamedInstanceFieldOffset(reader, layout, tokKlass, "_value", out int vvOff))
            {
                jvTypeOff = vtOff;
                jvValOff = vvOff;
            }
        }
        if (jvTypeOff < 0 || jvValOff < 0) return null;
        return new MonoJObjectLayout(propsOff, colItemsOff, listItemsOff, listSizeOff, propNameOff, propContentOff, plTokenOff, jvTypeOff, jvValOff);
    }

    internal static string? TryExtractMonoJObjectDisplayName(BoundedReader reader, ulong jObjPtr, MonoJObjectLayout jl)
    {
        if (!TryReadU64(reader, jObjPtr + (uint)jl.PropertiesOffset, out ulong propsPtr) || !BoundedReader.Pointer(propsPtr))
            return null;
        if (!TryReadU64(reader, propsPtr + (uint)jl.CollectionItemsOffset, out ulong listPtr) || !BoundedReader.Pointer(listPtr))
            return null;
        if (!TryReadI32(reader, listPtr + (uint)jl.ListSizeOffset, out int sz) || sz <= 0 || sz > 64)
            return null;
        if (!TryReadU64(reader, listPtr + (uint)jl.ListItemsOffset, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr))
            return null;
        int scan = Math.Min(sz, 16);
        byte[]? rawProps = reader.Raw(arrPtr + ManagedArrayDataOffset, scan * 8);
        if (rawProps == null) return null;

        string? best = null;
        int bestScore = 0;
        for (int i = 0; i < scan; i++)
        {
            ulong jpPtr = BinaryPrimitives.ReadUInt64LittleEndian(rawProps.AsSpan(i * 8, 8));
            if (!BoundedReader.Pointer(jpPtr)) continue;
            if (!TryReadU64(reader, jpPtr + (uint)jl.PropNameOffset, out ulong pnPtr)) continue;
            string? propName = ReadMonoString(reader, pnPtr);
            if (string.IsNullOrEmpty(propName)) continue;

            string low = propName.TrimStart('_').ToLowerInvariant();
            int score = low switch
            {
                "displayname" or "itemname" or "cnname" or "zhname" or "name" => 100,
                "title" or "label" => 70,
                _ => 0
            };
            if (score <= bestScore) continue;

            if (!TryReadU64(reader, jpPtr + (uint)jl.PropContentOffset, out ulong plPtr) || !BoundedReader.Pointer(plPtr))
                continue;
            if (!TryReadU64(reader, plPtr + (uint)jl.PropListTokenOffset, out ulong jvPtr) || !BoundedReader.Pointer(jvPtr))
                continue;
            if (!TryReadI32(reader, jvPtr + (uint)jl.JValueTypeOffset, out int valType) || valType != 8)
                continue; // JTokenType.String == 8
            if (!TryReadU64(reader, jvPtr + (uint)jl.JValueValueOffset, out ulong strPtr) || !BoundedReader.Pointer(strPtr))
                continue;
            if (ReadMonoString(reader, strPtr) is { Length: > 0 } strVal)
            {
                bestScore = score;
                best = strVal;
            }
        }
        return best;
    }

    /// <summary>
    /// Registers a runtime <c>Dictionary&lt;string, LangEntry&gt;</c> or <c>Dictionary&lt;string, string&gt;</c>
    /// localization table (e.g. <c>LanguageConfig._datas</c>) on <paramref name="catalog"/> so harvested
    /// config localization keys resolve lazily to official display text with zero wasted memory reads.
    /// </summary>
    static void TryHarvestMonoConfigLocalizationDictionary(
        BoundedReader reader, MonoLayout layout,
        string ownerClsName, ulong dictPtr, ulong dictKlass,
        MonoParallelNameCatalog catalog)
    {
        string oLow = ownerClsName.ToLowerInvariant();
        if (!oLow.Contains("language", StringComparison.Ordinal) && !oLow.Contains("localization", StringComparison.Ordinal)
            && !oLow.Contains("i18n", StringComparison.Ordinal) && !oLow.Contains("langconfig", StringComparison.Ordinal)
            && !oLow.Contains("textconfig", StringComparison.Ordinal))
            return;
        if (layout.ClassElementClassOffset < 0) return;

        if (!TryFindMonoInstanceFieldOffsets(reader, layout, dictKlass, out int entriesOff, out int countOff,
                "_entries", "entries", MonoTypeSzArray, "_count", "count"))
            return;
        if (!TryReadI32(reader, dictPtr + (uint)countOff, out int dictCount) || dictCount < 4 || dictCount > 65536)
            return;
        if (!TryReadU64(reader, dictPtr + (uint)entriesOff, out ulong entriesPtr) || !BoundedReader.Pointer(entriesPtr))
            return;
        if (!TryReadU64(reader, entriesPtr, out ulong entriesVt) || !BoundedReader.Pointer(entriesVt)) return;
        if (!TryReadU64(reader, entriesVt, out ulong entriesKlass) || !BoundedReader.Pointer(entriesKlass)) return;
        if (!TryReadU64(reader, entriesPtr + ManagedArrayLengthOffset, out ulong entriesLen)
            || entriesLen < (ulong)dictCount || entriesLen > 131072)
            return;
        if (!TryReadU64(reader, entriesKlass + (uint)layout.ClassElementClassOffset, out ulong entryKlass)
            || !BoundedReader.Pointer(entryKlass))
            return;
        if (!TryReadMonoClassFieldCount(reader, layout, entryKlass, out int entryFieldCount)
            || entryFieldCount < 3 || entryFieldCount > 16)
            return;
        if (!TryReadU64(reader, entryKlass + (uint)layout.ClassFieldsOffset, out ulong entryFieldsPtr)
            || !BoundedReader.Pointer(entryFieldsPtr))
            return;

        int minOff = int.MaxValue;
        var rawFields = new List<(string Name, byte Tk, int Offset)>(entryFieldCount);
        for (int i = 0; i < entryFieldCount; i++)
        {
            ulong fPtr = entryFieldsPtr + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fPtr + (uint)layout.FieldParentOffset, out ulong fp) || fp != entryKlass) break;
            if (!TryReadU64(reader, fPtr, out ulong tp) || !BoundedReader.Pointer(tp)) continue;
            if (!TryReadU16(reader, tp + (uint)layout.TypeAttrsOffset, out ushort attrs)
                || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI8(reader, tp + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
            if (!TryReadI32(reader, fPtr + (uint)layout.FieldOffsetOffset, out int fo) || fo < 0 || fo >= 0x100) continue;
            string? fn = ReadCString(reader, TryReadU64(reader, fPtr + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64);
            if (string.IsNullOrEmpty(fn)) continue;
            rawFields.Add((fn, (byte)tk, fo));
            if (fo < minOff) minOff = fo;
        }
        if (rawFields.Count < 3) return;

        int headerSub = minOff >= MonoObjectHeaderBytes ? MonoObjectHeaderBytes : 0;
        int hashOff = -1, keyOff = -1, valOff = -1, maxEnd = 0;
        bool hashUnsigned = false;
        bool valIsDirectString = false;
        foreach (var (fn, tk, fo) in rawFields)
        {
            int uo = fo - headerSub;
            if (uo < 0 || uo > 64) return;
            int sz = EstimateFieldByteSize(tk);
            if (fn is "hashCode" or "_hashCode") { if (tk is not (MonoTypeI4 or MonoTypeU4)) return; hashOff = uo; hashUnsigned = tk == MonoTypeU4; sz = 4; }
            else if (fn is "key" or "_key") { if (tk != MonoTypeString) return; keyOff = uo; sz = 8; }
            else if (fn is "value" or "_value")
            {
                if (tk == MonoTypeString) { valOff = uo; valIsDirectString = true; sz = 8; }
                else if (tk is MonoTypeClass or MonoTypeGenericInst) { valOff = uo; sz = 8; }
                else return;
            }
            if (sz > 0 && uo + sz > maxEnd) maxEnd = uo + sz;
        }
        if (keyOff < 0 || valOff < 0) return;

        int stride = 0;
        if (layout.ClassInstanceSizeOffset >= 0
            && TryReadI32(reader, entryKlass + (uint)layout.ClassInstanceSizeOffset, out int instSz)
            && instSz >= MonoObjectHeaderBytes + 8 && instSz <= MonoObjectHeaderBytes + 64)
            stride = instSz - MonoObjectHeaderBytes;
        else
            stride = (maxEnd + 7) & ~7;
        if (stride < 16 || stride > 64 || valOff + 8 > stride || keyOff + 8 > stride) return;

        int textStrOff = -1;
        if (!valIsDirectString)
        {
            // Probe first non-null value object to discover its display-text string field offset
            int probeN = Math.Min(dictCount, 16);
            byte[]? probeRaw = reader.Raw(entriesPtr + ManagedArrayDataOffset, probeN * stride);
            if (probeRaw == null) return;
            for (int i = 0; i < probeN; i++)
            {
                int bo = i * stride;
                if (hashOff >= 0 && !hashUnsigned && BinaryPrimitives.ReadInt32LittleEndian(probeRaw.AsSpan(bo + hashOff, 4)) < 0)
                    continue;
                ulong vObj = BinaryPrimitives.ReadUInt64LittleEndian(probeRaw.AsSpan(bo + valOff, 8));
                if (!BoundedReader.Pointer(vObj)) continue;
                if (!TryReadU64(reader, vObj, out ulong vVt) || !BoundedReader.Pointer(vVt)) continue;
                if (!TryReadU64(reader, vVt, out ulong vKlass) || !BoundedReader.Pointer(vKlass)) continue;
                textStrOff = FindMonoStringFieldOffset(reader, layout, vKlass,
                    "ZhCn", "Zh_Cn", "ZhHans", "Chinese", "SimplifiedChinese", "Cn1", "Cn", "Chs", "Ch",
                    "Text", "Value", "Content", "Name", "Eng", "En", "English");
                if (textStrOff >= MonoObjectHeaderBytes) break;
            }
            if (textStrOff < MonoObjectHeaderBytes) return;
        }

        catalog.RegisterLocTable(new MonoParallelNameCatalog.MonoStringLocTableRef(
            entriesPtr, dictCount, stride, hashOff, hashUnsigned, keyOff, valOff, textStrOff, valIsDirectString));
    }

    static string? NormalizeHarvestedSettingName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        int slash = s.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < s.Length)
            s = s[(slash + 1)..];
        foreach (string prefix in new[] { "ResourceSetting_", "Resource_", "Res_", "AnimalStat_", "Stat_", "Item_", "SO_", "CFG_" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && s.Length > prefix.Length + 1)
                s = s[prefix.Length..];
        }
        foreach (string suffix in new[] { "_ResourceSetting", "ResourceSetting", "_Setting", "Setting", "_SO", "_Data" })
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && s.Length > suffix.Length + 1)
                s = s[..^suffix.Length];
        }
        s = s.Trim('_', ' ', '-');
        return s.Length is >= 2 and <= 48 ? s : null;
    }

    static int FindMonoLocalizedStructStringOffset(BoundedReader reader, MonoLayout layout, ulong klassPtr, params string[] preferredStructNames)
    {
        if (layout.TypeDataOffset < 0) return -1;
        ulong cur = klassPtr;
        for (int hop = 0; hop < 4 && BoundedReader.Pointer(cur); hop++)
        {
            if (!TryReadMonoClassFieldCount(reader, layout, cur, out int fc) || fc <= 0 || fc > 128) break;
            if (!TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase)) break;
            for (int i = 0; i < fc; i++)
            {
                ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
                if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != cur) break;
                if (!TryReadU64(reader, fp, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
                if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                    || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || (byte)tk != MonoTypeValueType) continue;
                if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < MonoObjectHeaderBytes || fOff > 0x200) continue;
                string fn = NormalizeFieldName(ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
                if (!preferredStructNames.Any(p => fn.Equals(p, StringComparison.OrdinalIgnoreCase))) continue;

                if (!TryReadU64(reader, tPtr + (uint)layout.TypeDataOffset, out ulong structKlass) || !BoundedReader.Pointer(structKlass)) continue;
                int innerOff = FindMonoStringFieldOffset(reader, layout, structKlass, "SourceString", "PlaceHolderString", "Term", "Text", "Value", "Key", "Name");
                if (innerOff >= MonoObjectHeaderBytes)
                    return fOff + (innerOff - MonoObjectHeaderBytes);
            }
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong nextP) || nextP == cur) break;
            cur = nextP;
        }
        return -1;
    }

    static string? TryReadMonoUnityObjectNativeName(BoundedReader reader, ulong managedObjPtr, int cachedPtrOff)
    {
        if (!TryReadU64(reader, managedObjPtr + (uint)cachedPtrOff, out ulong nativeObj) || !BoundedReader.Pointer(nativeObj))
            return null;
        byte[]? buf = reader.Raw(nativeObj, 0x90);
        if (buf == null) return null;

        for (int off = 0x28; off <= 0x70; off += 8)
        {
            ulong p = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off, 8));
            if (BoundedReader.Pointer(p))
            {
                byte[]? raw = reader.Raw(p, 64);
                if (raw != null)
                {
                    int len = 0;
                    while (len < raw.Length && raw[len] != 0)
                    {
                        if (raw[len] is < 32 or > 126) { len = 0; break; }
                        len++;
                    }
                    if (len is >= 2 and <= 48)
                    {
                        string cand = Encoding.ASCII.GetString(raw, 0, len).Trim();
                        if (LooksLikeMonoAssetName(cand)) return cand;
                    }
                }
            }
            if (off + 24 <= buf.Length)
            {
                int len = 0;
                while (len < 31 && off + len < buf.Length && buf[off + len] is >= 33 and <= 126) len++;
                if (len is >= 3 and <= 30 && off + len < buf.Length && buf[off + len] == 0)
                {
                    string cand = Encoding.ASCII.GetString(buf, off, len);
                    if (LooksLikeMonoAssetName(cand)) return cand;
                }
            }
        }
        return null;
    }

    static bool LooksLikeMonoAssetName(string s)
    {
        if (s.Length is < 2 or > 48 || !char.IsLetter(s[0])) return false;
        int letters = 0;
        foreach (char c in s)
        {
            if (char.IsLetter(c)) letters++;
            else if (!(char.IsDigit(c) || c is '_' or '-' or ' ')) return false;
        }
        return letters >= 2;
    }

    static int FindMonoStringFieldOffset(BoundedReader reader, MonoLayout layout, ulong klassPtr, params string[] preferredNames)
    {
        ulong cur = klassPtr;
        int bestOff = -1;
        int bestRank = -1;
        for (int hop = 0; hop < 4 && BoundedReader.Pointer(cur); hop++)
        {
            if (!TryReadMonoClassFieldCount(reader, layout, cur, out int fc) || fc <= 0 || fc > 128) break;
            if (!TryReadU64(reader, cur + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase)) break;
            for (int i = 0; i < fc; i++)
            {
                ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
                if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != cur) break;
                if (!TryReadU64(reader, fp, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
                if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                    || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || (byte)tk != MonoTypeString) continue;
                if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < MonoObjectHeaderBytes || fOff > 0x200) continue;
                string fn = NormalizeFieldName(ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
                for (int r = 0; r < preferredNames.Length; r++)
                {
                    if (fn.Equals(preferredNames[r], StringComparison.OrdinalIgnoreCase))
                    {
                        int rank = preferredNames.Length - r;
                        if (rank > bestRank) { bestRank = rank; bestOff = fOff; }
                        break;
                    }
                }
            }
            if (bestOff >= MonoObjectHeaderBytes) return bestOff;
            if (layout.ClassParentOffset < 0 || !TryReadU64(reader, cur + (uint)layout.ClassParentOffset, out ulong nextP) || nextP == cur) break;
            cur = nextP;
        }
        return bestOff;
    }

    static bool IsMonoValueTypeClass(BoundedReader reader, MonoLayout layout, ulong klassPtr)
    {
        if (layout.ClassParentOffset < 0 || !BoundedReader.Pointer(klassPtr)) return false;
        if (!TryReadU64(reader, klassPtr + (uint)layout.ClassParentOffset, out ulong parent)
            || !BoundedReader.Pointer(parent) || parent == klassPtr)
            return false;
        string? pName = ReadCString(reader, TryReadU64(reader, parent + (uint)layout.ClassNameOffset, out ulong pn) ? pn : 0, 64);
        string pNs = ReadCString(reader, TryReadU64(reader, parent + (uint)layout.ClassNamespaceOffset, out ulong pns) ? pns : 0, 64) ?? "";
        return string.Equals(pName, "ValueType", StringComparison.Ordinal)
            && string.Equals(pNs, "System", StringComparison.Ordinal);
    }

    static int ComputeMonoValueTypeInlineSize(BoundedReader reader, MonoLayout layout, ulong structKlass, int depth = 0)
    {
        if (depth > 3 || !BoundedReader.Pointer(structKlass)) return 0;
        if (layout.ClassInstanceSizeOffset >= 0
            && TryReadI32(reader, structKlass + (uint)layout.ClassInstanceSizeOffset, out int instSize)
            && instSize > MonoObjectHeaderBytes && instSize <= 512)
        {
            return instSize - MonoObjectHeaderBytes;
        }
        if (!TryReadMonoClassFieldCount(reader, layout, structKlass, out int fc) || fc <= 0 || fc > 64)
            return 0;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase))
            return 0;

        int maxEnd = 0;
        int maxAlign = 1;
        for (int i = 0; i < fc; i++)
        {
            ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != structKlass) break;
            if (!TryReadU64(reader, fp, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
            if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
            if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int rawOff) || rawOff < MonoObjectHeaderBytes) continue;
            int uOff = rawOff - MonoObjectHeaderBytes;
            int fSize = (byte)tk switch
            {
                0x02 or MonoTypeI1 or MonoTypeU1 => 1,
                MonoTypeI2 or MonoTypeU2 => 2,
                MonoTypeI4 or MonoTypeU4 or MonoTypeR4 => 4,
                MonoTypeI8 or MonoTypeU8 or MonoTypeR8 or MonoTypeClass or MonoTypeString or MonoTypeSzArray or MonoTypeGenericInst or MonoTypePtr => 8,
                MonoTypeValueType => layout.TypeDataOffset >= 0
                    && TryReadU64(reader, tPtr + (uint)layout.TypeDataOffset, out ulong subK)
                    ? (IsMonoEnumClass(reader, layout, subK, out _) ? 4 : Math.Max(4, ComputeMonoValueTypeInlineSize(reader, layout, subK, depth + 1)))
                    : 8,
                _ => 4
            };
            int align = Math.Min(fSize, 8);
            if (align > maxAlign) maxAlign = align;
            if (uOff + fSize > maxEnd) maxEnd = uOff + fSize;
        }
        if (maxEnd <= 0) return 0;
        return ((maxEnd + maxAlign - 1) / maxAlign) * maxAlign;
    }

    /// <summary>
    /// Generic Mono composite array expander supporting:
    /// (1) Unmanaged pointer-to-slot arrays (<c>T*[]</c>, e.g. <c>ResourceSlot*[]</c> with <c>ResourceID</c>, <c>Amount</c>);
    /// (2) Inline <c>ValueType[]</c> struct arrays (<c>struct[]</c>, e.g. <c>ResourceBucket[]</c>, <c>CurrencyData[]</c>);
    /// (3) Reference-object stat arrays (<c>T[]</c>, e.g. <c>AnimalStat[]</c> with <c>Value</c>).
    /// </summary>
    static void TryCollectMonoCompositeArrayElements(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string fieldName,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        ulong arraySlotAddr,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards,
        MonoParallelNameCatalog nameCatalog)
    {
        if (specs.Count >= maxCount || layout.ClassElementClassOffset < 0) return;
        string fLow = fieldName.TrimStart('_').ToLowerInvariant();
        if (!fLow.Contains("stat", StringComparison.Ordinal) && !fLow.Contains("resource", StringComparison.Ordinal)
            && !fLow.Contains("slot", StringComparison.Ordinal) && !fLow.Contains("inventory", StringComparison.Ordinal)
            && !fLow.Contains("need", StringComparison.Ordinal) && !fLow.Contains("currency", StringComparison.Ordinal)
            && !fLow.Contains("storage", StringComparison.Ordinal))
            return;

        if (!TryReadU64(reader, arraySlotAddr, out ulong arrPtr) || !BoundedReader.Pointer(arrPtr)) return;
        if (!TryReadU64(reader, arrPtr, out ulong arrVt) || !BoundedReader.Pointer(arrVt)) return;
        if (!TryReadU64(reader, arrVt, out ulong arrKlass) || !BoundedReader.Pointer(arrKlass)) return;
        if (!TryReadU64(reader, arrPtr + ManagedArrayLengthOffset, out ulong arrLen) || arrLen == 0) return;
        if (!TryReadU64(reader, arrKlass + (uint)layout.ClassElementClassOffset, out ulong elemKlass) || !BoundedReader.Pointer(elemKlass))
            return;

        string? elemClsName = ReadCString(reader, TryReadU64(reader, elemKlass + (uint)layout.ClassNameOffset, out ulong ecn) ? ecn : 0, 128);
        if (string.IsNullOrWhiteSpace(elemClsName)) return;

        bool isPointerElem = elemClsName.EndsWith("*", StringComparison.Ordinal)
            || (layout.ClassKindOffset >= 0
                && TryReadU8(reader, elemKlass + (uint)layout.ClassKindOffset, out byte ek)
                && (ek & 0x07) == 5); // MONO_CLASS_POINTER

        // Case A: Unmanaged pointer-to-struct slot array (`ResourceSlot*[]`)
        if (isPointerElem)
        {
            TryCollectMonoUnmanagedSlotPointerArray(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, fieldName,
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable,
                arraySlotAddr, arrPtr, arrVt, arrLen, elemKlass,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr, extraChainGuards, nameCatalog);
            return;
        }

        // Case C: Inline ValueType struct array (`ResourceBucket[]`, length 2..96)
        if (IsMonoValueTypeClass(reader, layout, elemKlass) && !IsMonoEnumClass(reader, layout, elemKlass, out _))
        {
            TryCollectMonoValueTypeStructArray(
                reader, layout, imageName, ownerClsName, ownerClsNs, singletonMember, fieldName,
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable,
                arraySlotAddr, arrPtr, arrVt, arrLen, elemKlass, elemClsName,
                specs, maxCount, parentClassName, parentStaticSlotAddr, parentObjAddr, extraChainGuards, nameCatalog);
            return;
        }

        // Case B: Small reference-object stat array (`AnimalStat[]`, length 2..24) where each element has `Value` / `CurrentValue` / `Amount`
        if (arrLen is < 2 or > 24) return;
        if (IsSkippedValueTypeStruct(elemClsName, "") || elemClsName is "String" or "Object") return;

        if (!TryFindMonoPrimaryScalarField(reader, layout, elemKlass, out string valFieldName, out byte valTk, out int valOff, out var valScalar))
            return;

        byte[]? elemPtrs = reader.Raw(arrPtr + ManagedArrayDataOffset, (int)arrLen * 8);
        if (elemPtrs == null) return;

        var baseGuards = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 3);
        if (extraChainGuards != null) baseGuards.AddRange(extraChainGuards);
        AddU64Guard(baseGuards, arraySlotAddr, arrPtr);
        AddU64Guard(baseGuards, arrPtr, arrVt);
        AddU64Guard(baseGuards, arrPtr + ManagedArrayLengthOffset, arrLen);

        for (int i = 0; i < (int)arrLen && specs.Count < maxCount; i++)
        {
            ulong elemSlot = arrPtr + ManagedArrayDataOffset + (ulong)(i * 8);
            ulong elemPtr = BinaryPrimitives.ReadUInt64LittleEndian(elemPtrs.AsSpan(i * 8, 8));
            if (!BoundedReader.Pointer(elemPtr)) continue;
            if (!TryReadU64(reader, elemPtr, out ulong elemVt) || !BoundedReader.Pointer(elemVt)) continue;

            string? resolvedName = nameCatalog.TryResolve(fieldName, ownerClsName, i, (int)arrLen);
            string cleanLabel = !string.IsNullOrWhiteSpace(resolvedName)
                ? CleanIdentifierForField(resolvedName)
                : $"{fieldName}[{i}].{valFieldName}";

            var elemGuards = new List<Godot4MemoryGuard>(baseGuards.Count + 2);
            elemGuards.AddRange(baseGuards);
            AddU64Guard(elemGuards, elemSlot, elemPtr);
            AddU64Guard(elemGuards, elemPtr, elemVt);

            var built = BuildSpec(
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, elemPtr + (uint)valOff,
                imageName, ownerClsName, ownerClsNs, cleanLabel, singletonMember,
                valTk, valScalar, parentClassName, parentStaticSlotAddr, parentObjAddr,
                elemGuards);
            specs.Add(built with
            {
                EvidenceRank = Math.Max(built.EvidenceRank, !string.IsNullOrWhiteSpace(resolvedName) ? 104 : 90),
                ArrayElementKey = !string.IsNullOrWhiteSpace(resolvedName) ? cleanLabel : null
            });
        }
    }

    static void TryCollectMonoValueTypeStructArray(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string fieldName,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        ulong arraySlotAddr, ulong arrPtr, ulong arrVt, ulong arrLen, ulong structKlass, string structClsName,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards,
        MonoParallelNameCatalog nameCatalog)
    {
        if (arrLen is < 2 or > 96 || IsSkippedValueTypeStruct(structClsName, "")) return;
        int stride = ComputeMonoValueTypeInlineSize(reader, layout, structKlass);
        if (stride is < 4 or > 256) return;

        if (!TryFindMonoStructPrimaryAmountField(reader, layout, structKlass,
                out string valFieldName, out byte valTk, out int uOff, out var valScalar,
                out int compOff, out byte compTk))
            return;
        if (uOff < 0 || uOff + 4 > stride) return;

        int n = (int)arrLen;
        byte[]? rawElems = reader.Raw(arrPtr + ManagedArrayDataOffset, n * stride);
        if (rawElems == null) return;

        var baseGuards = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 3);
        if (extraChainGuards != null) baseGuards.AddRange(extraChainGuards);
        AddU64Guard(baseGuards, arraySlotAddr, arrPtr);
        AddU64Guard(baseGuards, arrPtr, arrVt);
        AddU64Guard(baseGuards, arrPtr + ManagedArrayLengthOffset, arrLen);

        // Emit active/named entries, ordering non-zero entries first so populated resources surface at the top.
        var entries = new List<(int Index, double Val, string Label)>(n);
        for (int i = 0; i < n; i++)
        {
            int pos = i * stride + uOff;
            double v = valTk switch
            {
                MonoTypeI4 => BinaryPrimitives.ReadInt32LittleEndian(rawElems.AsSpan(pos, 4)),
                MonoTypeU4 => BinaryPrimitives.ReadUInt32LittleEndian(rawElems.AsSpan(pos, 4)),
                MonoTypeR4 => BinaryPrimitives.ReadSingleLittleEndian(rawElems.AsSpan(pos, 4)),
                MonoTypeI8 => BinaryPrimitives.ReadInt64LittleEndian(rawElems.AsSpan(pos, 8)),
                MonoTypeR8 => BinaryPrimitives.ReadDoubleLittleEndian(rawElems.AsSpan(pos, 8)),
                _ => double.NaN
            };
            if (!double.IsFinite(v) || v < 0 || v > 1e9) continue;
            string? resolved = nameCatalog.TryResolve(fieldName, ownerClsName, i, n);
            if (v == 0 && string.IsNullOrWhiteSpace(resolved)) continue;
            string label = !string.IsNullOrWhiteSpace(resolved)
                ? CleanIdentifierForField(resolved)
                : $"{fieldName}[{i}].{valFieldName}";
            entries.Add((i, v, label));
        }

        foreach (var e in entries.OrderByDescending(static x => x.Val > 0 ? 1 : 0).ThenByDescending(static x => x.Val).Take(48))
        {
            if (specs.Count >= maxCount) break;
            ulong elemBase = arrPtr + ManagedArrayDataOffset + (ulong)(e.Index * stride);
            ulong elemFieldAddr = elemBase + (ulong)uOff;
            ulong compFieldAddr = compOff >= 0 && compOff + 4 <= stride && compTk == valTk
                ? elemBase + (ulong)compOff
                : 0UL;
            var built = BuildSpec(
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, elemFieldAddr,
                imageName, ownerClsName, ownerClsNs, e.Label, singletonMember,
                valTk, valScalar, parentClassName, parentStaticSlotAddr, parentObjAddr,
                baseGuards);
            specs.Add(built with
            {
                EvidenceRank = Math.Max(built.EvidenceRank, e.Val > 0 ? 108 : 82),
                ArrayElementKey = e.Label,
                CompanionFieldAddress = compFieldAddr,
                CompanionMonoType = compFieldAddr != 0 ? compTk : (byte)0
            });
        }
    }

    internal static string LogicalFieldName(FieldSpec spec)
    {
        string? leafMember = spec.SingletonMemberName is { Length: > 0 } sm
            ? (sm.LastIndexOf('.') is int dot and >= 0 ? sm[(dot + 1)..] : sm)
            : null;
        return spec.ParentClassName is { Length: > 0 } parentCls
            ? (spec.IncludeMemberInNestedName && leafMember != null
                ? $"mono.{parentCls}.{leafMember}.{spec.ClassName}.{spec.FieldName}"
                : $"mono.{parentCls}.{spec.ClassName}.{spec.FieldName}")
            : spec.SingletonMemberName is { Length: > 0 } singleton
                ? $"mono.{spec.ClassName}.{singleton}.{spec.FieldName}"
                : $"mono.{spec.ClassName}.{spec.FieldName}";
    }

    /// <summary>
    /// Synchronizes a same-struct companion amount field (e.g. <c>FreeResourceAmount</c> paired with
    /// <c>FutureResourceAmount</c> inside <c>ResourceBucket</c>) by applying the exact edit delta after
    /// re-verifying all pointer/array guards fail-closed.
    /// </summary>
    internal static bool TrySyncMonoCompanion(IMemorySource source, FieldSpec spec, string? oldValue, string newValue)
    {
        if (spec.CompanionFieldAddress == 0 || spec.CompanionMonoType == 0) return false;
        // Re-verify all pointer/array chain guards fail-closed before touching companion memory.
        if (spec.ExtraChainGuards is { Count: > 0 } guards)
        {
            foreach (var g in guards)
            {
                var live = new byte[g.Bytes.Length];
                if (!source.Read(g.Address, live, live.Length) || !live.AsSpan().SequenceEqual(g.Bytes))
                    return false;
            }
        }
        if (spec.StaticSlotAddress != 0 && spec.ObjectAddress != 0)
        {
            var objBuf = new byte[8];
            if (!source.Read(spec.StaticSlotAddress, objBuf, 8)
                || BinaryPrimitives.ReadUInt64LittleEndian(objBuf) != spec.ObjectAddress)
                return false;
        }
        if (!double.TryParse(newValue, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double targetVal)
            || !double.IsFinite(targetVal))
            return false;
        if (!double.TryParse(oldValue, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double prevVal)
            || !double.IsFinite(prevVal) || targetVal == prevVal)
            return false;

        int byteSize = spec.CompanionMonoType is MonoTypeI8 or MonoTypeU8 or MonoTypeR8 ? 8 : 4;
        var curBytes = new byte[byteSize];
        if (!source.Read(spec.CompanionFieldAddress, curBytes, byteSize)) return false;

        double curComp = spec.CompanionMonoType switch
        {
            MonoTypeI4 => BinaryPrimitives.ReadInt32LittleEndian(curBytes),
            MonoTypeU4 => BinaryPrimitives.ReadUInt32LittleEndian(curBytes),
            MonoTypeI8 => BinaryPrimitives.ReadInt64LittleEndian(curBytes),
            MonoTypeR4 => BinaryPrimitives.ReadSingleLittleEndian(curBytes),
            MonoTypeR8 => BinaryPrimitives.ReadDoubleLittleEndian(curBytes),
            _ => double.NaN
        };
        if (!double.IsFinite(curComp)) return false;

        // A large gap may represent reserved stock. Do not copy the total over the free amount.
        double desired = Math.Max(0d, curComp + (targetVal - prevVal));
        if (!double.IsFinite(desired) || (spec.CompanionMonoType == MonoTypeR4 && desired > float.MaxValue)) return false;

        var outBytes = new byte[byteSize];
        switch (spec.CompanionMonoType)
        {
            case MonoTypeI4:
                BinaryPrimitives.WriteInt32LittleEndian(outBytes, (int)Math.Clamp(Math.Round(desired), int.MinValue, int.MaxValue));
                break;
            case MonoTypeU4:
                BinaryPrimitives.WriteUInt32LittleEndian(outBytes, (uint)Math.Clamp(Math.Round(desired), 0, uint.MaxValue));
                break;
            case MonoTypeI8:
                BinaryPrimitives.WriteInt64LittleEndian(outBytes, (long)Math.Clamp(Math.Round(desired), long.MinValue, long.MaxValue));
                break;
            case MonoTypeR4:
                BinaryPrimitives.WriteSingleLittleEndian(outBytes, (float)desired);
                break;
            case MonoTypeR8:
                BinaryPrimitives.WriteDoubleLittleEndian(outBytes, desired);
                break;
            default:
                return false;
        }
        return source.Write(spec.CompanionFieldAddress, outBytes);
    }

    static bool TryFindMonoStructPrimaryAmountField(
        BoundedReader reader, MonoLayout layout, ulong structKlass,
        out string fieldName, out byte tkOut, out int unboxedOffOut,
        out (string TargetType, double Min, double Max, bool IntOnly) scalarOut,
        out int companionOffOut, out byte companionTkOut)
    {
        fieldName = ""; tkOut = 0; unboxedOffOut = -1; scalarOut = default;
        companionOffOut = -1; companionTkOut = 0;
        if (!TryReadMonoClassFieldCount(reader, layout, structKlass, out int fc) || fc <= 0 || fc > 32) return false;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase)) return false;

        var candidates = new List<(int Score, string Name, byte Tk, int UOff, (string TargetType, double Min, double Max, bool IntOnly) Scalar)>();
        for (int i = 0; i < fc; i++)
        {
            ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != structKlass) break;
            if (!TryReadU64(reader, fp, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
            if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
            if (MapScalarType((byte)tk) is not { } sc || sc.TargetType == "Bool") continue;
            if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int rawOff) || rawOff < MonoObjectHeaderBytes || rawOff > 0x180) continue;
            string fn = NormalizeFieldName(ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
            string low = fn.ToLowerInvariant();
            if (low.Contains("storage", StringComparison.Ordinal) || low.Contains("request", StringComparison.Ordinal)
                || low.Contains("reserv", StringComparison.Ordinal) || low.Contains("max", StringComparison.Ordinal)
                || low.Contains("cap", StringComparison.Ordinal))
                continue;

            int score = low switch
            {
                "futureresourceamount" or "availableamount" or "availableresourceamount" => 100,
                "freeresourceamount" => 95,
                "amount" or "count" or "quantity" or "stock" or "balance" => 90,
                "value" or "currentvalue" or "curvalue" => 85,
                _ => 0
            };
            if (score > 0)
                candidates.Add((score, fn, (byte)tk, rawOff - MonoObjectHeaderBytes, sc));
        }
        if (candidates.Count == 0) return false;
        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var primary = candidates[0];
        fieldName = primary.Name;
        tkOut = primary.Tk;
        unboxedOffOut = primary.UOff;
        scalarOut = primary.Scalar;
        // If a sibling same-type amount counter exists in the same struct (e.g. FreeResourceAmount alongside FutureResourceAmount),
        // pair it as a companion field so edits update both HUD availability and free stockpile consistently.
        for (int i = 1; i < candidates.Count; i++)
        {
            if (candidates[i].Tk == primary.Tk && candidates[i].UOff != primary.UOff)
            {
                companionOffOut = candidates[i].UOff;
                companionTkOut = candidates[i].Tk;
                break;
            }
        }
        return true;
    }

    static void TryCollectMonoUnmanagedSlotPointerArray(
        BoundedReader reader, MonoLayout layout,
        string imageName, string ownerClsName, string ownerClsNs, string? singletonMember, string fieldName,
        ulong ownerKlass, ulong ownerVtable, ulong staticSlotAddr, ulong objPtr, ulong objVtable,
        ulong arraySlotAddr, ulong arrPtr, ulong arrVt, ulong arrLen, ulong ptrElemKlass,
        List<FieldSpec> specs, int maxCount,
        string? parentClassName, ulong parentStaticSlotAddr, ulong parentObjAddr,
        IReadOnlyList<Godot4MemoryGuard>? extraChainGuards,
        MonoParallelNameCatalog nameCatalog)
    {
        if (arrLen > 65536) return;
        if (!TryReadU64(reader, ptrElemKlass + (uint)layout.ClassElementClassOffset, out ulong structKlass) || !BoundedReader.Pointer(structKlass))
            return;
        if (!TryReadMonoClassFieldCount(reader, layout, structKlass, out int fc) || fc < 2 || fc > 48)
            return;
        if (!TryReadU64(reader, structKlass + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase))
            return;

        int idOff = -1; byte idTk = 0;
        int amtOff = -1; byte amtTk = 0; (string TargetType, double Min, double Max, bool IntOnly) amtScalar = default;
        int capOff = -1; byte capTk = 0;

        for (int i = 0; i < fc; i++)
        {
            ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != structKlass) break;
            if (!TryReadU64(reader, fp, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
            if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
            if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int rawOff) || rawOff < MonoObjectHeaderBytes || rawOff > 0x200) continue;
            int uOff = rawOff - MonoObjectHeaderBytes;
            string fn = NormalizeFieldName(ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
            string low = fn.ToLowerInvariant();

            if (amtOff < 0 && low is "amount" or "count" or "quantity" or "value" && MapScalarType((byte)tk) is { } sc && sc.TargetType is "Int32" or "Float32" or "Int64")
            {
                amtOff = uOff; amtTk = (byte)tk; amtScalar = sc;
            }
            else if (capOff < 0 && low is "capacity" or "maxamount" or "maxcapacity" && (byte)tk is MonoTypeI4 or MonoTypeR4)
            {
                capOff = uOff; capTk = (byte)tk;
            }
            else if (idOff < 0 && (low is "resourceid" or "itemid" or "typeid" or "id"))
            {
                if ((byte)tk is MonoTypeI2 or MonoTypeU2 or MonoTypeI4 or MonoTypeU4)
                {
                    idOff = uOff; idTk = (byte)tk;
                }
                else if ((byte)tk == MonoTypeValueType && TryReadU64(reader, tPtr + (uint)layout.TypeDataOffset, out ulong idStruct) && BoundedReader.Pointer(idStruct))
                {
                    if (TryReadMonoClassFieldCount(reader, layout, idStruct, out int idFc) && idFc is >= 1 and <= 4
                        && TryReadU64(reader, idStruct + (uint)layout.ClassFieldsOffset, out ulong idFBase) && BoundedReader.Pointer(idFBase))
                    {
                        for (int k = 0; k < idFc; k++)
                        {
                            ulong ifp = idFBase + (ulong)(k * layout.FieldStructSize);
                            if (!TryReadU64(reader, ifp, out ulong itPtr) || !BoundedReader.Pointer(itPtr)) continue;
                            if (!TryReadU16(reader, itPtr + (uint)layout.TypeAttrsOffset, out ushort iAttrs) || (iAttrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
                            if (!TryReadI8(reader, itPtr + (uint)layout.TypeKindOffset, out sbyte itk) || (byte)itk is not (MonoTypeI2 or MonoTypeU2 or MonoTypeI4 or MonoTypeU4)) continue;
                            if (!TryReadI32(reader, ifp + (uint)layout.FieldOffsetOffset, out int iOff) || iOff < MonoObjectHeaderBytes) continue;
                            idOff = uOff + (iOff - MonoObjectHeaderBytes);
                            idTk = (byte)itk;
                            break;
                        }
                    }
                }
            }
        }

        if (idOff < 0 || amtOff < 0) return;

        int scanN = (int)Math.Min(arrLen, 32768UL);
        byte[]? ptrs = ReadBoundedBuffer(reader, arrPtr + ManagedArrayDataOffset, scanN * 8);
        if (ptrs == null) return;

        int slotReadSize = Math.Max(Math.Max(idOff, amtOff), Math.Max(capOff, 0)) + 8;
        var bestByResId = new Dictionary<int, (int SlotIdx, ulong SlotPtr, int Amount, int Cap, int TotalAmount, int SlotCount)>();

        for (int i = 0; i < scanN; i++)
        {
            ulong sp = BinaryPrimitives.ReadUInt64LittleEndian(ptrs.AsSpan(i * 8, 8));
            if (!BoundedReader.Pointer(sp)) continue;
            byte[]? sb = reader.Raw(sp, slotReadSize);
            if (sb == null) continue;

            int resId = idTk switch
            {
                MonoTypeI2 => BinaryPrimitives.ReadInt16LittleEndian(sb.AsSpan(idOff, 2)),
                MonoTypeU2 => BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(idOff, 2)),
                MonoTypeI4 => BinaryPrimitives.ReadInt32LittleEndian(sb.AsSpan(idOff, 4)),
                MonoTypeU4 => (int)BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(idOff, 4)),
                _ => -1
            };
            if (resId is < 0 or > 255) continue;

            int amt = amtTk == MonoTypeI4
                ? BinaryPrimitives.ReadInt32LittleEndian(sb.AsSpan(amtOff, 4))
                : amtTk == MonoTypeR4 ? (int)MathF.Round(BinaryPrimitives.ReadSingleLittleEndian(sb.AsSpan(amtOff, 4))) : 0;
            int cap = capOff >= 0 && capTk == MonoTypeI4
                ? BinaryPrimitives.ReadInt32LittleEndian(sb.AsSpan(capOff, 4))
                : 0;
            if (amt <= 0 || amt > 10_000_000) continue;

            if (!bestByResId.TryGetValue(resId, out var prev))
            {
                bestByResId[resId] = (i, sp, amt, cap, amt, 1);
            }
            else
            {
                bool isBetter = amt > prev.Amount || (amt == prev.Amount && cap > prev.Cap);
                bestByResId[resId] = (
                    isBetter ? i : prev.SlotIdx,
                    isBetter ? sp : prev.SlotPtr,
                    isBetter ? amt : prev.Amount,
                    isBetter ? cap : prev.Cap,
                    prev.TotalAmount + amt,
                    prev.SlotCount + 1);
            }
        }

        if (bestByResId.Count == 0) return;

        var baseGuards = new List<Godot4MemoryGuard>((extraChainGuards?.Count ?? 0) + 3);
        if (extraChainGuards != null) baseGuards.AddRange(extraChainGuards);
        AddU64Guard(baseGuards, arraySlotAddr, arrPtr);
        AddU64Guard(baseGuards, arrPtr, arrVt);
        AddU64Guard(baseGuards, arrPtr + ManagedArrayLengthOffset, arrLen);

        foreach (var (resId, info) in bestByResId.OrderByDescending(static kv => kv.Value.TotalAmount).Take(32))
        {
            if (specs.Count >= maxCount) break;
            string? resolvedName = nameCatalog.TryResolve("Resources", "Settings", resId, 0);
            string cleanLabel = !string.IsNullOrWhiteSpace(resolvedName)
                ? $"Slot_{CleanIdentifierForField(resolvedName)}"
                : $"ResourceSlot_{resId}";

            var slotGuards = new List<Godot4MemoryGuard>(baseGuards.Count + 2);
            slotGuards.AddRange(baseGuards);
            AddU64Guard(slotGuards, arrPtr + ManagedArrayDataOffset + (ulong)(info.SlotIdx * 8), info.SlotPtr);
            byte[] idBytes = idTk is MonoTypeI2 or MonoTypeU2 ? new byte[2] : new byte[4];
            if (idBytes.Length == 2) BinaryPrimitives.WriteInt16LittleEndian(idBytes, (short)resId);
            else BinaryPrimitives.WriteInt32LittleEndian(idBytes, resId);
            slotGuards.Add(new Godot4MemoryGuard(info.SlotPtr + (uint)idOff, idBytes));

            specs.Add(BuildSpec(
                ownerKlass, ownerVtable, staticSlotAddr, objPtr, objVtable, info.SlotPtr + (uint)amtOff,
                imageName, ownerClsName, ownerClsNs, cleanLabel, singletonMember,
                amtTk, amtScalar, parentClassName, parentStaticSlotAddr, parentObjAddr,
                slotGuards));
        }
    }

    static bool TryFindMonoPrimaryScalarField(
        BoundedReader reader, MonoLayout layout, ulong klassPtr,
        out string fieldName, out byte tkOut, out int offsetOut,
        out (string TargetType, double Min, double Max, bool IntOnly) scalarOut)
    {
        fieldName = ""; tkOut = 0; offsetOut = -1; scalarOut = default;
        if (!TryReadMonoClassFieldCount(reader, layout, klassPtr, out int fc) || fc <= 0 || fc > 16) return false;
        if (!TryReadU64(reader, klassPtr + (uint)layout.ClassFieldsOffset, out ulong fBase) || !BoundedReader.Pointer(fBase)) return false;
        for (int i = 0; i < fc; i++)
        {
            ulong fp = fBase + (ulong)(i * layout.FieldStructSize);
            if (!TryReadU64(reader, fp + (uint)layout.FieldParentOffset, out ulong parent) || parent != klassPtr) break;
            if (!TryReadU64(reader, fp, out ulong tPtr) || !BoundedReader.Pointer(tPtr)) continue;
            if (!TryReadU16(reader, tPtr + (uint)layout.TypeAttrsOffset, out ushort attrs)
                || (attrs & (FieldAttrStatic | FieldAttrLiteral)) != 0) continue;
            if (!TryReadI8(reader, tPtr + (uint)layout.TypeKindOffset, out sbyte tk) || tk <= 0) continue;
            if (MapScalarType((byte)tk) is not { } sc || sc.TargetType == "Bool") continue;
            if (!TryReadI32(reader, fp + (uint)layout.FieldOffsetOffset, out int fOff) || fOff < MonoObjectHeaderBytes || fOff > 0x100) continue;
            string fn = NormalizeFieldName(ReadCString(reader, TryReadU64(reader, fp + (uint)layout.FieldNameOffset, out ulong fnp) ? fnp : 0, 64));
            string low = fn.ToLowerInvariant();
            if (low is "value" or "currentvalue" or "curvalue" or "amount" or "count" or "level")
            {
                fieldName = fn; tkOut = (byte)tk; offsetOut = fOff; scalarOut = sc;
                return true;
            }
        }
        return false;
    }

    static string CleanIdentifierForField(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c == '_') sb.Append(c);
            else if (c is ' ' or '-') sb.Append('_');
        }
        return sb.Length >= 2 ? sb.ToString().Trim('_') : raw.Trim();
    }
}
