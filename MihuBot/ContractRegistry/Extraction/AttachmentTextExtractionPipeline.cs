#nullable enable

namespace MihuBot.ContractRegistry.Extraction;

/// <summary>
/// Tiered attachment text extraction pipeline: tries fast local extractors first (PdfPig / OpenXML),
/// and escalates to OCR or external document services when a PDF appears scanned or garbled.
/// Also supports side-by-side comparison of all extractors on a sample file.
/// </summary>
public sealed class AttachmentTextExtractionPipeline
{
    private readonly IReadOnlyList<IContractAttachmentTextExtractor> _extractors;

    public AttachmentTextExtractionPipeline(IEnumerable<IContractAttachmentTextExtractor> extractors)
    {
        _extractors = extractors.OrderBy(e => e.Priority).ToList();
    }

    public async Task<AttachmentExtractionResult> ExtractBestAsync(string filePath, string fileName, CancellationToken cancellationToken)
    {
        string ext = Path.GetExtension(fileName);
        AttachmentExtractionResult? bestFallback = null;

        foreach (IContractAttachmentTextExtractor extractor in _extractors)
        {
            if (!extractor.IsAvailable || !extractor.SupportsExtension(ext))
            {
                continue;
            }

            AttachmentExtractionResult result = await extractor.ExtractAsync(filePath, fileName, cancellationToken);

            if (result.Success && !result.NeedsOcrFallback)
            {
                return result;
            }

            if (result.Success && (bestFallback is null || result.Text.Length > bestFallback.Text.Length))
            {
                bestFallback = result;
            }
        }

        return bestFallback ?? new AttachmentExtractionResult
        {
            ExtractorName = "None",
            Success = false,
            Error = $"No available extractor succeeded for '{ext}'.",
        };
    }

    public async Task<IReadOnlyList<AttachmentExtractionResult>> CompareAllExtractorsAsync(string filePath, string fileName, CancellationToken cancellationToken)
    {
        string ext = Path.GetExtension(fileName);
        var results = new List<AttachmentExtractionResult>(_extractors.Count);

        foreach (IContractAttachmentTextExtractor extractor in _extractors)
        {
            if (!extractor.SupportsExtension(ext))
            {
                continue;
            }

            if (!extractor.IsAvailable)
            {
                results.Add(new AttachmentExtractionResult
                {
                    ExtractorName = extractor.Name,
                    Available = false,
                    Success = false,
                    Error = extractor.AvailabilityNote,
                });
                continue;
            }

            results.Add(await extractor.ExtractAsync(filePath, fileName, cancellationToken));
        }

        return results;
    }
}
