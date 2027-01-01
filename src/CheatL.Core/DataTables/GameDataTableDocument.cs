using System.Globalization;
using System.Text;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.DataTables;

public enum GameDataTableFormat { SectionKeyValue, Csv, Tsv, Json, Xml, IdNames, Yaml, Toml }

/// <summary>SlotId identifies an occurrence, not a key: duplicate keys remain independent.</summary>
public sealed record GameDataTableField(string SlotId, string Name, string ValueType, string OriginalValue,
    int LineNumber, int ColumnIndex)
{
    public bool IsNumeric => ValueType is "Integer" or "Float";
    internal static string Classify(string value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
        || ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)
        ? "Integer" : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && double.IsFinite(n)
        ? "Float" : bool.TryParse(value, out _) ? "Boolean" : "Text";
}

public sealed record GameDataTableRecord(int RecordIndex, string StableId, string Section, string DisplayKey,
    IReadOnlyList<GameDataTableField> Fields);

public sealed class GameDataTableDocument
{
    internal GameDataTableDocument(string path, SaveFileSnapshot snapshot, TableText text, GameDataTableFormat format,
        IReadOnlyList<GameDataTableRecord> records, IReadOnlyDictionary<string, TableSlot> slots)
    {
        FilePath = path; Snapshot = snapshot; Text = text; Format = format; Records = records; Slots = slots;
    }
    public string FilePath { get; }
    public string Sha256 => Snapshot.Sha256;
    /// <summary>Identity of the whole file replaced by the writer, including sibling ZIP entries.</summary>
    public string FileSha256 => ArchiveSnapshot?.Sha256 ?? Sha256;
    public int Length => Snapshot.Bytes.Length;
    public DateTime LastWriteUtc => Snapshot.LastWriteUtc;
    public string EncodingName => Text.Name;
    public string NewLine => Text.NewLine;
    public GameDataTableFormat Format { get; }
    public IReadOnlyList<GameDataTableRecord> Records { get; }
    // Build the immutable row projections once. Search does not bind or allocate a view per cell.
    string[]? searchRows;
    public IReadOnlyList<int> FindRows(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        if (query.Length>256) throw new ArgumentException("请缩短搜索词。",nameof(query));
        var tokens=query.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length>16) throw new ArgumentException("请缩短搜索词。",nameof(query));
        var index=LazyInitializer.EnsureInitialized(ref searchRows,()=>Records.Select(row=>
            string.Join('\u001f',row.Fields.Select(f=>f.OriginalValue))).ToArray());
        var result=new List<int>();
        for (int i=0;i<index.Length;i++)
        {
            bool match=true;
            foreach (var token in tokens)
                if (!index[i].Contains(token,StringComparison.OrdinalIgnoreCase)) {match=false;break;}
            if (match) result.Add(i);
        }
        return result;
    }

    // Preserve occurrence IDs rather than assuming display names are unique.
    public IReadOnlyList<SaveFieldNode> AsSaveFields() => Records.Select(row=>
        new SaveFieldNode(row.StableId,row.DisplayKey,"Row","",false,"",
            row.Fields.Select(f=>new SaveFieldNode(f.SlotId,f.Name,f.ValueType,f.OriginalValue,true,"",[])).ToArray())).ToArray();

    public int FieldCount => Slots.Count;
    public string FormatLabel => Format switch
    {
        GameDataTableFormat.Toml => "TOML", GameDataTableFormat.Yaml => "YAML",
        GameDataTableFormat.SectionKeyValue => "分节 KV", GameDataTableFormat.IdNames => "竖线对照表", _ => Format.ToString()
    };
    internal SaveFileSnapshot Snapshot { get; }
    internal SaveFileSnapshot? ArchiveSnapshot { get; init; }
    internal string? ZipArchivePath { get; init; }
    internal string? ZipEntryPath { get; init; }
    internal TableText Text { get; }
    internal IReadOnlyDictionary<string, TableSlot> Slots { get; }
}

internal sealed record TableSlot(GameDataTableField Field, int Offset, int Length, Func<string, byte[]> Encode);

internal sealed record TableText(string Value, Encoding Encoding, string Name, byte[] Bom, string NewLine)
{
    internal byte[] Encode(string value) => [.. Bom, .. Encoding.GetBytes(value)];

