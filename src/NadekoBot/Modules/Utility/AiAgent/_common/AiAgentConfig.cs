using NadekoBot.Common.Yml;

namespace NadekoBot.Modules.Utility.AiAgent;

public sealed class AiAgentConfig
{
    [Comment("DO NOT CHANGE THE VERSION MANUALLY")]
    public int Version { get; set; } = 9;

    [Comment("Whether the AI agent feature is enabled. Default false")]
    public bool Enabled { get; set; } = false;

    [Comment("""
             Base URL for the OpenAI-compatible API.
             DO NOT add /v1/chat/completions suffix.
             """)]
    public string ApiUrl { get; set; } = "https://openrouter.ai/api";

    [Comment("Which model to use for the agent. Must support tool/function calling.")]
    public string ModelName { get; set; } = "deepseek/deepseek-v4.1-flash-1214";

    [Comment("""
             Optional list of model IDs for providers that support fallback routing (e.g. OpenRouter).
             If set, this is sent as "models" instead of "model" in the request body.
             Example: ["deepseek/deepseek-v4.1-flash-1214", "qwen/qwen4-35b-a3b", "z-ai/glm-5.3-flash"]
             """)]
    public List<string> Models { get; set; } = [];

    [Comment("Maximum number of tool calls the agent can make per invocation. Default 10")]
    public int MaxToolCalls { get; set; } = 10;

    [Comment("""
             Max tokens per response. For reasoning models this budget is shared by
             reasoning tokens AND the visible reply, so keep it generous or replies
             may be truncated. Default 16384
             """)]
    public int MaxTokens { get; set; } = 16384;

    [Comment("Temperature for LLM responses. Lower = more deterministic. Default 0.3")]
    public double Temperature { get; set; } = 0.3;

    [Comment("""
             List of allowed tool names. If empty, all tools are available.
             Example: ["send_message", "get_message"]
             """)]
    public List<string> AllowedTools { get; set; } = [];

    [Comment("Number of recent messages per channel the agent remembers. 0 to disable. Default 20")]
    public int ChannelMessageMemory { get; set; } = 20;

    [Comment("Minutes of inactivity before channel memory expires and stops observing. Default 30")]
    public int MemoryIdleExpiryMinutes { get; set; } = 30;

    [Comment("Start the agent when a message starts with the bot's name and a comma. Default true")]
    public bool NameTriggerEnabled { get; set; } = true;

    [Comment("Seconds after an agent answer in which the user's messages go to the agent without a mention. The newest answer has an End session button. 0 turns sessions off. Default 120")]
    public int FollowUpWindowSeconds { get; set; } = 120;

    [Comment("""
             Custom HTTP headers sent with every LLM request.
             Useful for provider-specific headers like X-OpenRouter-Title.
             Values can use %server.id%, %channel.id% and %user.id%.
             Example: { "X-OpenRouter-Title": "Nadeko", "x-opencode-session": "nadeko-%channel.id%" }
             """)]
    public Dictionary<string, string> CustomHeaders { get; set; } = new()
    {
        ["X-OpenRouter-Title"] = "Nadeko"
    };

    [Comment("""
             Reasoning effort level for models that support it (e.g. GPT-5.x, Claude, o-series).
             Values: "none", "minimal", "low", "medium", "high", "xhigh", "max". Empty string to disable.
             Lower values save output tokens on simple tool-calling tasks. Default "low"
             """)]
    public string ReasoningEffort { get; set; } = "low";

    [Comment("Whether AI agent text responses are sent as embeds. If false, sent as plain text. Default true")]
    public bool UseEmbed { get; set; } = true;

    [Comment("Whether the agent shows a live message with the steps it takes while it works. Default true")]
    public bool ShowActivity { get; set; } = true;
}
