namespace CheatL.Core;

public static partial class TrainerCatalog
{
    // Match whole affixes only. In particular "island", "haste" and "candy" aren't flags.
    static readonly Dictionary<string,string[]> Affixes = new(StringComparer.Ordinal)
    {
        ["cur"]   = ["当前","目前","Current","現在","현재","Сейчас","Actual"],
        ["max"]   = ["最大","最大","Max","最大","최대","Максимум","Máximo"],
        ["base"]  = ["基础","基礎","Base","基本","기본","Базовое значение","Base"],
        ["bonus"] = ["额外","額外","Bonus","追加","추가","Бонус","Bonificación"],
        ["mult"]  = ["倍率","倍率","Multiplier","倍率","배율","Множитель","Multiplicador"],
        ["rate"]  = ["比率","比率","Rate","割合","비율","Доля","Tasa"],
        ["cost"]  = ["消耗","消耗","Cost","消費","소모량","Затраты","Coste"],
        ["regen"] = ["回复","回復","Recovery","回復","회복","Восстановление","Recuperación"],
        ["cd"]    = ["冷却时间","冷卻時間","Cooldown","再使用時間","재사용 대기시간","Перезарядка","Tiempo de espera"],
        ["pct"]   = ["百分比","百分比","Percentage","割合 (%)","백분율","Процент","Porcentaje"],
        ["is"]    = ["是否","是否","Active?","状態","상태","Состояние","Estado"],
        ["has"]   = ["是否拥有","是否擁有","Owned?","所持","보유 여부","Наличие","Posesión"],
        ["can"]   = ["能否","能否","Allowed?","使用可否","가능 여부","Доступность","Disponible"],
        ["count"] = ["数量","數量","Count","個数","개수","Количество","Cantidad"],
        ["limit"] = ["上限","上限","Limit","上限","상한","Лимит","Límite"],
        ["delay"] = ["延迟","延遲","Delay","遅延","지연","Задержка","Retraso"],
        ["duration"] = ["持续时间","持續時間","Duration","持続時間","지속 시간","Длительность","Duración"],
        ["chance"] = ["几率","機率","Chance","確率","확률","Шанс","Probabilidad"],
        ["range"] = ["范围","範圍","Range","範囲","범위","Дальность","Alcance"],
        ["radius"] = ["半径","半徑","Radius","半径","반경","Радиус","Radio"],
        ["scale"] = ["系数","係數","Scale","係数","배율","Коэффициент","Escala"],
        ["level"] = ["等级","等級","Level","レベル","레벨","Уровень","Nivel"],
        ["points"] = ["点数","點數","Points","ポイント","포인트","Очки","Puntos"]
    };

    static int LocaleIndex(string lang) => lang switch
    {
        "zh-TW"=>1, "en-US"=>2, "ja-JP"=>3, "ko-KR"=>4, "ru-RU"=>5, "es-ES"=>6, _=>0
    };

    internal static string GuessPrefix(string lang) => lang switch
    {
        "zh-TW"=>"推測：", "en-US"=>"Likely: ", "ja-JP"=>"推定：", "ko-KR"=>"추정: ",
        "ru-RU"=>"Предположительно: ", "es-ES"=>"Estimación: ", _=>"推测："
    };

    internal static string? ComposeName(string member, string lang)
    {
        if (string.IsNullOrWhiteSpace(member)) return null;
        int lastDot = member.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < member.Length - 1)
            member = member[(lastDot + 1)..];
        if (member.Length is < 3 or > 96 || member.Any(c => !char.IsAsciiLetter(c) && c != '_')) return null;
        string stem = EngineFieldNames.StripMemberPrefixes(member);
        if (stem.Length < 3) return null;
        var parts = TrainerFieldLocalization.TokenizeIdentifier(stem);
        if (parts.Count < 2 || parts.Count > 6 ||
            !string.Join("",parts).Equals(stem.Replace("_",""),StringComparison.OrdinalIgnoreCase)) return null;
        string? prefix = parts[0] switch
        {
            "current" => "cur", "maximum" => "max",
            "cur" or "max" or "base" or "bonus" or "is" or "has" or "can" => parts[0], _ => null
        };
        if (prefix != null) parts.RemoveAt(0);
        var suffixes = new List<string>(2);
        while (parts.Count > 1 && suffixes.Count < 2)
        {
            var tail = parts[^1] switch
            {
                "multiplier" => "mult", "percent" => "pct", "cooldown" => "cd",
                "amount" or "cnt" => "count", "cap" => "limit", "factor" or "ratio" => "scale",
                "lv" or "lvl" => "level", "pts" or "point" => "points",
                "mult" or "rate" or "cost" or "regen" or "cd" or "pct"
                    or "count" or "limit" or "delay" or "duration" or "chance"
                    or "range" or "radius" or "scale" or "level" or "points" => parts[^1],
                _ => null
            };
            if (tail == null) break;
            if (suffixes.Contains(tail)) return null;
            suffixes.Insert(0,tail);
            parts.RemoveAt(parts.Count - 1);
        }
        if (prefix == null && suffixes.Count == 0) return null;
        if (parts.Any(p=>p is "ui" or "debug" or "timer" or "network" or "hud" or "online" || Affixes.ContainsKey(p))) return null;
        var key = string.Concat(parts);
        int i = LocaleIndex(lang);
        if (prefix == "can" && key == "jump" && suffixes.Count == 0)
            return new[] { "能否跳跃","能否跳躍","Can jump","ジャンプ可能","점프 가능","Может прыгать","Puede saltar" }[i];
        if (prefix == "is" && key == "invisible" && suffixes.Count == 0)
            return new[] { "是否隐身","是否隱身","Invisible","透明状態","투명 상태","Невидимость","Invisible" }[i];
        var name = GameplayVocabulary.Lookup(key,lang,compose:false) ?? TrainerFieldLocalization.GlossaryToken(key,lang);
        if (name == null) return null;
        if (i <= 1)
            return (prefix == null ? "" : Affixes[prefix][i]) + name + string.Concat(suffixes.Select(s => Affixes[s][i]));
        if (prefix != null) suffixes.Insert(0,prefix);
        return string.Join(" · ", new[] { name }.Concat(suffixes.Select(s => Affixes[s][i])));
    }

    public static string LocalizedTitle(EngineAttribute field, string language, GameLocalizationResolver official) =>
        official.ResolveAttribute(field) ?? LocalizedTitle(field, language);
}
