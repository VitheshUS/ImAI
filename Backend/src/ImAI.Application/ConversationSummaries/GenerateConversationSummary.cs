using ImAI.Application.Abstractions;
using ImAI.Application.Configuration;
using ImAI.Application.Dtos;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ImAI.Application.ConversationSummaries;

public sealed record GenerateConversationSummary(Guid ConversationId, Guid SessionId) : IRequest;

public sealed class GenerateConversationSummaryHandler(
    IConversationSummaryStore store,
    IAzureChatService chatService,
    IOptions<ConversationSummaryOptions> options,
    TimeProvider clock,
    ILogger<GenerateConversationSummaryHandler> logger) : IRequestHandler<GenerateConversationSummary>
{
    public async Task Handle(GenerateConversationSummary request, CancellationToken cancellationToken)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["ConversationId"] = request.ConversationId, ["SessionId"] = request.SessionId
        });
        var snapshot = await store.ReadAsync(request.SessionId, request.ConversationId, cancellationToken);
        if (snapshot is null || snapshot.Messages.Count == 0)
        {
            logger.LogInformation(new EventId(4100, "ConversationSummarySkipped"),
                "Summary skipped: conversation is unavailable or has no messages after the current checkpoint");
            return;
        }
        var context = new ConversationContextDto(options.Value.SystemInstructions, snapshot.PreviousSummary,
            snapshot.Messages.Select(message => new ContextMessageDto(message.Role, message.Content)).ToArray(), [], options.Value.Prompt);
        var throughSequence = snapshot.Messages[^1].Sequence;
        logger.LogInformation(new EventId(4101, "ConversationSummaryGenerating"),
            "Generating summary after sequence {LastSummarizedSequence} through {ThroughSequence}: {@Context}",
            snapshot.LastSummarizedSequence, throughSequence, context);
        var content = await chatService.AskAsync(context, cancellationToken);
        if (string.IsNullOrWhiteSpace(content)) throw new InvalidOperationException("AI returned an empty conversation summary.");
        var saved = await store.TrySaveAsync(request.SessionId, request.ConversationId, snapshot, content,
            clock.GetUtcNow().UtcDateTime, cancellationToken);
        logger.LogInformation(new EventId(saved ? 4102 : 4103, saved ? "ConversationSummarySaved" : "ConversationSummarySuperseded"),
            "Summary save accepted: {Accepted}; checkpoint {LastSummarizedSequence}, through {ThroughSequence}",
            saved, snapshot.LastSummarizedSequence, throughSequence);
    }
}
