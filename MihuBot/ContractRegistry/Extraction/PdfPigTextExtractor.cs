using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

#nullable enable

namespace MihuBot.ContractRegistry.Extraction;

/// <summary>
/// Tier 1 fast local PDF text-layer extractor using pure-managed PdfPig (zero native dependencies).
/// Handles the ~85-95% of Czech Contract Registry PDFs that already contain a machine-readable text layer.
/// </summary>
public sealed class PdfPigTextExtractor : IContractAttachmentTextExtractor
{
    private const int MaxChars = 500_000;

    public string Name => "PdfPig (local managed PDF)";
    public int Priority => 10;
    public bool IsAvailable => true;
    public string AvailabilityNote => "Built-in pure .NET";

    public bool SupportsExtension(string extension) =>
        string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase);

    public Task<AttachmentExtractionResult> ExtractAsync(string filePath, string fileName, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            Stopwatch sw = Stopwatch.StartNew();

            try
            {
                using PdfDocument document = PdfDocument.Open(filePath);
                var sb = new StringBuilder();
                int pages = document.NumberOfPages;

                foreach (UglyToad.PdfPig.Content.Page page in document.GetPages())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string pageText = ContentOrderTextExtractor.GetText(page);

                    if (!string.IsNullOrWhiteSpace(pageText))
                    {
                        if (sb.Length > 0)
                        {
                            sb.AppendLine();
                        }

                        sb.Append(pageText.Trim());

                        if (sb.Length >= MaxChars)
                        {
                            break;
                        }
                    }
                }

                string text = sb.Length > MaxChars ? sb.ToString(0, MaxChars) : sb.ToString();
                bool needsOcr = ExtractionQualityHeuristics.LooksLikeScannedOrGarbled(text, pages);

                return new AttachmentExtractionResult
                {
                    ExtractorName = Name,
                    Success = true,
                    Text = text,
                    PageCount = pages,
                    NeedsOcrFallback = needsOcr,
                    ElapsedMs = sw.ElapsedMilliseconds,
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new AttachmentExtractionResult
                {
                    ExtractorName = Name,
                    Success = false,
                    NeedsOcrFallback = true,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Error = ex.GetFullMessage(),
                };
            }
        }, cancellationToken);
    }
}
