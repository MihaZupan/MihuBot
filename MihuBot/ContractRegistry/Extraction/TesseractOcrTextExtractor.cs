#nullable enable

namespace MihuBot.ContractRegistry.Extraction;

/// <summary>
/// Tier 2 local OCR extractor using Poppler (pdftoppm) + Tesseract (ces+eng) for scanned PDFs and images.
/// Automatically activates when both binaries are present on PATH.
/// </summary>
public sealed class TesseractOcrTextExtractor : IContractAttachmentTextExtractor
{
    private const int MaxOcrPages = 30;
    private const int MaxChars = 500_000;

    private static readonly HashSet<string> s_imageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp", ".webp"
    };

    private readonly string? _tesseractPath;
    private readonly string? _pdftoppmPath;

    public string Name => "Tesseract OCR (local ces+eng)";
    public int Priority => 30;
    public bool IsAvailable => _tesseractPath is not null;
    public string AvailabilityNote => _tesseractPath is null
        ? "Requires 'tesseract' (+ 'pdftoppm' for PDFs) on PATH"
        : _pdftoppmPath is null
            ? "Available for images only ('pdftoppm' not found for PDFs)"
            : "Available for PDFs & images";

    public TesseractOcrTextExtractor()
    {
        _tesseractPath = FindOnPath("tesseract");
        _pdftoppmPath = FindOnPath("pdftoppm");
    }

    public bool SupportsExtension(string extension) =>
        string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase) || s_imageExtensions.Contains(extension);

    public async Task<AttachmentExtractionResult> ExtractAsync(string filePath, string fileName, CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();

        if (_tesseractPath is null)
        {
            return new AttachmentExtractionResult { ExtractorName = Name, Available = false, Error = AvailabilityNote };
        }

        string ext = Path.GetExtension(fileName).ToLowerInvariant();

        if (ext == ".pdf" && _pdftoppmPath is null)
        {
            return new AttachmentExtractionResult { ExtractorName = Name, Available = false, Error = "pdftoppm not found on PATH for PDF rendering." };
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"mihubot-ocr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string[] imageFiles;

            if (ext == ".pdf")
            {
                string prefix = Path.Combine(tempDir, "page");
                await RunProcessAsync(_pdftoppmPath!, ["-png", "-r", "200", "-l", MaxOcrPages.ToString(), filePath, prefix], cancellationToken);
                imageFiles = Directory.GetFiles(tempDir, "page-*.png").OrderBy(p => p, StringComparer.Ordinal).ToArray();
            }
            else
            {
                imageFiles = [filePath];
            }

            var sb = new StringBuilder();

            foreach (string img in imageFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string pageText = await RunProcessAsync(_tesseractPath, [img, "stdout", "-l", "ces+eng", "--psm", "3"], cancellationToken);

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

            return new AttachmentExtractionResult
            {
                ExtractorName = Name,
                Success = true,
                Text = text,
                PageCount = imageFiles.Length,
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
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task<string> RunProcessAsync(string fileName, string[] args, CancellationToken cancellationToken)
    {
        ProcessTextOutput result = await Process.RunAndCaptureTextAsync(fileName, args, cancellationToken);

        if (result.ExitStatus.Canceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (result.ExitStatus.ExitCode != 0)
        {
            throw new InvalidOperationException($"{Path.GetFileName(fileName)} exited with code {result.ExitStatus.ExitCode}: {result.StandardError.Trim()}");
        }

        return result.StandardOutput;
    }

    private static string? FindOnPath(string binaryName)
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dir.Trim(), binaryName + ext);

                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
