namespace ImAI.Application.Dtos;

public sealed record ConversationSummarySnapshotDto(
    string PreviousSummary,
    long LastSummarizedSequence,
    int? Version,
    IReadOnlyList<ConversationSummaryMessageDto> Messages);

public sealed record ConversationSummaryMessageDto(long Sequence, string Role, string Content);
