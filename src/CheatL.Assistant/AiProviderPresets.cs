namespace CheatL.Assistant;

public sealed record AiProviderPreset(
    string Id,
    string DisplayName,
    string Endpoint,
    string DefaultModel,
    string ParameterProtocol,
    bool RequiresKey,
    bool StreamingDefault = true);

public static class AiProviderPresets
{
    public static IReadOnlyList<AiProviderPreset> All { get; } =
    [
        new("deepseek", "DeepSeek (官方)", "https://api.deepseek.com/v1", "deepseek-chat", "deepseek", true),
        new("ark", "火山方舟 / 豆包", "https://ark.cn-beijing.volces.com/api/v3", "doubao-1-5-pro-32k-250115", "generic", true),
        new("dashscope", "通义千问 (阿里云百炼)", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus", "generic", true),
        new("moonshot", "Moonshot / Kimi", "https://api.moonshot.cn/v1", "moonshot-v1-8k", "generic", true),
        new("zhipu", "智谱 GLM", "https://open.bigmodel.cn/api/paas/v4", "glm-4-flash", "generic", true),
        new("siliconflow", "硅基流动 (SiliconFlow)", "https://api.siliconflow.cn/v1", "Qwen/Qwen2.5-7B-Instruct", "generic", true),
        new("ollama", "Ollama (本机/局域网免密)", "http://127.0.0.1:11434/v1", LocalTrainerTranslator.EnhancedModel, "generic", false),
        new("lmstudio", "LM Studio (本机/局域网免密)", "http://127.0.0.1:1234/v1", "local-model", "generic", false),
        new("openai", "OpenAI (官方)", "https://api.openai.com/v1", "gpt-4o-mini", "openai_effort", true),
        new("gemini", "Google Gemini (OpenAI 兼容)", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.5-flash", "openai_effort", true),
        new("xai", "xAI / Grok", "https://api.x.ai/v1", "grok-3-mini", "openai_effort", true),
        new("openrouter", "OpenRouter (多模型聚合)", "https://openrouter.ai/api/v1", "openai/gpt-4o-mini", "openai_effort", true)
    ];

    static readonly string[] ChineseOrder =
        ["deepseek", "ark", "dashscope", "moonshot", "zhipu", "siliconflow", "ollama", "lmstudio", "openai", "gemini", "xai", "openrouter"];

    static readonly string[] GlobalOrder =
        ["openai", "openrouter", "gemini", "xai", "deepseek", "ollama", "lmstudio", "dashscope", "moonshot", "zhipu", "ark", "siliconflow"];

    public static IReadOnlyList<AiProviderPreset> ForLocale(string? localeCode, string? recentProviderId = null)
    {
        string norm = AssistantLanguage.NormalizeCode(localeCode);
        bool zh = norm is "zh-CN" or "zh-TW";
        string[] order = zh ? ChineseOrder : GlobalOrder;
        string recent = (recentProviderId ?? "").Trim();

        return All
            .OrderBy(p => recent.Length > 0 && p.Id.Equals(recent, StringComparison.OrdinalIgnoreCase) ? -1 : Array.IndexOf(order, p.Id) is >= 0 and var i ? i : 999)
            .ToArray();
    }

    public static AiProviderPreset? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string normalized = id.Trim();
        return All.FirstOrDefault(p => p.Id.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    public static AiConnection CreateConnection(AiProviderPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return new AiConnection(
            preset.Endpoint,
            preset.DefaultModel,
            "",
            streaming: preset.StreamingDefault,
            webSearch: false,
            thinking: "default",
            effort: "default",
            parameterProtocol: preset.ParameterProtocol);
    }
}
