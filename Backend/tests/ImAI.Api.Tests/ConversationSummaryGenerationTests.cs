using ImAI.Application.Abstractions;
using ImAI.Application.ConversationSummaries;
using ImAI.Application.DependencyInjection;
using ImAI.Application.Dtos;
using ImAI.Domain.Entities;
using ImAI.Infrastructure.DependencyInjection;
using ImAI.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ImAI.Api.Tests;

public sealed class ConversationSummaryGenerationTests : IAsyncLifetime
{
    private readonly string databasePath = Path.Combine(Path.GetTempPath(), $"imai-summary-test-{Guid.NewGuid():N}.db");
    private readonly ServiceProvider provider;
    private readonly TestAi ai = new();

    public ConversationSummaryGenerationTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:ImAI"] = $"Data Source={databasePath};Pooling=False",
            ["ConversationSummary:SystemInstructions"] = "Summary instructions",
            ["ConversationSummary:Prompt"] = "Generate updated summary"
        }).Build();
        var services = new ServiceCollection().AddApplication().AddInfrastructure(config);
        services.AddSingleton<IAzureChatService>(ai);
        provider = services.BuildServiceProvider();
    }

    public async Task InitializeAsync()
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ImAiDbContext>().Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await provider.DisposeAsync();
        if (File.Exists(databasePath)) File.Delete(databasePath);
    }

    [Fact]
    public async Task CreatesThenUpdatesOneSummaryUsingOnlyMessagesAfterTheLatestCheckpoint()
    {
        var conversation = await SeedAsync();
        await GenerateAsync(conversation);
        var first = await ReadSummaryAsync();
        Assert.Equal("Generated summary", first.Content);
        Assert.Equal(4, first.LastSummarizedSequence);
        Assert.Equal(1, first.Version);
        Assert.Equal("Summary instructions", ai.Calls[0].SystemInstructions);
        Assert.Equal("Generate updated summary", ai.Calls[0].CurrentMessage);
        Assert.Empty(ai.Calls[0].ConversationSummary);
        Assert.Equal(new[] { "Message 1", "Message 2", "Message 3", "Message 4" }, ai.Calls[0].RecentMessages.Select(message => message.Content));
        Assert.Equal(new[] { "user", "assistant", "user", "assistant" }, ai.Calls[0].RecentMessages.Select(message => message.Role));

        await AddMessagesAsync(conversation.Id);
        ai.Result = "Updated summary";
        await GenerateAsync(conversation);
        var second = await ReadSummaryAsync();
        Assert.Equal(first.Id, second.Id);
        Assert.Equal("Updated summary", second.Content);
        Assert.Equal(6, second.LastSummarizedSequence);
        Assert.Equal(2, second.Version);
        Assert.True(second.UpdatedAt >= first.UpdatedAt);
        Assert.Equal("Generated summary", ai.Calls[1].ConversationSummary);
        Assert.Equal(new[] { "Message 5", "Message 6" }, ai.Calls[1].RecentMessages.Select(message => message.Content));

        // A duplicate queued request must re-read the checkpoint and avoid another AI call.
        await GenerateAsync(conversation);
        Assert.Equal(2, ai.Calls.Count);
        Assert.Equal(2, (await ReadSummaryAsync()).Version);
    }

    [Fact]
    public async Task MessagesAddedDuringAiCallRemainOutsideTheSavedCheckpoint()
    {
        var conversation = await SeedAsync();
        ai.BeforeResponse = () => AddMessagesAsync(conversation.Id);
        await GenerateAsync(conversation);
        Assert.Equal(4, (await ReadSummaryAsync()).LastSummarizedSequence);
        ai.BeforeResponse = null;
        await GenerateAsync(conversation);
        Assert.Equal(new[] { "Message 5", "Message 6" }, ai.Calls[1].RecentMessages.Select(message => message.Content));
        Assert.Equal(6, (await ReadSummaryAsync()).LastSummarizedSequence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentSummaryChangesAreNotOverwritten(bool summaryAlreadyExists)
    {
        var conversation = await SeedAsync(summaryAlreadyExists ? 2 : null);
        ai.BeforeResponse = async () =>
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ImAiDbContext>();
            if (summaryAlreadyExists)
                await db.ConversationSummaries.ExecuteUpdateAsync(setters => setters
                    .SetProperty(summary => summary.Content, "Other summary")
                    .SetProperty(summary => summary.Version, 2)
                    .SetProperty(summary => summary.LastSummarizedSequence, 4));
            else
            {
                db.ConversationSummaries.Add(new ConversationSummary { ConversationId = conversation.Id, Content = "Other summary", LastSummarizedSequence = 4 });
                await db.SaveChangesAsync();
            }
        };
        await GenerateAsync(conversation);
        var summary = await ReadSummaryAsync();
        Assert.Equal("Other summary", summary.Content);
        Assert.Equal(4, summary.LastSummarizedSequence);
        Assert.Equal(summaryAlreadyExists ? 2 : 1, summary.Version);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public async Task FailedOrEmptyAiResponseDoesNotAdvanceSummary(string? result)
    {
        var conversation = await SeedAsync(2);
        ai.Result = result;
        await Assert.ThrowsAsync<InvalidOperationException>(() => GenerateAsync(conversation));
        var summary = await ReadSummaryAsync();
        Assert.Equal("Old summary", summary.Content);
        Assert.Equal(2, summary.LastSummarizedSequence);
        Assert.Equal(1, summary.Version);
    }

    [Fact]
    public async Task ForeignAndUnknownConversationsDoNotCallAi()
    {
        var conversation = await SeedAsync();
        await GenerateAsync(new Conversation { Id = conversation.Id, SessionId = Guid.NewGuid() });
        await GenerateAsync(new Conversation { Id = Guid.NewGuid(), SessionId = conversation.SessionId });
        Assert.Empty(ai.Calls);
    }

    [Fact]
    public async Task ConversationDeletedDuringAiCallDoesNotLeaveASummary()
    {
        var conversation = await SeedAsync();
        ai.BeforeResponse = async () =>
        {
            await using var scope = provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IConversationStore>().DeleteAsync(conversation.SessionId, conversation.Id, CancellationToken.None);
        };
        await GenerateAsync(conversation);
        await using var finalScope = provider.CreateAsyncScope();
        Assert.Equal(0, await finalScope.ServiceProvider.GetRequiredService<ImAiDbContext>().ConversationSummaries.CountAsync());
    }

    private async Task GenerateAsync(Conversation conversation)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISender>().Send(new GenerateConversationSummary(conversation.Id, conversation.SessionId));
    }

    private async Task<ConversationSummary> ReadSummaryAsync()
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ImAiDbContext>().ConversationSummaries.AsNoTracking().SingleAsync();
    }

    private async Task<Conversation> SeedAsync(int? checkpoint = null)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ImAiDbContext>();
        var conversation = new Conversation
        {
            Id = Guid.NewGuid(), Session = new AnonymousSession { Id = Guid.NewGuid(), TokenHash = "test" },
            Summary = checkpoint is { } summarizedThrough ? new ConversationSummary { Content = "Old summary", LastSummarizedSequence = summarizedThrough } : null
        };
        for (var sequence = 1; sequence <= 4; sequence++) conversation.ChatMessages.Add(Message(sequence));
        db.Conversations.Add(conversation);
        await db.SaveChangesAsync();
        return conversation;
    }

    private async Task AddMessagesAsync(Guid conversationId)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ImAiDbContext>();
        foreach (var sequence in new[] { 5, 6 })
        {
            var message = Message(sequence);
            message.ConversationId = conversationId;
            db.ChatMessages.Add(message);
        }
        await db.SaveChangesAsync();
    }

    private static ChatMessage Message(int sequence) => new()
    {
        Id = Guid.NewGuid(), Sequence = sequence, Role = sequence % 2 == 1 ? "user" : "assistant", Content = $"Message {sequence}"
    };

    private sealed class TestAi : IAzureChatService
    {
        public List<ConversationContextDto> Calls { get; } = [];
        public string? Result { get; set; } = "Generated summary";
        public Func<Task>? BeforeResponse { get; set; }
        public async Task<string> AskAsync(ConversationContextDto context, CancellationToken cancellationToken = default)
        {
            Calls.Add(context);
            if (BeforeResponse is not null) await BeforeResponse();
            return Result ?? throw new InvalidOperationException("AI failed");
        }
    }
}
