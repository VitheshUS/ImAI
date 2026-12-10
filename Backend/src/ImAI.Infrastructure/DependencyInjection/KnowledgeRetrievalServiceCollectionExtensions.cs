using Azure.Core;
using Azure.Search.Documents;
using ImAI.Application.Abstractions;
using ImAI.Application.Configuration;
using ImAI.Infrastructure.Retrieval;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ImAI.Infrastructure.DependencyInjection;

internal static class KnowledgeRetrievalServiceCollectionExtensions
{
    public static IServiceCollection AddKnowledgeRetrieval(this IServiceCollection services)
    {
        services.AddSingleton<SearchClient>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<AzureSearchOptions>>().Value;
            if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("Configure AzureSearch:Endpoint with a valid HTTPS endpoint.");
            if (string.IsNullOrWhiteSpace(options.IndexName) || string.IsNullOrWhiteSpace(options.VectorFieldName))
                throw new InvalidOperationException("AzureSearch:IndexName and VectorFieldName are required for knowledge retrieval.");
            return new SearchClient(endpoint, options.IndexName, provider.GetRequiredService<TokenCredential>(),
                new SearchClientOptions(SearchClientOptions.ServiceVersion.V2024_07_01));
        });
        services.AddScoped<IKnowledgeRetriever, AzureSearchKnowledgeRetriever>();
        return services;
    }
}
