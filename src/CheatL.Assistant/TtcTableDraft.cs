namespace CheatL.Assistant;

/// <summary>Builds bounded system/user prompts containing the built-in TTC table schema spec for any OpenAI-compatible AI API.</summary>
public static class TtcTableSpecification
{
    public const int MaxUserRequestLength = AiDraft.MaxInputChars;
    public const int MaxContextLength = AiDraft.MaxInputChars;

    public const string SystemInstructions =
        "你是 Cheat L（添添自适应修改器）的 TTC 修改表生成助手。你必须严格依据下方《cheatl.ttc_table/1 规范》输出**单个合法 JSON 对象**（可用 ```json 代码块包裹），不要编造未见过的内存地址或未核实偏移。\n"
        + "【规范摘要】\n"
        + "1. 顶层键仅允许：schema(\"cheatl.ttc_table/1\")、pack_name(<=120字)、created_utc(ISO8601 UTC且以Z结尾)、game_hint({\"process_name\",\"engine_family\"})、entries(<=256项)、game_note(可选<=240字)、author_version_note(可选<=240字)。\n"
        + "2. game_hint.engine_family 只能取 \"unreal\"、\"godot3\"、\"godot4\"、\"generic\"（Unity、RPGMaker、原生 C++ 或未知引擎统一填 \"generic\"，并在 author_version_note 注明实际引擎）。\n"
        + "3. entries 每项键仅允许：id(1..64位ASCII字母数字-_且不重复)、label(中文名称<=120字)、group(可选分组<=40字)、binding_kind(\"engine_field\" 或 \"session_address\")、value_type(\"Byte\"|\"Int16\"|\"UInt16\"|\"Int32\"|\"Int64\"|\"Float32\"|\"Float64\"|\"Bool\")、target_value(目标数值字符串或\"\"，Bool只能\"true\"/\"false\"/\"\")、lock_preferred(布尔)、engine_field(仅 engine_field 必填，点分或索引标识)、session_only(仅 session_address 必填 true)。\n"
        + "4. 防幻觉硬规则：\n"
        + "- binding_kind=\"engine_field\" 时严禁带 session_only 或 last_observed；优先从参考数据已列出的真实字段中挑选。\n"
        + "- 若未连接游戏或纯原生无具名字段，严禁虚构内存地址；用 binding_kind=\"session_address\", session_only=true, value_type!=\"Bool\" 生成待查找/待核对槽位，并在 group 标明 \"待扫描核对\" 或 \"AI草案·待绑定\"。\n"
        + "- 草案不能声称已验证。禁止代码补丁、自动执行、路径、快捷键或伪造版本信息。"
        + "不得生成 code_patch、auto_apply、hotkey_hint、version_fingerprint、share_sha256 或 verified。"
        + "仅生成待核对草案，不得签发 .ttc-pack、完整性清单或声称已经回读。"
        + "导入前须由玩家预览确认。严禁输出任何注入代码、AOB 或多余未定义 JSON 键。";

    public static AiDraft CreateDraft(string request, string context)
    {
        if (string.IsNullOrWhiteSpace(request))
            throw new ArgumentException("请填写想修改的游戏名称或需要的修改项（如：无限生命、无限金币）。");
        if (request.Length > MaxUserRequestLength || context.Length > MaxContextLength)
            throw new ArgumentException("问题/原文和上下文分别最多12000字符；请缩小到本次需要的内容。");

        string trimmedContext = string.IsNullOrWhiteSpace(context)
            ? "（当前未连接运行中游戏；请按用户需求生成标注“AI草案·待核对”的通用或待扫描 TTC 草案，严禁编造内存地址。）"
            : context.Trim();

        return new(
            SystemInstructions,
            "任务：根据说明书生成 cheatl.ttc_table/1 修改表\n<用户输入>\n"
            + request.Trim()
            + "\n</用户输入>\n\n<用户选择的参考数据>\n"
            + trimmedContext
            + "\n</用户选择的参考数据>")
        {
            TtcTableGeneration = true
        };
    }
}
