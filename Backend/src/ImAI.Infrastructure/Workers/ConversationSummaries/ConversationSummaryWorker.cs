using System.Threading.Channels;
using ImAI.Application.Dtos.Events;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using ImAI.Application.ConversationSummaries;
using MediatR;

namespace ImAI.Infrastructure.Workers.ConversationSummaries;

public sealed class ConversationSummaryWorker(
    ChannelReader<ConversationSummaryRequestedEvent> reader,
    ILogger<ConversationSummaryWorker> logger,
    IServiceScopeFactory scopeFactory) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var summaryEvent in reader.ReadAllAsync(stoppingToken))
            {
                stoppingToken.ThrowIfCancellationRequested();
                logger.LogInformation(new EventId(4000, "ConversationSummaryEventRead"),
                    "Summary worker read event: conversation {ConversationId}, session {SessionId}, last summarized sequence {LastSummarizedSequence}",
                    summaryEvent.ConversationId, summaryEvent.SessionId, summaryEvent.LastSummarizedSequence);
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    // Queued checkpoints can be stale. The handler re-reads the current database state.
                    await scope.ServiceProvider.GetRequiredService<ISender>().Send(
                        new GenerateConversationSummary(summaryEvent.ConversationId, summaryEvent.SessionId), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    logger.LogError(new EventId(4001, "ConversationSummaryProcessingFailed"), exception,
                        "Summary generation failed for conversation {ConversationId}; continuing with the next event",
                        summaryEvent.ConversationId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown cancels an idle reader as part of normal worker termination.
        }
    }
}
