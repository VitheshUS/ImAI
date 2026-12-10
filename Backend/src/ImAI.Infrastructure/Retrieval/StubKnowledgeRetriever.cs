using ImAI.Application.Abstractions;
using ImAI.Application.Dtos;

namespace ImAI.Infrastructure.Retrieval;

// Placeholder until a retrieval provider is implemented; performs no external calls.
internal sealed class StubKnowledgeRetriever : IKnowledgeRetriever
{
    public Task<IReadOnlyList<RetrievedKnowledge>> RetrieveAsync(string query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<RetrievedKnowledge>>(Array.Empty<RetrievedKnowledge>());
    }
}