    internal static TableText Decode(byte[] bytes)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding encoding;
        string name;
        int bom;
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0, 0 }) || bytes.AsSpan().StartsWith(new byte[] { 0, 0, 0xFE, 0xFF }))
            throw new InvalidDataException("未支持 UTF-32 数据表。");
        if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) { encoding = new UTF8Encoding(false, true); name = "UTF-8-BOM"; bom = 3; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE })) { encoding = new UnicodeEncoding(false, false, true); name = "UTF-16 LE"; bom = 2; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF })) { encoding = new UnicodeEncoding(true, false, true); name = "UTF-16 BE"; bom = 2; }
        else
        {
            bom = 0;
            encoding = new UTF8Encoding(false, true); name = "UTF-8";
            try { _ = encoding.GetString(bytes); }
            catch (DecoderFallbackException)
            {
                var candidates = new List<(Encoding Encoding, string Name, double Score)>();
                foreach (var candidate in new[] { (950, "Big5"), (54936, "GB18030") })
                {
                    var legacy = Encoding.GetEncoding(candidate.Item1, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                    try
                    {
                        string decoded = legacy.GetString(bytes);
                        if (legacy.GetBytes(decoded).AsSpan().SequenceEqual(bytes)) candidates.Add((legacy, candidate.Item2, LanguageScore(decoded)));
                    }
                    catch (ArgumentException) { }
                }
                if (candidates.Count == 0) throw new InvalidDataException("数据表编码不是受支持的明文编码。");
                var best = candidates.OrderByDescending(c => c.Score).First();
                encoding = best.Encoding; name = best.Name;
            }
        }
        string text = encoding.GetString(bytes.AsSpan(bom));
        if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException("文件含二进制控制字符。");
        int first = text.IndexOfAny(['\r', '\n']);
        string newline = first < 0 ? "\n" : text[first] == '\n' ? "\n" : text.AsSpan(first).StartsWith("\r\r\n")
            ? "\r\r\n" : text.AsSpan(first).StartsWith("\r\n") ? "\r\n" : "\r";
        return new(text, encoding, name, bytes[..bom], newline);
    }

    // Both legacy encodings can round-trip the same byte sequence. This is a language heuristic,
    // not proof of an encoding. Edits must still round-trip through the detected encoding.
    static double LanguageScore(string text)
    {
        const string common = "的一是不了人在有我他這这個个們们中來来上大為为和國国地到以說说時时要就出會会可也你對对生能而子那得於于著着下自之年過过發发後后作裡里用道行所然家種种事成方多經经去法學学如都同現现當当沒没動动面起看定天分還还進进好小部其些主樣样理心她本前開开但因只從从想實实日軍军者意無无力它與与長长把機机十民第公此已工使情明性知全三又關关點点正業业外將将兩两高間间由問问很最重並并物手應应戰战向頭头文體体政美相見见被利什二等產产或新己制身果加西斯月話话合回特代內内信表化老給给世位次度門门任常先海通教兒儿原東东聲声提立及比員员解水名真論论處处走義义各入幾几口認认條条平系氣气題题活爾尔更別别打女變变四神總总何電电數数安少報报才結结反受目太量再感建務务做接必場场件計计管期市直德資资命山金指克許许統统區区保至隊队形社便空決决治展馬马科司五基眼書书非則则聽听白卻却界達达光放強强即像難难且權权思王象完設设式色路記记南品住告類类求據据程北邊边死張张該该交規规萬万取拉格望覺觉術术領领共確确傳传師师觀观清今切院讓让識识候帶带導导爭争運运笑飛飞風风收根每字料設设定檔档備备註注類类數数值攻擊击防禦御級级稱称無无效賣卖買买單单裝装劍剑鐵铁聖圣龍龙寶宝藥药錢钱點点說说測测試试簡简繁體体劃划標标號号";
        double score = 0;
        foreach (char c in text)
        {
            if (c < 128) continue;
            score += common.Contains(c) ? 4 : c is >= '\u4e00' and <= '\u9fff' ? .4 : char.IsSurrogate(c) || c is >= '\ue000' and <= '\uf8ff' ? -8 : -1;
        }
        return score;
    }
}
