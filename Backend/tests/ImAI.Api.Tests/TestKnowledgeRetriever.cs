using System.Collections.Concurrent;
using ImAI.Application.Abstractions;
using ImAI.Application.Dtos;

namespace ImAI.Api.Tests;

internal sealed class TestKnowledgeRetriever : IKnowledgeRetriever
{
    public IReadOnlyList<RetrievedKnowledge> Results { get; set; } = [];
    public ConcurrentQueue<string> Queries { get; } = new();
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Func<string, CancellationToken, Task<IReadOnlyList<RetrievedKnowledge>>>? Retrieve { get; set; }

    public Task<IReadOnlyList<RetrievedKnowledge>> RetrieveAsync(string query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Queries.Enqueue(query);
        Started.TrySetResult();
        return Retrieve?.Invoke(query, cancellationToken) ?? Task.FromResult(Results);
    }
}
