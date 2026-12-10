namespace ImAI.Application.Dtos;

public sealed record RetrievedKnowledge(
    string ChunkId,
    string Title,
    string Content,
    double Score);
