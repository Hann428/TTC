namespace CheatL.Assistant;

public sealed record AiProviderPreset(
    string Id,
    string DisplayName,
    string Endpoint,
    string DefaultModel,
    string ParameterProtocol,
    bool RequiresKey,
    bool StreamingDefault = true,
    string ReasoningModel = "",
    string RegionNote = "",
    string ExtraModel = "")
{
    public IReadOnlyList<string> SuggestedModels =>
        new[] { DefaultModel, ReasoningModel, ExtraModel }
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}

public static class AiProviderPresets
{
    // Verified 2027-01-02 active endpoints & live default/reasoning models (no deprecated/retired defaults).
    public static IReadOnlyList<AiProviderPreset> All { get; } =
    [
        new("deepseek", "DeepSeek (官方)", "https://api.deepseek.com/v1", "deepseek-flash", "deepseek", true, true, "deepseek-v4-pro", "国内直连"),
        new("ark", "火山方舟 / 豆包", "https://ark.cn-beijing.volces.com/api/v3", "doubao-seed-2-2-turbo-261215", "openai_effort", true, true, "doubao-seed-evolving", "国内直连"),
        new("dashscope", "通义千问 (阿里云百炼)", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3.8-flash", "openai_effort", true, true, "qwen4-max", "国内直连"),
        new("moonshot", "Moonshot / Kimi", "https://api.moonshot.cn/v1", "kimi-k3.2-flash", "openai_effort", true, true, "kimi-k3.1-pro", "国内直连"),
        new("zhipu", "智谱 GLM (含免费)", "https://open.bigmodel.cn/api/paas/v4", "glm-4.7-flash", "openai_effort", true, true, "glm-5.4", "国内直连 · 免费档可用"),
        new("modelscope", "魔搭 ModelScope (国内免费)", "https://api-inference.modelscope.cn/v1", "Qwen/Qwen3.8-27B", "generic", true, true, "deepseek-ai/DeepSeek-V4.1-Flash", "国内直连 · 阿里云实名免费"),
        new("siliconflow", "硅基流动 (含免费)", "https://api.siliconflow.cn/v1", "Qwen/Qwen3-8B", "auto", true, true, "deepseek-ai/DeepSeek-V4-Pro", "国内直连 · 免费档可用"),
        new("minimax", "MiniMax (国内)", "https://api.minimax.cn/v1", "MiniMax-M3.1-Flash", "generic", true, true, "MiniMax-M4", "国内直连"),
        new("stepfun", "阶跃星辰 (StepFun)", "https://api.stepfun.com/v1", "step-3.7-flash", "generic", true, true, "step-5", "国内直连"),
        new("tencent", "腾讯云 TokenHub (混元)", "https://tokenhub.tencentmaas.com/v1", "hy4-flash", "generic", true, true, "hy4", "国内直连 · hy4-flash 性价比高"),
        new("ollama", "Ollama (本机/局域网免密)", "http://127.0.0.1:11434/v1", LocalTrainerTranslator.EnhancedModel, "openai_effort", false, true, "", "免 Key · 支持局域网私网 IP"),
        new("lmstudio", "LM Studio (本机/局域网免密)", "http://127.0.0.1:1234/v1", "local-model", "generic", false, true, "", "免 Key · 支持局域网私网 IP"),
        new("openai", "OpenAI (官方)", "https://api.openai.com/v1", "gpt-6-luna", "openai_effort", true, true, "gpt-6.2-sol", "需支持地区网络"),
        new("anthropic", "Anthropic / Claude (原生)", "https://api.anthropic.com/v1", "claude-sonnet-4-5", "anthropic", true, true, "claude-opus-4-5", "原生 /v1/messages · 需支持地区网络"),
        new("gemini_native", "Google Gemini (原生)", "https://generativelanguage.googleapis.com/v1beta", "gemini-3.5-flash-lite", "gemini", true, true, "gemini-4-carbon", "原生 generateContent · 支持获取模型"),
        new("gemini", "Google Gemini (OpenAI 兼容)", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-3.5-flash-lite", "openai_effort", true, true, "gemini-4-carbon", "OpenAI 兼容端点"),
        new("xai", "xAI / Grok", "https://api.x.ai/v1", "grok-4.3", "openai_effort", true, true, "grok-4.7", "海外直连"),
        new("openrouter", "OpenRouter (多模型/含免费)", "https://openrouter.ai/api/v1", "openai/gpt-6-luna", "openrouter", true, true, "openai/gpt-6.2-sol", "聚合 490+ 模型 · 统一 reasoning 协议", "z-ai/glm-5.3:free"),
        new("nvidia_nim", "NVIDIA NIM", "https://integrate.api.nvidia.com/v1", "z-ai/glm-5.3-flash", "generic", true, true, "moonshotai/kimi-k3.1-pro", "含免费试用额度"),
        new("groq", "Groq (高速)", "https://api.groq.com/openai/v1", "openai/gpt-oss-20b", "generic", true, true, "openai/gpt-oss-120b", "基础限额免费层（升级付费才需绑卡）", "qwen/qwen3.8-27b"),
        new("mistral", "Mistral (按量付费)", "https://api.mistral.ai/v1", "mistral-small-latest", "generic", true, true, "mistral-5-flash", "需开通 API 计费计划（Free mode 仅含 Vibe）", "mistral-5-nano"),
        new("azure", "Azure OpenAI (原生部署)", "https://your-resource.openai.azure.com?api-version=2024-10-21", "gpt-6-luna", "azure", true, true, "", "需将 your-resource 改为资源名、模型改为部署名")
    ];

    static readonly string[] ChineseOrder =
    [
        "deepseek", "ark", "dashscope", "moonshot", "zhipu", "modelscope", "siliconflow",
        "minimax", "stepfun", "tencent", "ollama", "lmstudio",
        "openrouter", "openai", "anthropic", "gemini_native", "gemini", "xai", "nvidia_nim", "groq", "mistral", "azure"
    ];

    static readonly string[] GlobalOrder =
    [
        "openai", "anthropic", "gemini_native", "openrouter", "xai", "deepseek",
        "groq", "mistral", "nvidia_nim", "azure", "ollama", "lmstudio", "gemini",
        "dashscope", "moonshot", "zhipu", "ark", "modelscope", "siliconflow", "minimax", "stepfun", "tencent"
    ];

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
