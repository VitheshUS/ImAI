using System.Diagnostics;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;
using ImAI.Application.Abstractions;
using ImAI.Application.Configuration;
using ImAI.Application.Dtos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ImAI.Infrastructure.Retrieval;

internal sealed class AzureSearchKnowledgeRetriever(
    SearchClient client,
    IOptions<AzureSearchOptions> options,
    ILogger<AzureSearchKnowledgeRetriever> logger) : IKnowledgeRetriever
{
    public async Task<IReadOnlyList<RetrievedKnowledge>> RetrieveAsync(string query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var settings = options.Value;
        var vectorQuery = new VectorizableTextQuery(query.Trim()) { KNearestNeighborsCount = settings.TopK };
        vectorQuery.Fields.Add(settings.VectorFieldName);
        var search = new SearchOptions { Size = settings.TopK, VectorSearch = new VectorSearchOptions() };
        search.VectorSearch.Queries.Add(vectorQuery);
        search.Select.Add("chunk_id");
        search.Select.Add("title");
        search.Select.Add("chunk");
        var started = Stopwatch.GetTimestamp();
        logger.LogInformation(new EventId(5000, "KnowledgeRetrievalStarted"),
            "Retrieving knowledge for {Query}; top {TopK}, minimum score {MinimumScore}", query, settings.TopK, settings.MinimumScore);
        try
        {
            // Vector-only search keeps scores on the vector similarity scale used by MinimumScore.
            // The index's configured vectorizer embeds the query text.
            var response = await client.SearchAsync<SearchDocument>(searchText: null, options: search, cancellationToken: cancellationToken);
            var knowledge = new List<RetrievedKnowledge>();
            await foreach (var result in response.Value.GetResultsAsync().WithCancellation(cancellationToken))
            {
                if (result.Score is not { } score || !double.IsFinite(score) || score < settings.MinimumScore) continue;
                var id = ReadString(result.Document, "chunk_id");
                var content = ReadString(result.Document, "chunk");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(content))
                {
                    logger.LogWarning("Ignoring search result {ChunkId} with a missing chunk ID or content", id);
                    continue;
                }
                knowledge.Add(new(id, ReadString(result.Document, "title"), content, score));
                if (knowledge.Count == settings.TopK) break;
            }
            logger.LogInformation(new EventId(5001, "KnowledgeRetrievalCompleted"),
                "Retrieved {ResultCount} knowledge chunks in {ElapsedMilliseconds} ms: {@Chunks}",
                knowledge.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                knowledge.Select(item => new { item.ChunkId, item.Title, item.Score }).ToArray());
            return knowledge;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(new EventId(5002, "KnowledgeRetrievalCancelled"), "Knowledge retrieval cancelled");
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(new EventId(5003, "KnowledgeRetrievalFailed"), exception, "Azure Search knowledge retrieval failed");
            throw;
        }
    }

    private static string ReadString(SearchDocument document, string field) =>
        document.TryGetValue(field, out var value) ? value as string ?? string.Empty : string.Empty;
}
