using System.Net;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Core.Pipeline;
using Azure.Search.Documents;
using ImAI.Application.Abstractions;
using ImAI.Application.Dtos;
using ImAI.Infrastructure.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ImAI.Api.Tests;

public sealed class KnowledgeRetrieverTests
{
    [Fact]
    public async Task SendsVectorTextQueryAndProjectsChunksAtOrAboveMinimumScore()
    {
        using var transport = new RecordingTransport("""
            {"value":[
              {"@search.score":0.9,"chunk_id":"first","title":"First title","chunk":"First content"},
              {"@search.score":0.6,"chunk_id":"boundary","title":"Boundary title","chunk":"Boundary content"},
              {"@search.score":0.59,"chunk_id":"low","title":"Low title","chunk":"Low content"}
            ]}
            """);
        using var provider = CreateProvider(transport);
        using var scope = provider.CreateScope();

        var results = await scope.ServiceProvider.GetRequiredService<IKnowledgeRetriever>().RetrieveAsync("  What is vector search?  ");

        Assert.Equal(new[]
        {
            new RetrievedKnowledge("first", "First title", "First content", 0.9),
            new RetrievedKnowledge("boundary", "Boundary title", "Boundary content", 0.6)
        }, results);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(HttpMethod.Post, transport.Method);
        using var request = JsonDocument.Parse(transport.Body!);
        var root = request.RootElement;
        Assert.Equal(5, root.GetProperty("top").GetInt32());
        Assert.Equal("chunk_id,title,chunk", root.GetProperty("select").GetString());
        Assert.False(root.TryGetProperty("search", out var search) && search.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(search.GetString()));
        var vector = Assert.Single(root.GetProperty("vectorQueries").EnumerateArray());
        Assert.Equal("text", vector.GetProperty("kind").GetString());
        Assert.Equal("What is vector search?", vector.GetProperty("text").GetString());
        Assert.Equal("text_vector", vector.GetProperty("fields").GetString());
        Assert.Equal(5, vector.GetProperty("k").GetInt32());
        Assert.Contains("api-version=2024-07-01", transport.Uri!.Query);
    }

    [Fact]
    public async Task LimitsReturnedChunksToConfiguredTopK()
    {
        using var transport = new RecordingTransport("""
            {"value":[
              {"@search.score":0.9,"chunk_id":"first","chunk":"One"},
              {"@search.score":0.8,"chunk_id":"second","chunk":"Two"},
              {"@search.score":0.7,"chunk_id":"third","chunk":"Three"}
            ]}
            """);
        using var provider = CreateProvider(transport, topK: 2);
        using var scope = provider.CreateScope();
        var results = await scope.ServiceProvider.GetRequiredService<IKnowledgeRetriever>().RetrieveAsync("query");
        Assert.Equal(new[] { "first", "second" }, results.Select(result => result.ChunkId));
        Assert.All(results, result => Assert.Empty(result.Title));
    }

    [Theory]
    [InlineData("{\"value\":[]}")]
    [InlineData("{\"value\":[{\"@search.score\":0.1,\"chunk_id\":\"low\",\"chunk\":\"Content\"}]}")]
    [InlineData("{\"value\":[{\"@search.score\":0.9,\"chunk_id\":\"missing-content\"},{\"@search.score\":0.8,\"chunk\":\"Missing ID\"}]}")]
    public async Task EmptyLowScoringOrIncompleteResultsProduceNoKnowledge(string json)
    {
        using var transport = new RecordingTransport(json);
        using var provider = CreateProvider(transport);
        using var scope = provider.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IKnowledgeRetriever>().RetrieveAsync("query"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public async Task EmptyQueriesAreRejectedWithoutCallingSearch(string? query)
    {
        using var transport = new RecordingTransport("{\"value\":[]}");
        using var provider = CreateProvider(transport);
        using var scope = provider.CreateScope();
        await Assert.ThrowsAnyAsync<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<IKnowledgeRetriever>().RetrieveAsync(query!));
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public async Task CancelledRequestsDoNotCallSearch()
    {
        using var transport = new RecordingTransport("{\"value\":[]}");
        using var provider = CreateProvider(transport);
        using var scope = provider.CreateScope();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.ServiceProvider.GetRequiredService<IKnowledgeRetriever>()
            .RetrieveAsync("query", new CancellationToken(true)));
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public async Task SearchFailureIsNotSilentlyTreatedAsNoMatchingKnowledge()
    {
        using var transport = new RecordingTransport("{\"error\":{\"code\":\"Unauthorized\",\"message\":\"Test access denied\"}}", HttpStatusCode.Unauthorized);
        using var provider = CreateProvider(transport);
        using var scope = provider.CreateScope();
        var error = await Assert.ThrowsAsync<RequestFailedException>(() => scope.ServiceProvider.GetRequiredService<IKnowledgeRetriever>().RetrieveAsync("query"));
        Assert.Equal(401, error.Status);
    }

    [Fact]
    public void RealSearchClientIsSharedAndRetrieverIsScoped()
    {
        using var provider = new ServiceCollection().AddInfrastructure(Configuration()).BuildServiceProvider();
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        Assert.Same(first.ServiceProvider.GetRequiredService<SearchClient>(), second.ServiceProvider.GetRequiredService<SearchClient>());
        Assert.Same(first.ServiceProvider.GetRequiredService<IKnowledgeRetriever>(), first.ServiceProvider.GetRequiredService<IKnowledgeRetriever>());
        Assert.NotSame(first.ServiceProvider.GetRequiredService<IKnowledgeRetriever>(), second.ServiceProvider.GetRequiredService<IKnowledgeRetriever>());
    }

    private static IConfiguration Configuration(int topK = 5) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["AzureSearch:Endpoint"] = "https://test.search.windows.net",
        ["AzureSearch:IndexName"] = "test-index",
        ["AzureSearch:VectorFieldName"] = "text_vector",
        ["AzureSearch:TopK"] = topK.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["AzureSearch:MinimumScore"] = "0.6",
        ["AzureOpenAI:Credential"] = "AzureCli"
    }).Build();

    private static ServiceProvider CreateProvider(RecordingTransport handler, int topK = 5)
    {
        var services = new ServiceCollection().AddInfrastructure(Configuration(topK));
        services.AddSingleton(_ => new HttpClient(handler, disposeHandler: false));
        services.AddSingleton(provider =>
        {
            var clientOptions = new SearchClientOptions(SearchClientOptions.ServiceVersion.V2024_07_01)
            {
                Transport = new HttpClientTransport(provider.GetRequiredService<HttpClient>())
            };
            clientOptions.Retry.MaxRetries = 0;
            return new SearchClient(new Uri("https://test.search.windows.net"), "test-index", new AzureKeyCredential("test-key"), clientOptions);
        });
        return services.BuildServiceProvider();
    }

    private sealed class RecordingTransport(string response, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Body { get; private set; }
        public Uri? Uri { get; private set; }
        public HttpMethod? Method { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Uri = request.RequestUri;
            Method = request.Method;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}
