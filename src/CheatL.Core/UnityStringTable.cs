using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using AssetsTools.NET;

namespace CheatL.Core;

/// <summary>Bounded read of the Localization package's little-endian StringTable payload.
/// Never instantiate MonoBehaviour objects or follow references outside this asset.</summary>
internal static partial class UnityAssetLocalizationLoader
{
    const int MaxTableRows = 65_536;
    static readonly UTF8Encoding StrictTableUtf8 = new(false, true);

    // Script references in Addressables bundles often belong to a different file.
    // Accept structural evidence only when all identifying member names exist.
    static string? TableKind(AssetsFile file, AssetFileInfo info)
    {
        if (!file.Metadata.TypeTreeEnabled || (uint)info.TypeIdOrIndex >= file.Metadata.TypeTreeTypes.Count)
            return null;
        var type = file.Metadata.TypeTreeTypes[info.TypeIdOrIndex];
        if (type.Nodes is not { Count: > 0 and <= 4096 } nodes || type.StringBufferBytes is not { Length: <= 262144 } strings)
            return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (node.NameStrOffset >= strings.Length) continue; // Exclude common built-in field names.
            names.Add(node.GetNameString(strings));
        }
        if (names.Contains("m_TableData") && names.Contains("m_LocaleId") && names.Contains("m_Localized")
            && names.Contains("m_SharedData") && names.Contains("m_Id")) return "StringTable";
        if (names.Contains("m_TableCollectionName") && names.Contains("m_Entries") &&
            names.Contains("m_Id") && names.Contains("m_Key")) return "SharedTableData";
        return null;
    }

    ref struct TableCursor(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> rest = data;
        public int Int()
        {
            if (rest.Length < 4) throw new InvalidDataException();
            int value = BinaryPrimitives.ReadInt32LittleEndian(rest);
            rest = rest[4..];
            return value;
        }

        public long Long() => (uint)Int() | ((long)Int() << 32);

        public string Text(int bound)
        {
            int length = Int();
            if ((uint)length > bound) throw new InvalidDataException();
            int size = (length + 3) & ~3;
            if (size > rest.Length || rest[length..size].ContainsAnyExcept((byte)0))
                throw new InvalidDataException();
            var value = StrictTableUtf8.GetString(rest[..length]);
            rest = rest[size..];
            if (value.Contains('\0')) throw new InvalidDataException();
            return value;
        }

        public void EmptyMetadata()
        {
            // Nonempty managed metadata requires a reference registry and a schema we do not infer.
            if (Int() != 0) throw new InvalidDataException();
        }

        public Dictionary<long,string> Entries()
        {
            int count = Int();
            if (count is <= 0 or > MaxTableRows || count > rest.Length / 16) throw new InvalidDataException();
            var entries = new Dictionary<long,string>(count);
            for (int i = 0; i < count; i++)
            {
                long id = Long();
                if (id == 0 || !entries.TryAdd(id, Text(65536))) throw new InvalidDataException();
                EmptyMetadata();
            }
            return entries;
        }

        public bool AtEnd() => rest.IsEmpty || (rest.Length == 8 && Int() == 2 && Int() == 0);
    }

    static Dictionary<long,string>? ReadSharedTable(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var c = new TableCursor(bytes);
            if (c.Text(512).Length == 0 || !Guid.TryParse(c.Text(64), out _)) return null;
            var rows = c.Entries();
            c.EmptyMetadata();
            if (!c.AtEnd() || rows.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.Count)
                return null;
            return rows;
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException) { return null; }
    }

    internal static bool TryParseStringTablePayload(ReadOnlySpan<byte> bytes, string[] aliases,
        Dictionary<string,string> map, int maxEntries, Func<long,Dictionary<long,string>?>? resolveShared = null)
    {
        if (bytes.Length is < 24 or > MaxI2PayloadBytes || map.Count >= maxEntries) return false;
        try
        {
            var c = new TableCursor(bytes);
            string locale = c.Text(32).Replace('_','-').ToLowerInvariant();
            if (locale.Length == 0 || !locale.All(ch => char.IsAsciiLetter(ch) || ch == '-') ||
                !aliases.Any(a => a.Replace('_','-').Equals(locale, StringComparison.OrdinalIgnoreCase)))
                return false;
            int file = c.Int();
            long shared = c.Long();
            if (file < 0 || shared == 0) return false;
            c.EmptyMetadata();
            var rows = c.Entries();
            if (!c.AtEnd()) return false;
            var keys = file == 0 ? resolveShared?.Invoke(shared) : null;
            var staged = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, value) in rows)
            {
                if (keys != null && keys.TryGetValue(id, out string? key))
                    GameLocalizationResolver.AddNameEntry(staged, key, value);
                GameLocalizationResolver.AddNameEntry(staged, id.ToString(CultureInfo.InvariantCulture), value);
            }
            foreach (var (key, value) in staged)
            {
                if (map.Count >= maxEntries) break;
                map.TryAdd(key, value);
            }
            return staged.Count > 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException) { return false; }
    }
}
