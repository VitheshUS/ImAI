using ImAI.Application.Dtos;

namespace ImAI.Application.Abstractions;

public interface IKnowledgeRetriever
{
    Task<IReadOnlyList<RetrievedKnowledge>> RetrieveAsync(string query, CancellationToken cancellationToken = default);
}
