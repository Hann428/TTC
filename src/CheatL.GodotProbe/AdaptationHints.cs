// SPDX-License-Identifier: GPL-3.0-or-later
// Reviewed SQLite export: advisory ranking only, never ownership/write policy.
using System.Globalization;
using System.Text.Json;
using CheatL.Core;
using static CheatL.Core.EngineFieldNames;
namespace CheatL.GodotProbe;

public sealed class AdaptationHints
{
    [Flags]
    internal enum LiveClues
    {
        None = 0, Health = 1, Maximum = 2, Money = 4, Movement = 8, Inventory = 16, Lives = 32, Score = 64, Experience = 128
    }

    public sealed record Evidence(string Path,string Sha256,string Level);
    public sealed record Hint(string Id,string GameId,string EngineFamily,string EngineBuild,string GameBuild,
        string ObjectPattern,string FieldPattern,string Semantic,string ValueRole,string Outcome,string Ownership,
        string Limitation,string ValueType,IReadOnlyList<Evidence> Evidence,string ExecutableSha256 = "",string ScriptSha256 = "");
    sealed record Export(int SchemaVersion,string Purpose,IReadOnlyList<Hint> Hints);
    readonly Hint[] hints;
    readonly string engineBuild;
    readonly string executableSha256;
    public string Status { get; }
    public AdaptationHints(IEnumerable<Hint> records,string engineBuild,string executableSha256 = "")
    {
        this.engineBuild=engineBuild;
        this.executableSha256=IsDigest(executableSha256)?executableSha256:"";
        string series=string.Join('.',engineBuild.Split('.').Take(2));
        hints=records.Where(h=>h is {EngineFamily:"Godot",EngineBuild:not null} && string.Join('.',h.EngineBuild.Split('.').Take(2))==series
            && h.ObjectPattern is {Length:>0 and <=128} && h.FieldPattern is {Length:<=128} && h.Semantic is {Length:<=128}
            && h.Evidence is {Count:>0 and <=16} && h.Evidence.All(e=>e is {Path.Length:>0 and <=256} && IsDigest(e.Sha256))
            && h.Outcome is "read_confirmed" or "display_confirmed" or "functional_confirmed").Take(200).ToArray();
        Status=$"适配案例 {hints.Length} 条用于候选排序；字段推测需核对程序与当前字段";
    }
    static bool IsDigest(string? digest)=>digest is {Length:64} && digest.All(char.IsAsciiHexDigit)
        && digest.Any(c=>c!='0');

    public static AdaptationHints Load(string engineBuild,string? path=null,string executableSha256="")
    {
        path??=Path.Combine(AppContext.BaseDirectory,"adaptation-hints.json");
        try
        {
            using var stream = File.OpenRead(path);
            if(stream.Length>1048576)return new([],engineBuild,executableSha256);
            using var reader = new StreamReader(stream);
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { AllowDuplicateProperties=false };
            var data=JsonSerializer.Deserialize<Export>(reader.ReadToEnd(),options);
            if(data is not {SchemaVersion:1,Purpose:"candidate_ranking_only",Hints.Count:<=200})return new([],engineBuild,executableSha256);
            return new(data.Hints,engineBuild,executableSha256);
        }
        catch(Exception ex) when(ex is IOException or JsonException or UnauthorizedAccessException)
        {return new([],engineBuild,executableSha256);}
    }
    IEnumerable<Hint> Matching(string path)=>hints.Where(h=>path.Contains(h.ObjectPattern,StringComparison.OrdinalIgnoreCase));
    public int Score(string path)=>Matching(path).Select(h=>h.ValueRole=="current"?30:h.ValueRole=="notification_copy"?3:10).DefaultIfEmpty(0).Max();

    // One readable scalar can surface an object even when its other stats live elsewhere.
    internal static LiveClues ReadLiveClues(IReadOnlyList<EngineAttribute> fields)
    {
        LiveClues clues = LiveClues.None;
        foreach (var field in fields) clues |= ReadLiveClue(field);
        return clues;
    }

