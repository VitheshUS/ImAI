namespace ImAI.Application.Configuration;

public sealed class AzureSearchOptions
{
    public const string SectionName = "AzureSearch";

    public string Endpoint { get; set; } = string.Empty;
    public string IndexName { get; set; } = string.Empty;
    public string VectorFieldName { get; set; } = string.Empty;
    public int TopK { get; set; } = 5;
    public double MinimumScore { get; set; }
}
