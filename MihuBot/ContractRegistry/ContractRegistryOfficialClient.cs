using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

#nullable enable

namespace MihuBot.ContractRegistry;

/// <summary>
/// Rate-limited, allowlisted HTTP client for official Czech Contract Registry exports and attachments.
/// Only used by background sync and explicit admin attachment archival; never called by search/UI reads.
/// </summary>
public sealed partial class ContractRegistryOfficialClient : IDisposable
{
    public const string IndexUrl = "https://data.smlouvy.gov.cz/index.xml";
    private const long MaxIndexBytes = 12_000_000;
    private static readonly TimeSpan MetadataRequestInterval = TimeSpan.FromMilliseconds(210);
    private static readonly TimeSpan AttachmentRequestInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultAttachmentCooldown = TimeSpan.FromMinutes(5);
    private const int ProxyFailureThreshold = 3;
    private static readonly TimeSpan MinProxyFailureBackoff = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxProxyFailureBackoff = TimeSpan.FromMinutes(30);

    // One client per configured proxy. Metadata requests always use the first one, while attachment
    // downloads are rate limited separately for each proxy so that they can run in parallel.
    private readonly HttpClient[] _clients;
    private readonly TimeProvider _timeProvider;
    private readonly long _startedAt;
    private readonly object _rateLock = new();
    private TimeSpan _nextMetadataRequest;
    private readonly TimeSpan[] _nextAttachmentRequests;
    private readonly int[] _consecutiveProxyFailures;

    public int ProxyCount => _clients.Length;

    /// <summary>Whether attachment downloads through the proxy can start soon, i.e. it isn't cooling down after throttling or repeated failures.</summary>
    public bool IsProxyAvailable(int proxy)
    {
        lock (_rateLock)
        {
            return _nextAttachmentRequests[proxy] - _timeProvider.GetElapsedTime(_startedAt) <= AttachmentRequestInterval;
        }
    }

    /// <summary>Whether several downloads through the proxy in a row failed to connect, so the latest failure is likely the proxy's fault rather than the file's.</summary>
    public bool IsProxyFailing(int proxy)
    {
        lock (_rateLock)
        {
            return _consecutiveProxyFailures[proxy] > 1;
        }
    }

    /// <param name="proxyUrls">Optional HTTP(S) proxy URLs, separated by <c>;</c> or <c>,</c>.</param>
    public ContractRegistryOfficialClient(string? proxyUrls = null)
        : this([.. ParseProxyUrls(proxyUrls).Select(CreateHandler)], TimeProvider.System)
    {
    }

    internal ContractRegistryOfficialClient(HttpMessageHandler handler, TimeProvider timeProvider)
        : this([handler], timeProvider)
    {
    }

    internal ContractRegistryOfficialClient(HttpMessageHandler[] handlers, TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
        _startedAt = timeProvider.GetTimestamp();
        _nextAttachmentRequests = new TimeSpan[handlers.Length];
        _consecutiveProxyFailures = new int[handlers.Length];
        _clients = [.. handlers.Select(CreateClient)];
    }

    private static HttpClient CreateClient(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler)
        {
            MaxResponseContentBufferSize = MaxIndexBytes,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return http;
    }

    private static string?[] ParseProxyUrls(string? proxyUrls)
    {
        string?[] urls = proxyUrls?.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        return urls.Length == 0 ? [null] : urls;
    }

