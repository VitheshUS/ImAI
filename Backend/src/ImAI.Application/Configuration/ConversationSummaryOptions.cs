namespace ImAI.Application.Configuration;

public sealed class ConversationSummaryOptions
{
    public const string SectionName = "ConversationSummary";

    public long KLimit { get; set; } = 10;
    public string SystemInstructions { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
}
