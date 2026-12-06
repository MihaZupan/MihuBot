using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;

#nullable enable

namespace MihuBot.ContractRegistry.Extraction;

/// <summary>
/// Tier 1 local extractor for DOCX, XLSX, ODT, RTF, and plain-text formats using pure in-box .NET.
/// Streams XML with bounded decompressed byte limits to guard against ZIP bombs.
/// </summary>
public sealed partial class OpenXmlAndPlainTextExtractor : IContractAttachmentTextExtractor
{
    private const int MaxChars = 500_000;
    private const long MaxDecompressedBytes = 20L * 1024 * 1024;

    private static readonly HashSet<string> s_extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".odt", ".rtf", ".txt", ".csv", ".json", ".xml", ".html", ".htm"
    };

    public string Name => "OpenXML / PlainText (local)";
    public int Priority => 10;
    public bool IsAvailable => true;
    public string AvailabilityNote => "Built-in pure .NET";

    public bool SupportsExtension(string extension) => s_extensions.Contains(extension);

    public async Task<AttachmentExtractionResult> ExtractAsync(string filePath, string fileName, CancellationToken cancellationToken)
    {
        Stopwatch sw = Stopwatch.StartNew();
        string ext = Path.GetExtension(fileName).ToLowerInvariant();

        try
        {
            string text = ext switch
            {
                ".docx" => ExtractXmlFromZip(filePath, "word/document.xml", cancellationToken),
                ".xlsx" => ExtractXmlFromZip(filePath, "xl/sharedStrings.xml", cancellationToken),
                ".odt" => ExtractXmlFromZip(filePath, "content.xml", cancellationToken),
                ".rtf" => StripRtf(await ReadBoundedTextAsync(filePath, cancellationToken)),
                _ => await ReadBoundedTextAsync(filePath, cancellationToken),
            };

            if (text.Length > MaxChars)
            {
                text = text[..MaxChars];
            }

            return new AttachmentExtractionResult
            {
                ExtractorName = Name,
                Success = true,
                Text = text.Trim(),
                PageCount = 1,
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

    private static async Task<string> ReadBoundedTextAsync(string filePath, CancellationToken cancellationToken)
    {
        await using FileStream fs = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        char[] buffer = new char[Math.Min(MaxChars, 65536)];
        var sb = new StringBuilder();
        int read;

        while (sb.Length < MaxChars && (read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaxChars - sb.Length)), cancellationToken)) > 0)
        {
            sb.Append(buffer, 0, read);
        }

        return sb.ToString();
    }

    private static string ExtractXmlFromZip(string filePath, string entryPath, CancellationToken cancellationToken)
    {
        using ZipArchive archive = ZipFile.OpenRead(filePath);
        ZipArchiveEntry? entry = archive.GetEntry(entryPath);

        if (entry is null)
        {
            return string.Empty;
        }

        if (entry.Length > MaxDecompressedBytes)
        {
            throw new InvalidDataException($"Compressed entry '{entryPath}' expands to {entry.Length:N0} bytes, exceeding the {MaxDecompressedBytes:N0}-byte safety cap.");
        }

        using Stream rawStream = entry.Open();
        using var boundedStream = new BoundedReadStream(rawStream, MaxDecompressedBytes);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = MaxDecompressedBytes,
        };

        using XmlReader reader = XmlReader.Create(boundedStream, settings);
        var sb = new StringBuilder();

        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA && !string.IsNullOrWhiteSpace(reader.Value))
            {
                sb.Append(reader.Value).Append(' ');

                if (sb.Length >= MaxChars)
                {
                    break;
                }
            }
        }

        return sb.ToString();
    }

    private sealed class BoundedReadStream(Stream inner, long maxBytes) : Stream
    {
        private long _totalRead;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _totalRead; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            _totalRead += read;

            if (_totalRead > maxBytes)
            {
                throw new InvalidDataException($"Decompressed stream exceeded {maxBytes:N0}-byte safety cap.");
            }

            return read;
        }
    }

    private static string StripRtf(string rtf)
    {
        string noGroups = RtfControlWordRegex().Replace(rtf, " ");
        string noBraces = noGroups.Replace("{", "", StringComparison.Ordinal).Replace("}", "", StringComparison.Ordinal);
        return WhitespaceRegex().Replace(noBraces, " ").Trim();
    }

    [GeneratedRegex(@"\\([a-z]+-?\d* ?|'([0-9a-fA-F]{2}))", RegexOptions.CultureInvariant)]
    private static partial Regex RtfControlWordRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