    private static HttpClientHandler CreateHandler(string? proxyUrl)
    {
        Uri? proxyUri = null;

        if (!string.IsNullOrWhiteSpace(proxyUrl) &&
            (!Uri.TryCreate(proxyUrl, UriKind.Absolute, out proxyUri) ||
            proxyUri.Scheme is not ("http" or "https")))
        {
            throw new ArgumentException("ContractRegistry:ProxyUrl must contain absolute HTTP or HTTPS proxy URLs.", nameof(proxyUrl));
        }

        return new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            Proxy = proxyUri is null ? null : new WebProxy(proxyUri),
        };
    }

    public static bool IsAllowedMetadataUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) && MetadataUrlRegex().IsMatch(url);

    public static bool IsAllowedAttachmentUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) && AttachmentUrlRegex().IsMatch(url);

    public async Task<List<RegistryMonthManifest>> DownloadIndexAsync(CancellationToken cancellationToken)
    {
        await WaitForRequestSlotAsync(attachmentProxy: null, cancellationToken);

        byte[] xml = await _clients[0].GetByteArrayAsync(IndexUrl, cancellationToken);
        return ParseIndexXml(xml);
    }

    public static List<RegistryMonthManifest> ParseIndexXml(byte[] xmlBytes)
    {
        using var ms = new MemoryStream(xmlBytes);
        XDocument doc = XDocument.Load(ms);
        var seen = new HashSet<int>();
        var months = new List<RegistryMonthManifest>();

        foreach (XElement entry in doc.Descendants())
        {
            if (!string.Equals(entry.Name.LocalName, "dump", StringComparison.Ordinal))
            {
                continue;
            }

            string? url = entry.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "odkaz", StringComparison.Ordinal))?.Value?.Trim();

            if (string.IsNullOrEmpty(url))
            {
                continue;
            }

            Match match = MonthlyDumpUrlRegex().Match(url);

            if (!match.Success)
            {
                continue;
            }

            int urlYear = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            int urlMonth = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);

            string? rokText = entry.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "rok", StringComparison.Ordinal))?.Value;
            string? mesicText = entry.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "mesic", StringComparison.Ordinal))?.Value;

            if (urlMonth < 1 || urlMonth > 12 ||
                !int.TryParse(rokText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rok) ||
                !int.TryParse(mesicText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mesic) ||
                rok != urlYear || mesic != urlMonth)
            {
                throw new InvalidDataException($"Invalid date in index for {url}");
            }

            XElement? hashEl = entry.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "hashDumpu", StringComparison.Ordinal));
            string? algRaw = hashEl?.Attribute("algoritmus")?.Value?.Trim().ToLowerInvariant();
            string algorithm = algRaw switch
            {
                "sha1" => "sha1",
                "sha2" or "sha256" => "sha256",
                _ => throw new InvalidDataException($"Unsupported hash algorithm '{algRaw}' for {url}")
            };

            string checksum = hashEl?.Value?.Trim().ToLowerInvariant() ?? string.Empty;
            int expectedHexLen = algorithm == "sha1" ? 40 : 64;

            if (checksum.Length != expectedHexLen || !HexRegex().IsMatch(checksum))
            {
                throw new InvalidDataException($"Invalid checksum in index for {url}");
            }

            string? sizeText = entry.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "velikostDumpu", StringComparison.Ordinal))?.Value;

            if (!long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long expectedBytes) || expectedBytes <= 0)
            {
                throw new InvalidDataException($"Invalid size in index for {url}");
            }

            string generated = entry.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "casGenerovani", StringComparison.Ordinal))?.Value?.Trim() ?? string.Empty;
            int monthKey = (urlYear * 100) + urlMonth;

            if (!seen.Add(monthKey))
            {
                throw new InvalidDataException($"Duplicate monthly index entry for {monthKey}");
            }

            months.Add(new RegistryMonthManifest(monthKey, url, expectedBytes, algorithm, checksum, generated));
        }

        if (months.Count == 0)
        {
            throw new InvalidDataException("No monthly exports found in index.xml.");
        }

        return months;
    }

    public async Task DownloadAndVerifyDumpAsync(RegistryMonthManifest manifest, string destinationPath, CancellationToken cancellationToken)
    {
        if (!IsAllowedMetadataUrl(manifest.Url))
        {
            throw new InvalidDataException($"Disallowed metadata URL: {manifest.Url}");
        }

        await WaitForRequestSlotAsync(attachmentProxy: null, cancellationToken);

        using HttpResponseMessage response = await _clients[0].GetAsync(manifest.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        using IncrementalHash hasher = manifest.HashAlgorithm == "sha1"
            ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1)
            : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        long totalRead = await CopyDownloadAsync(attachmentProxy: null, response.Content, destinationPath, manifest.ExpectedBytes, hasher, cancellationToken);

        if (totalRead > manifest.ExpectedBytes)
        {
            throw new InvalidDataException($"Dump {manifest.Month} exceeded expected size of {manifest.ExpectedBytes} bytes.");
        }

        if (totalRead != manifest.ExpectedBytes)
        {
            throw new InvalidDataException($"Dump {manifest.Month} expected {manifest.ExpectedBytes} bytes but received {totalRead}.");
        }

        string actualHash = Convert.ToHexStringLower(hasher.GetHashAndReset());

        if (!string.Equals(actualHash, manifest.ExpectedHash, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Dump {manifest.Month} checksum mismatch: expected {manifest.ExpectedHash}, got {actualHash}.");
        }
    }

    public static async IAsyncEnumerable<ParsedContractRecord> StreamDumpRecordsAsync(string dumpFilePath, int month, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using FileStream fs = new(dumpFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var settings = new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreWhitespace = false,
        };

        using XmlReader reader = XmlReader.Create(fs, settings);

        bool hasNode = await reader.ReadAsync();

        while (hasNode)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (reader.NodeType == XmlNodeType.Element &&
                string.Equals(reader.LocalName, "zaznam", StringComparison.Ordinal))
            {
                // XNode.ReadFromAsync advances the reader past </zaznam> onto the next node directly.
                if (await XNode.ReadFromAsync(reader, cancellationToken) is XElement element)
                {
                    yield return ContractMetadataParser.ParseXmlRecord(element, month);
                }

                hasNode = !reader.EOF;
            }
            else
            {
                hasNode = await reader.ReadAsync();
            }
        }
    }

    /// <summary>Downloads an attachment, verifying it against the hash declared in the metadata when it uses a known algorithm.</summary>
    public async Task<DownloadedAttachmentResult> DownloadAttachmentAsync(int proxy, string upstreamUrl, string? hashAlgorithm, string? expectedHash, string tempFilePath, long maxBytes, CancellationToken cancellationToken)
    {
        if (!IsAllowedAttachmentUrl(upstreamUrl))
        {
            return new DownloadedAttachmentResult(LocalAttachmentStatus.FailedPermanently, 0, null, $"Disallowed attachment URL: {upstreamUrl}");
        }

        await WaitForRequestSlotAsync(proxy, cancellationToken);

        DownloadedAttachmentResult result = await DownloadAttachmentCoreAsync(proxy, upstreamUrl, hashAlgorithm, expectedHash, tempFilePath, maxBytes, cancellationToken);
        RecordProxyResult(proxy, success: true);
        return result;
    }

    // Connection, tunnel and timeout failures, as opposed to error responses from the registry.
    private static bool IsTransportFailure(Exception ex, CancellationToken cancellationToken) =>
        (ex is HttpRequestException or IOException or OperationCanceledException) && !cancellationToken.IsCancellationRequested;

    private void RecordProxyResult(int proxy, bool success)
    {
        lock (_rateLock)
        {
            if (success)
            {
                _consecutiveProxyFailures[proxy] = 0;
                return;
            }

            int failures = ++_consecutiveProxyFailures[proxy];

            if (failures < ProxyFailureThreshold)
            {
                return;
            }

            TimeSpan backoff = MinProxyFailureBackoff * (1 << Math.Min(failures - ProxyFailureThreshold, 5));
            TimeSpan resumeAt = _timeProvider.GetElapsedTime(_startedAt) + (backoff < MaxProxyFailureBackoff ? backoff : MaxProxyFailureBackoff);

            if (resumeAt > _nextAttachmentRequests[proxy])
            {
                _nextAttachmentRequests[proxy] = resumeAt;
            }
        }
    }

    private async Task<DownloadedAttachmentResult> DownloadAttachmentCoreAsync(int proxy, string upstreamUrl, string? hashAlgorithm, string? expectedHash, string tempFilePath, long maxBytes, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await GetAttachmentResponseAsync(proxy, upstreamUrl, cancellationToken);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - _timeProvider.GetUtcNow());
            TimeSpan cooldown = retryAfter is { } delay && delay >= TimeSpan.Zero ? delay : DefaultAttachmentCooldown;

            lock (_rateLock)
            {
                TimeSpan resumeAt = _timeProvider.GetElapsedTime(_startedAt) + cooldown;

                if (resumeAt > _nextAttachmentRequests[proxy])
                {
                    _nextAttachmentRequests[proxy] = resumeAt;
                }
            }

            return new DownloadedAttachmentResult(LocalAttachmentStatus.Failed, 0, null, $"HTTP 429; requested attachment cooldown: {cooldown:c}.");
        }

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return new DownloadedAttachmentResult(LocalAttachmentStatus.MissingUpstream, 0, null, $"HTTP {(int)response.StatusCode}");
        }

        if (!response.IsSuccessStatusCode)
        {
            // Other client errors won't resolve by retrying; server errors, timeouts and throttling are retried with backoff.
            bool permanent = (int)response.StatusCode is >= 400 and < 500 && response.StatusCode != HttpStatusCode.RequestTimeout;
            LocalAttachmentStatus status = permanent ? LocalAttachmentStatus.FailedPermanently : LocalAttachmentStatus.Failed;
            return new DownloadedAttachmentResult(status, 0, null, $"HTTP {(int)response.StatusCode}");
        }

        if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
        {
            return new DownloadedAttachmentResult(LocalAttachmentStatus.SkippedTooLarge, contentLength, null, $"Size {contentLength:N0} bytes exceeds cap of {maxBytes:N0} bytes.");
        }

        string? contentType = response.Content.Headers.ContentType?.MediaType;

        using IncrementalHash? hasher = TryGetHashAlgorithm(hashAlgorithm) is { } algorithm && !string.IsNullOrEmpty(expectedHash) ? IncrementalHash.CreateHash(algorithm) : null;
        long totalRead = await CopyDownloadAsync(proxy, response.Content, tempFilePath, maxBytes, hasher, cancellationToken);

        if (totalRead > maxBytes)
        {
            return new DownloadedAttachmentResult(LocalAttachmentStatus.SkippedTooLarge, totalRead, contentType, $"Stream exceeded cap of {maxBytes:N0} bytes.");
        }

        if (hasher is not null && !string.Equals(Convert.ToHexStringLower(hasher.GetHashAndReset()), expectedHash!.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            // E.g. an error page or a truncated response. Retried with backoff like other transient failures.
            return new DownloadedAttachmentResult(LocalAttachmentStatus.Failed, totalRead, contentType, $"Downloaded file doesn't match the {hashAlgorithm} hash in the metadata.");
        }

        return new DownloadedAttachmentResult(LocalAttachmentStatus.Downloaded, totalRead, contentType, null);
    }

    private async Task<HttpResponseMessage> GetAttachmentResponseAsync(int proxy, string upstreamUrl, CancellationToken cancellationToken)
    {
        try
        {
            return await _clients[proxy].GetAsync(upstreamUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            RecordProxyResult(proxy, success: false);
            throw;
        }
    }

    private async Task<long> CopyDownloadAsync(int? attachmentProxy, HttpContent content, string destinationPath, long maxBytes, IncrementalHash? hasher, CancellationToken cancellationToken)
    {
        await using Stream network = await content.ReadAsStreamAsync(cancellationToken);
        await using FileStream output = new(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        byte[] buffer = new byte[65536];
        long totalRead = 0;

        while (true)
        {
            idleCts.CancelAfter(TimeSpan.FromSeconds(45));
            int read;

            // Only network failures count against the proxy, not local file errors.
            try
            {
                read = await network.ReadAsync(buffer, idleCts.Token);
            }
            catch (Exception ex) when (attachmentProxy is int proxy && IsTransportFailure(ex, cancellationToken))
            {
                RecordProxyResult(proxy, success: false);
                throw;
            }

            if (read == 0)
            {
                break;
            }

            totalRead += read;

            if (totalRead > maxBytes)
            {
                break;
            }

            hasher?.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return totalRead;
    }

    private static HashAlgorithmName? TryGetHashAlgorithm(string? name) => name?.Trim().ToUpperInvariant() switch
    {
        "SHA256" or "SHA-256" => HashAlgorithmName.SHA256,
        "SHA384" or "SHA-384" => HashAlgorithmName.SHA384,
        "SHA512" or "SHA-512" => HashAlgorithmName.SHA512,
        "SHA1" or "SHA-1" => HashAlgorithmName.SHA1,
        _ => null,
    };

    private async Task WaitForRequestSlotAsync(int? attachmentProxy, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan delay;

            lock (_rateLock)
            {
                ref TimeSpan nextRequest = ref (attachmentProxy is int proxy ? ref _nextAttachmentRequests[proxy] : ref _nextMetadataRequest);
                TimeSpan now = _timeProvider.GetElapsedTime(_startedAt);
                delay = nextRequest - now;

                if (delay <= TimeSpan.Zero)
                {
                    nextRequest = now + (attachmentProxy is null ? MetadataRequestInterval : AttachmentRequestInterval);
                    return;
                }
            }

            // A Retry-After deadline can exceed the maximum delay supported by a timer.
            await Task.Delay(delay > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : delay, _timeProvider, cancellationToken);
        }
    }

    public void Dispose()
    {
        foreach (HttpClient http in _clients)
        {
            http.Dispose();
        }
    }

    [GeneratedRegex(@"^https://data\.smlouvy\.gov\.cz/(index|dump_\d{4}_\d{2})\.xml$", RegexOptions.CultureInvariant)]
    private static partial Regex MetadataUrlRegex();

    [GeneratedRegex(@"^https://data\.smlouvy\.gov\.cz/dump_(\d{4})_(\d{2})\.xml$", RegexOptions.CultureInvariant)]
    private static partial Regex MonthlyDumpUrlRegex();

    [GeneratedRegex(@"^https://smlouvy\.gov\.cz/smlouva/soubor/(?!\.\.?/)[^/\s?#]+/(?!\.\.?$)[^/\s?#]+$", RegexOptions.CultureInvariant)]
    private static partial Regex AttachmentUrlRegex();

    [GeneratedRegex(@"^[a-f0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex HexRegex();
}

public sealed record DownloadedAttachmentResult(LocalAttachmentStatus Status, long SizeBytes, string? ContentType, string? Error);
