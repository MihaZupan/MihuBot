#nullable enable

namespace MihuBot.ContractRegistry.Extraction;

public interface IContractAttachmentTextExtractor
{
    string Name { get; }
    int Priority { get; }
    bool IsAvailable { get; }
    string AvailabilityNote { get; }
    bool SupportsExtension(string extension);
    Task<AttachmentExtractionResult> ExtractAsync(string filePath, string fileName, CancellationToken cancellationToken);
}

public sealed record AttachmentExtractionResult
{
    public required string ExtractorName { get; init; }
    public bool Available { get; init; } = true;
    public bool Success { get; init; }
    public string Text { get; init; } = string.Empty;
    public int PageCount { get; init; }
    public bool NeedsOcrFallback { get; init; }
    public long ElapsedMs { get; init; }
    public string? Error { get; init; }

    public string Preview => Text.Length <= 400 ? Text : Text[..400] + "...";
}

public static class ExtractionQualityHeuristics
{
    public static bool LooksLikeScannedOrGarbled(string text, int pageCount)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        int readableChars = 0;
        int garbledChars = 0;

        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                readableChars++;
            }
            else if (c is '\uFFFD' or (>= '\uE000' and <= '\uF8FF'))
            {
                garbledChars++;
            }
        }

        int effectivePages = Math.Max(1, pageCount);

        if (readableChars / effectivePages < 30)
        {
            return true;
        }

        int totalChecked = readableChars + garbledChars;
        return totalChecked > 0 && ((double)garbledChars / totalChecked) > 0.15;
    }
}
