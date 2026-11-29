using ImAI.Application.Dtos;

namespace ImAI.Application.Abstractions;

public interface IConversationSummaryStore
{
    Task<ConversationSummarySnapshotDto?> ReadAsync(Guid sessionId, Guid conversationId, CancellationToken cancellationToken);
    Task<bool> TrySaveAsync(Guid sessionId, Guid conversationId, ConversationSummarySnapshotDto snapshot,
        string content, DateTime updatedAt, CancellationToken cancellationToken);
}
