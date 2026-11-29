using ImAI.Application.Abstractions;
using ImAI.Application.Dtos;
using ImAI.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ImAI.Infrastructure.Persistence;

internal sealed class ConversationSummaryStore(ImAiDbContext database) : IConversationSummaryStore
{
    public async Task<ConversationSummarySnapshotDto?> ReadAsync(Guid sessionId, Guid conversationId, CancellationToken cancellationToken)
    {
        var state = await database.Conversations.AsNoTracking()
            .Where(conversation => conversation.Id == conversationId && conversation.SessionId == sessionId)
            .Select(conversation => new
            {
                Content = conversation.Summary == null ? string.Empty : conversation.Summary.Content,
                Sequence = conversation.Summary == null ? 0L : conversation.Summary.LastSummarizedSequence,
                Version = conversation.Summary == null ? (int?)null : conversation.Summary.Version
            }).SingleOrDefaultAsync(cancellationToken);
        if (state is null) return null;
        var messages = await database.ChatMessages.AsNoTracking()
            .Where(message => message.ConversationId == conversationId && message.Conversation.SessionId == sessionId
                && message.Sequence > state.Sequence)
            .OrderBy(message => message.Sequence)
            .Select(message => new ConversationSummaryMessageDto(message.Sequence, message.Role, message.Content))
            .ToListAsync(cancellationToken);
        return new(state.Content, state.Sequence, state.Version, messages);
    }

    public async Task<bool> TrySaveAsync(Guid sessionId, Guid conversationId, ConversationSummarySnapshotDto snapshot,
        string content, DateTime updatedAt, CancellationToken cancellationToken)
    {
        if (snapshot.Messages.Count == 0) return false;
        var throughSequence = snapshot.Messages[^1].Sequence;
        // The AI call has already finished; only the short persistence step holds a transaction.
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        if (!await database.Conversations.AnyAsync(conversation => conversation.Id == conversationId
            && conversation.SessionId == sessionId, cancellationToken)) return false;
        if (snapshot.Version is { } version)
        {
            var updated = await database.ConversationSummaries
                .Where(summary => summary.ConversationId == conversationId && summary.Version == version
                    && summary.LastSummarizedSequence == snapshot.LastSummarizedSequence)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(summary => summary.Content, content)
                    .SetProperty(summary => summary.LastSummarizedSequence, throughSequence)
                    .SetProperty(summary => summary.Version, summary => summary.Version + 1)
                    .SetProperty(summary => summary.UpdatedAt, updatedAt), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return updated == 1;
        }
        if (await database.ConversationSummaries.AnyAsync(summary => summary.ConversationId == conversationId, cancellationToken))
            return false;
        database.ConversationSummaries.Add(new ConversationSummary
        {
            ConversationId = conversationId, Content = content, LastSummarizedSequence = throughSequence,
            Version = 1, UpdatedAt = updatedAt
        });
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