    internal static LiveClues ReadLiveClue(EngineAttribute field)
    {
        if (ReadLiveNumber(field) is not { } value || value < 0) return LiveClues.None;
        string name = field.Name;
        if (DictionaryKey(name) is { } key)
        {
            string[] parts = key.Split('.');
            if (parts.Any(part => part.Length == 0 || !part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                || parts.Take(parts.Length - 1).Any(IsNonLiveScope)
                || IsNonLiveScope(name[..name.IndexOf('[', StringComparison.Ordinal)])) return LiveClues.None;
            name = parts[^1];
        }
        string token = Normalize(name);
        bool integer = field.Type is "Int32" or "Int64";
        return token switch
        {
            _ when IsCurrentHealth(token) => LiveClues.Health,
            "maximumhealth" or "maxhealth" or "maxhp" when value > 0 => LiveClues.Maximum,
            _ when IsMoney(token) => LiveClues.Money,
            "experience" or "currentexperience" or "xp" or "currentxp" => LiveClues.Experience,
            "movementspeed" or "movespeed" or "walkspeed" or "runspeed" => LiveClues.Movement,
            "lives" or "currentlives" or "remaininglives" or "livesleft" when integer => LiveClues.Lives,
            "points" or "score" or "currentscore" or "runscore" or "pickupcount" or "collectiblecount" when integer => LiveClues.Score,
            _ when value == Math.Truncate(value) && IsInventoryQuantity(field.Name) => LiveClues.Inventory,
            _ => LiveClues.None
        };
    }

    internal static double? ReadLiveNumber(EngineAttribute field)
    {
        if (field.Value is not { } text || text.Contains('\0')) return null;
        var culture = CultureInfo.InvariantCulture;
        return field.Type switch
        {
            "Int32" when int.TryParse(text, NumberStyles.Integer, culture, out int narrow) => narrow,
            "Int64" when long.TryParse(text, NumberStyles.Integer, culture, out long wide) => wide,
            "Float32" when float.TryParse(text, NumberStyles.Float, culture, out float single) && float.IsFinite(single) => single,
            "Float64" when double.TryParse(text, NumberStyles.Float, culture, out double real) && double.IsFinite(real) => real,
            _ => null
        };
    }

    internal static HashSet<string> ReadHealthPairs(IReadOnlyList<EngineAttribute> fields)
    {
        string Scope(string name)
        {
            if (DictionaryKey(name) is not { } key) return "";
            int separator = key.LastIndexOf('.');
            string container = name[..(name.Length - key.Length - 2)];
            return separator < 0 ? container : container + key[..(separator + 1)];
        }
        var pairs = new HashSet<string>(StringComparer.Ordinal);
        var scopes = fields.Select(field => (Field: field, Clue: ReadLiveClue(field)))
            .Where(field => field.Clue is LiveClues.Health or LiveClues.Maximum)
            .GroupBy(field => Scope(field.Field.Name), StringComparer.Ordinal);
        foreach (var scope in scopes)
        {
            var current = scope.Where(item => item.Clue == LiveClues.Health).Take(2).ToArray();
            var maximum = scope.Where(item => item.Clue == LiveClues.Maximum).Take(2).ToArray();
            // Mixed aliases and inverted values can still be inspected, but neither
            // supports a stronger pairing signal solely from the field names.
            if (current.Length != 1 || maximum.Length != 1 || !WithinHealthRange(current[0].Field, maximum[0].Field))
                continue;
            pairs.Add(current[0].Field.Name);
            pairs.Add(maximum[0].Field.Name);
        }
        return pairs;
    }

    internal static bool WithinHealthRange(EngineAttribute current, EngineAttribute maximum)
    {
        if (current.Type is ("Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64")
            && maximum.Type is ("Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64")
            && long.TryParse(current.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long currentInteger)
            && long.TryParse(maximum.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long maximumInteger))
            return currentInteger <= maximumInteger;
        if (current.Type == "UInt64" && maximum.Type == "UInt64"
            && ulong.TryParse(current.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong curU64)
            && ulong.TryParse(maximum.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong maxU64))
            return curU64 <= maxU64;
        return double.TryParse(current.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double curNum)
            && double.TryParse(maximum.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double maxNum)
            && double.IsFinite(curNum) && double.IsFinite(maxNum)
            && curNum <= maxNum;
    }

    internal static bool HasActorName(string path) => path.Split('/', '.', ':').Any(part =>
        Normalize(part) is "player" or "localplayer" or "playercontroller" or "avatar" or "playablecharacter");

    internal static int LiveScore(LiveClues clues)
        => System.Numerics.BitOperations.PopCount((uint)clues)
            + System.Numerics.BitOperations.PopCount((uint)(clues & (LiveClues.Health | LiveClues.Money)));

    internal static string DescribeLiveClues(LiveClues clues)
    {
        var names = new List<string>();
        if ((clues & LiveClues.Health) != 0) names.Add("当前生命");
        if ((clues & LiveClues.Maximum) != 0) names.Add("最大生命");
        if ((clues & LiveClues.Money) != 0) names.Add("金钱");
        if ((clues & LiveClues.Movement) != 0) names.Add("移动速度");
        if ((clues & LiveClues.Inventory) != 0) names.Add("库存数量");
        if ((clues & LiveClues.Lives) != 0) names.Add("剩余生命次数");
        if ((clues & LiveClues.Score) != 0) names.Add("分数／计数");
        if ((clues & LiveClues.Experience) != 0) names.Add("经验值");
        return string.Join("、", names);
    }
    public EngineAttribute Describe(string path,EngineAttribute field) => Describe(path,field,null);

    internal IReadOnlyList<EngineAttribute> DescribeFields(string path, IReadOnlyList<EngineAttribute> fields,
        Func<string?> readScriptDigest)
    {
        var scriptDigest = new Lazy<string?>(readScriptDigest);
        return fields.Select(field => Describe(path, field, scriptDigest)).ToArray();
    }

    EngineAttribute Describe(string path,EngineAttribute field,Lazy<string?>? scriptDigest)
    {
        if(field.Type.StartsWith("NativeVariant",StringComparison.Ordinal))return field;
        var candidates=Matching(path).Where(h=>h.FieldPattern.Length>0
            && h.FieldPattern.Equals(field.Name,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(candidates.Length==0)return field;

        EngineAttribute Need(string message)=>field with {Note=field.Note+" · 待补证 · "+message};
        var exact=candidates.Where(h=>h.ObjectPattern==path && h.FieldPattern==field.Name).ToArray();
        if(exact.Length==0)return Need("请核对完整对象路径和字段名。");
        var sameBuild=exact.Where(h=>h.EngineBuild==engineBuild && executableSha256.Length>0
            && string.Equals(h.ExecutableSha256,executableSha256,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(sameBuild.Length==0)return Need("请核对当前引擎版本和游戏程序摘要是否与案例一致。");
        var typed=sameBuild.Where(h=>h.ValueType==field.Type && h.ValueType!="unknown").ToArray();
        if(typed.Length==0)return Need("请核对同一字段的实际读取类型。");
        bool native = path.StartsWith("native://", StringComparison.Ordinal);
        if (!native)
        {
            var registered = typed.Where(h => IsDigest(h.ScriptSha256)).ToArray();
            if (registered.Length == 0) return Need("请登记案例对应脚本的 SHA-256。");
            var observed = scriptDigest?.Value;
            typed = registered.Where(h => observed != null && h.ScriptSha256.Equals(observed, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (typed.Length == 0) return Need("请核对当前 PCK 的脚本条目、映射和摘要，再重新识别。");
        }
        if(typed.Select(h=>(h.Semantic,h.ValueRole)).Distinct().Count()>1)
            return Need(typed.Select(h=>h.ValueRole).Distinct().Count()>1
                ? "案例口径冲突，请对照同一对象的基础值、总计或相应面板。"
                : "案例含义冲突，请观察同一对象在一次明确事件前后的字段变化。");
        var hint=typed[0];
        if(string.IsNullOrWhiteSpace(hint.Semantic) || hint.Semantic=="unknown")return field;
        string resourceEvidence = native ? "" : "已核对磁盘脚本摘要。";
        return field with {Label="推测："+hint.Semantic,Note=field.Note+$" · 案例 {hint.Id}（{hint.ValueRole}）；{hint.Limitation}；来源 {hint.Evidence[0].Path}。{resourceEvidence}本次玩家归属与实际效果待核对。"};
    }
}
