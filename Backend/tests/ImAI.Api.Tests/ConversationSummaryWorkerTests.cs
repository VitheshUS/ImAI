using System.Collections.Concurrent;
using System.Threading.Channels;
using ImAI.Application.Abstractions.Messaging;
using ImAI.Application.Dtos.Events;
using ImAI.Infrastructure.DependencyInjection;
using ImAI.Infrastructure.Workers.ConversationSummaries;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ImAI.Application.ConversationSummaries;
using ImAI.Application.DependencyInjection;
using MediatR;

namespace ImAI.Api.Tests;

public sealed class ConversationSummaryWorkerTests
{
    [Fact]
    public async Task ProcessingFailureDoesNotPreventTheNextEventFromBeingHandled()
    {
        var logger = new RecordingLogger();
        using var provider = CreateProvider(logger, failFirst: true);
        var publisher = provider.GetRequiredService<IConversationSummaryEventPublisher>();
        Assert.True(publisher.TryPublish(new(Guid.NewGuid(), Guid.NewGuid(), 0)));
        Assert.True(publisher.TryPublish(new(Guid.NewGuid(), Guid.NewGuid(), 0)));
        provider.GetRequiredService<Channel<ConversationSummaryRequestedEvent>>().Writer.TryComplete();
        var worker = provider.GetServices<IHostedService>().OfType<ConversationSummaryWorker>().Single();
        await worker.StartAsync(CancellationToken.None);
        Assert.NotNull(worker.ExecuteTask);
        await worker.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, logger.Events.Count);
        Assert.Equal(2, ((TestSummaryHandler)provider.GetRequiredService<IRequestHandler<GenerateConversationSummary>>()).Calls);
    }

    [Fact]
    public async Task RegisteredWorkerReadsAndLogsEveryEventInOrder()
    {
        var logger = new RecordingLogger();
        using var provider = CreateProvider(logger);
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<ConversationSummaryWorker>());
        var publisher = provider.GetRequiredService<IConversationSummaryEventPublisher>();
        var first = new ConversationSummaryRequestedEvent(Guid.NewGuid(), Guid.NewGuid(), 0);
        var second = new ConversationSummaryRequestedEvent(Guid.NewGuid(), Guid.NewGuid(), 12);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(publisher.TryPublish(first));
            Assert.True(publisher.TryPublish(second));
            await logger.TwoEventsRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(new[] { first, second }, logger.Events.ToArray());
        Assert.NotNull(worker.ExecuteTask);
        Assert.True(worker.ExecuteTask.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task IdleWorkerStopsWithoutFaultingOrLoggingAnEvent()
    {
        var logger = new RecordingLogger();
        using var provider = CreateProvider(logger);
        var worker = provider.GetServices<IHostedService>().OfType<ConversationSummaryWorker>().Single();
        await worker.StartAsync(CancellationToken.None);

        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(logger.Events);
        Assert.NotNull(worker.ExecuteTask);
        // The host may cancel the scheduled task before ExecuteAsync begins.
        Assert.True(worker.ExecuteTask.IsCompleted);
        Assert.False(worker.ExecuteTask.IsFaulted);
    }

    [Fact]
    public async Task CompletedChannelLetsWorkerFinishAfterReadingBufferedEvents()
    {
        var logger = new RecordingLogger();
        using var provider = CreateProvider(logger);
        var publisher = provider.GetRequiredService<IConversationSummaryEventPublisher>();
        var channel = provider.GetRequiredService<Channel<ConversationSummaryRequestedEvent>>();
        var summaryEvent = new ConversationSummaryRequestedEvent(Guid.NewGuid(), Guid.NewGuid(), 5);
        Assert.True(publisher.TryPublish(summaryEvent));
        channel.Writer.TryComplete();
        var worker = provider.GetServices<IHostedService>().OfType<ConversationSummaryWorker>().Single();

        await worker.StartAsync(CancellationToken.None);
        Assert.NotNull(worker.ExecuteTask);
        await worker.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(summaryEvent, Assert.Single(logger.Events));
        Assert.True(worker.ExecuteTask.IsCompletedSuccessfully);
    }

    private static ServiceProvider CreateProvider(RecordingLogger logger, bool failFirst = false)
    {
        var services = new ServiceCollection().AddApplication().AddInfrastructure(new ConfigurationBuilder().Build());
        services.AddSingleton<IRequestHandler<GenerateConversationSummary>>(new TestSummaryHandler(failFirst));
        services.AddSingleton<ILogger<ConversationSummaryWorker>>(logger);
        return services.BuildServiceProvider();
    }

    private sealed class TestSummaryHandler(bool failFirst) : IRequestHandler<GenerateConversationSummary>
    {
        public int Calls { get; private set; }
        public Task Handle(GenerateConversationSummary request, CancellationToken cancellationToken)
        {
            Calls++;
            if (failFirst && Calls == 1) throw new InvalidOperationException("Test processing failure");
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingLogger : ILogger<ConversationSummaryWorker>
    {
        public ConcurrentQueue<ConversationSummaryRequestedEvent> Events { get; } = new();
        public TaskCompletionSource TwoEventsRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name != "ConversationSummaryEventRead") return;
            var properties = ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(pair => pair.Key, pair => pair.Value);
            Events.Enqueue(new ConversationSummaryRequestedEvent(
                (Guid)properties["ConversationId"]!, (Guid)properties["SessionId"]!, (long)properties["LastSummarizedSequence"]!));
            if (Events.Count == 2) TwoEventsRead.TrySetResult();
        }
    }
}
