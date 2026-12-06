using Azure;
using Azure.AI.DocumentIntelligence;

#nullable enable

namespace MihuBot.ContractRegistry.Extraction;

/// <summary>
/// Tier 3 cloud OCR/layout extractor using the official Azure.AI.DocumentIntelligence SDK (prebuilt-read).
/// Enabled when <c>ContractRegistry:DocIntelligenceEndpoint</c> and <c>ContractRegistry:DocIntelligenceKey</c> are configured.
/// </summary>
public sealed class AzureDocumentIntelligenceExtractor : IContractAttachmentTextExtractor
{
    private readonly DocumentIntelligenceClient? _client;

    public string Name => "Azure Document Intelligence (prebuilt-read)";
    public int Priority => 50;
    public bool IsAvailable => _client is not null;
    public string AvailabilityNote => IsAvailable
        ? "Configured"
        : "Set ContractRegistry:DocIntelligenceEndpoint + ContractRegistry:DocIntelligenceKey";

    public AzureDocumentIntelligenceExtractor(IConfiguration configuration)
    {
        string? endpoint = configuration["ContractRegistry:DocIntelligenceEndpoint"];
        string? apiKey = configuration["ContractRegistry:DocIntelligenceKey"];

        if (!string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(apiKey) && Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri))
        {
            _client = new DocumentIntelligenceClient(uri, new AzureKeyCredential(apiKey));
        }
    }

    public bool SupportsExtension(string extension) =>
        extension.ToLowerInvariant() is ".pdf" or ".png" or ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".bmp" or ".docx" or ".xlsx";

    public async Task<AttachmentExtractionResult> ExtractAsync(string filePath, string fileName, CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();

        if (_client is null)
        {
            return new AttachmentExtractionResult { ExtractorName = Name, Available = false, Error = AvailabilityNote };
        }

        try
        {
            byte[] fileBytes = await File.ReadAllBytesAsync(filePath, cancellationToken);
            Operation<AnalyzeResult> operation = await _client.AnalyzeDocumentAsync(
                WaitUntil.Completed,
                "prebuilt-read",
                BinaryData.FromBytes(fileBytes),
                cancellationToken: cancellationToken);

            AnalyzeResult result = operation.Value;

            return new AttachmentExtractionResult
            {
                ExtractorName = Name,
                Success = true,
                Text = (result.Content ?? string.Empty).Trim(),
                PageCount = result.Pages?.Count ?? 1,
                NeedsOcrFallback = false,
                ElapsedMs = sw.ElapsedMilliseconds,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AttachmentExtractionResult
            {
                ExtractorName = Name,
                Success = false,
                ElapsedMs = sw.ElapsedMilliseconds,
                Error = ex.GetFullMessage(),
            };
        }
    }
}
