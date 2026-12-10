using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using MihuBot.ContractRegistry;
using MihuBot.ContractRegistry.Extraction;
using Microsoft.Extensions.Time.Testing;

namespace MihuBot.Tests.ContractRegistry;

public sealed class ContractRegistryTests : IDisposable
{
    private readonly string _tempDir;

    public ContractRegistryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mihubot-cr-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task DownloadIndexAsync_UsesConfiguredProxy()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();

        using var client = new ContractRegistryOfficialClient($"http://{proxy.LocalEndpoint}");
        Task<List<RegistryMonthManifest>> download = client.DownloadIndexAsync(timeout.Token);
        using TcpClient connection = await proxy.AcceptTcpClientAsync(timeout.Token);
        using NetworkStream stream = connection.GetStream();
        using var reader = new StreamReader(stream);
        string? requestLine = await reader.ReadLineAsync(timeout.Token);

        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 })
        {
        }

        await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), timeout.Token);

        await Assert.ThrowsAsync<HttpRequestException>(async () => await download);
        Assert.Equal("CONNECT data.smlouvy.gov.cz:443 HTTP/1.1", requestLine);
    }

    [Fact]
    public async Task DownloadAttachmentAsync_SpacesRequestsFiveSecondsApart()
    {
        var time = new FakeTimeProvider();
        using var client = new ContractRegistryOfficialClient(new RegistryResponseHandler(_ => new(HttpStatusCode.NotFound)), time);
        Assert.Equal(LocalAttachmentStatus.MissingUpstream, (await DownloadAttachmentAsync(client)).Status);

        Task<DownloadedAttachmentResult> next = DownloadAttachmentAsync(client);
        time.Advance(TimeSpan.FromSeconds(4));
        Assert.False(next.IsCompleted);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(LocalAttachmentStatus.MissingUpstream, (await next.WaitAsync(TimeSpan.FromSeconds(5))).Status);
    }

    [Theory]
    [InlineData("delta", 90)]
    [InlineData("date", 90)]
    [InlineData("missing", 300)]
    public async Task DownloadAttachmentAsync_Enforces429CooldownWithoutDelayingMetadata(string header, int expectedSeconds)
    {
        var time = new FakeTimeProvider();
        TimeSpan cooldown = TimeSpan.FromSeconds(expectedSeconds);
        int attachmentRequests = 0;
        using var client = new ContractRegistryOfficialClient(new RegistryResponseHandler(request =>
        {
            if (request.RequestUri == new Uri(ContractRegistryOfficialClient.IndexUrl))
            {
                return new(HttpStatusCode.BadGateway);
            }

            if (++attachmentRequests > 1)
            {
                return new(HttpStatusCode.NotFound);
            }

            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = header switch
            {
                "delta" => new RetryConditionHeaderValue(cooldown),
                "date" => new RetryConditionHeaderValue(time.GetUtcNow() + cooldown),
                _ => null,
            };
            return response;
        }), time);

        Assert.Equal(LocalAttachmentStatus.Failed, (await DownloadAttachmentAsync(client)).Status);

        Task<DownloadedAttachmentResult> next = DownloadAttachmentAsync(client);
        HttpRequestException metadataError = await Assert.ThrowsAsync<HttpRequestException>(async () => await client.DownloadIndexAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(HttpStatusCode.BadGateway, metadataError.StatusCode);

        time.Advance(cooldown - TimeSpan.FromSeconds(1));
        Assert.Equal(1, attachmentRequests);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(LocalAttachmentStatus.MissingUpstream, (await next.WaitAsync(TimeSpan.FromSeconds(5))).Status);
    }

    [Fact]
    public async Task DownloadAttachmentAsync_RateLimitsEachProxySeparately()
    {
        var time = new FakeTimeProvider();
        using var client = new ContractRegistryOfficialClient([new RegistryResponseHandler(_ => new(HttpStatusCode.NotFound)), new RegistryResponseHandler(_ => new(HttpStatusCode.NotFound))], time);
        Assert.Equal(2, client.ProxyCount);
        Assert.Equal(LocalAttachmentStatus.MissingUpstream, (await DownloadAttachmentAsync(client, proxy: 0)).Status);
        Assert.Equal(LocalAttachmentStatus.MissingUpstream, (await DownloadAttachmentAsync(client, proxy: 1).WaitAsync(TimeSpan.FromSeconds(5))).Status);

        Task<DownloadedAttachmentResult> next = DownloadAttachmentAsync(client, proxy: 1);
        time.Advance(TimeSpan.FromSeconds(4));
        Assert.False(next.IsCompleted);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(LocalAttachmentStatus.MissingUpstream, (await next.WaitAsync(TimeSpan.FromSeconds(5))).Status);
    }

    [Fact]
    public async Task DownloadAttachmentAsync_BacksOffProxyAfterRepeatedFailures()
    {
        var time = new FakeTimeProvider();
        using var client = new ContractRegistryOfficialClient([new RegistryResponseHandler(_ => throw new HttpRequestException("Proxy down")), new RegistryResponseHandler(_ => new(HttpStatusCode.NotFound))], time);

        for (int i = 0; i < 3; i++)
        {
            Assert.True(client.IsProxyAvailable(0));
            Assert.Equal(i > 1, client.IsProxyFailing(0));
            Task<DownloadedAttachmentResult> download = DownloadAttachmentAsync(client, proxy: 0);
            time.Advance(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<HttpRequestException>(async () => await download.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        Assert.False(client.IsProxyAvailable(0));
        Assert.True(client.IsProxyAvailable(1));

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(client.IsProxyAvailable(0));
    }

    private static Task<DownloadedAttachmentResult> DownloadAttachmentAsync(ContractRegistryOfficialClient client, int proxy = 0) =>
        client.DownloadAttachmentAsync(proxy, "https://smlouvy.gov.cz/smlouva/soubor/12345/doc.pdf", null, null, "", 1024, CancellationToken.None);

    private sealed class RegistryResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public void TextNormalization_FoldsCzechDiacriticsAndExtractsTerms()
    {
        Assert.Equal("policie ceske republiky - statni zastupitelstvi", TextNormalization.FoldDiacritics("Policie České republiky - Státní zastupitelství"));
        Assert.Equal(["vezenska", "sluzba", "cr"], TextNormalization.ExtractSearchTerms("Vězeňská služba ČR!"));
        Assert.Equal("00007064", TextNormalization.NormalizeIco(" 00007064 "));
        Assert.Equal(string.Empty, TextNormalization.NormalizeIco("0000-7064"));
    }

    [Fact]
    public void ToSearchText_KeepsOnlyTheWordsQueryTermsAreBuiltFrom()
    {
        const string Text = "ŠKODA AUTO a.s., Microsoft s.r.o. (smlouva-č.1.pdf)";

        Assert.Equal("skoda auto a s microsoft s r o smlouva c 1 pdf", TextNormalization.ToSearchText(Text));
        Assert.Equal(TextNormalization.ExtractSearchTerms(Text), TextNormalization.ToSearchText(Text).Split(' '));
    }

    [Fact]
    public void BuildEmbeddingText_IncludesLinkedContractAndExtraDetails()
    {
        var summary = new ContractSummary { Subject = "Dodatek č. 3", LinkedContractId = "2207870", ForeignCurrency = "EUR", ForeignCurrencyValue = 4000m };
        var publisher = new ContractParty { Name = "Policie ČR", Ico = "00007064", Department = "Odbor správy majetku", IsPayer = "1" };
        ContractParty[] parties = [new() { Name = "Jan Novák", Ico = "12345678", Type = "PFO", IsRecipient = "1", Department = "Obchodní oddělení", Address = "Lhotecká 559/7, Praha 4" }];
        var details = new ContractEmbeddingDetails(publisher, "Mgr. Pavel Bacík", null, "podléhá obchodnímu tajemství", "Z2025-054414", "Nebyt.prostor, Vyšní Lhoty");

        string text = ContractMetadataParser.BuildEmbeddingText(summary, parties, [], details);

        Assert.Contains("Follows up on contract 2207870: Nebyt.prostor, Vyšní Lhoty", text, StringComparison.Ordinal);
        Assert.Contains("Publisher: Policie ČR (ICO 00007064, payer); Department: Odbor správy majetku", text, StringComparison.Ordinal);
        Assert.Contains("Counterparty: Jan Novák (ICO 12345678, Sole trader, recipient); Department: Obchodní oddělení; Address: Lhotecká 559/7, Praha 4", text, StringComparison.Ordinal);
        Assert.Contains("Value EUR: 4,000.00", text, StringComparison.Ordinal);
        Assert.Contains("Price not stated: podléhá obchodnímu tajemství", text, StringComparison.Ordinal);
        Assert.Contains("Procurement number: Z2025-054414", text, StringComparison.Ordinal);
        Assert.Contains("Approved by: Mgr. Pavel Bacík", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ContractMetadataParser_ParsesXmlIncludingNestedForeignCurrencyAndParties()
    {
        XElement xml = XElement.Parse("""
            <zaznam xmlns="http://portal.gov.cz/rejstriky/ISRS/1.2/">
              <identifikator>
                <idSmlouvy>123456</idSmlouvy>
                <idVerze>789012</idVerze>
              </identifikator>
              <odkaz>https://smlouvy.gov.cz/smlouva/789012</odkaz>
              <casZverejneni>2026-11-15T10:30:00+01:00</casZverejneni>
              <smlouva>
                <subjekt>
                  <nazev>Policie České republiky</nazev>
                  <ico>00007064</ico>
                  <datovaSchranka>gs9ai55</datovaSchranka>
                  <adresa>Strojnická 27, Praha 7</adresa>
                </subjekt>
                <smluvniStrana>
                  <nazev>Dodavatel s.r.o.</nazev>
                  <ico>27123456</ico>
                  <datovaSchranka>ab12cd3</datovaSchranka>
                  <identifikace>PO</identifikace>
                </smluvniStrana>
                <predmet>Nákup služebních vozidel</predmet>
                <datumUzavreni>2026-11-10</datumUzavreni>
                <cisloSmlouvy>P-2026-001</cisloSmlouvy>
                <hodnotaBezDph>1000000.00</hodnotaBezDph>
                <hodnotaVcetneDph>1210000.50</hodnotaVcetneDph>
                <ciziMena>
                  <hodnota>48000.25</hodnota>
                  <mena>EUR</mena>
                </ciziMena>
                <schvalil>Jan Novák</schvalil>
                <navazanyZaznam>2207870</navazanyZaznam>
                <cenaNeuvedena>podléhá obchodnímu tajemství</cenaNeuvedena>
                <evidencniCisloZakazky> Z2025-054414 </evidencniCisloZakazky>
              </smlouva>
              <prilohy>
                <priloha>
                  <nazevSouboru>smlouva_vozidla.pdf</nazevSouboru>
                  <hash algoritmus="sha256">aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa</hash>
                  <odkaz>https://smlouvy.gov.cz/smlouva/soubor/abc/smlouva_vozidla.pdf</odkaz>
                </priloha>
              </prilohy>
              <platnyZaznam>1</platnyZaznam>
            </zaznam>
            """);

        ParsedContractRecord parsed = ContractMetadataParser.ParseXmlRecord(xml, 202611);

        Assert.Equal("123456", parsed.ContractId);
        Assert.Equal("789012", parsed.VersionId);
        Assert.True(parsed.Active);
        Assert.Equal("Policie České republiky", parsed.Publisher);
        Assert.Equal("00007064", parsed.PublisherIco);
        Assert.Equal("gs9ai55", parsed.PublisherDetail?.DataBox);
        Assert.Equal("Strojnická 27, Praha 7", parsed.PublisherDetail?.Address);
        Assert.Equal(1_210_000.50m, parsed.ValueWithVatCzk);
        Assert.Equal(1_000_000.00m, parsed.ValueWithoutVatCzk);
        Assert.Equal("EUR", parsed.ForeignCurrency);
        Assert.Equal(48_000.25m, parsed.ForeignCurrencyValue);
        Assert.Equal("Jan Novák", parsed.ApprovedBy);
        Assert.Equal("2207870", parsed.LinkedContractId);
        Assert.Equal("podléhá obchodnímu tajemství", parsed.PriceNotStatedReason);
        Assert.Equal("Z2025-054414", parsed.ProcurementNumber);
        Assert.Single(parsed.Parties);
        Assert.Equal("PO", parsed.Parties[0].Type);
        Assert.Equal("27123456", parsed.Parties[0].Ico);
        Assert.Equal("Dodavatel s.r.o.", parsed.Parties[0].Name);
        Assert.Single(parsed.Attachments);
        Assert.Equal("smlouva_vozidla.pdf", parsed.Attachments[0].FileName);
        Assert.Equal("policie ceske republiky", parsed.PublisherSearchText);
        Assert.Equal("dodavatel s r o", parsed.PartySearchText);
        Assert.Contains("nakup sluzebnich vozidel", parsed.SubjectSearchText, StringComparison.Ordinal);
        Assert.DoesNotContain("vozidel", parsed.SearchText, StringComparison.Ordinal);
        Assert.Contains("obchodnimu tajemstvi", parsed.SearchText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamDumpRecordsAsync_ReadsAllAdjacentRecordsWithoutSkipping()
    {
        string dumpPath = Path.Combine(_tempDir, "compact_dump.xml");
        await File.WriteAllTextAsync(dumpPath,
            "<dump><zaznam><identifikator><idSmlouvy>1</idSmlouvy><idVerze>11</idVerze></identifikator><smlouva><predmet>First</predmet></smlouva></zaznam>" +
            "<zaznam><identifikator><idSmlouvy>2</idSmlouvy><idVerze>22</idVerze></identifikator><smlouva><predmet>Second</predmet></smlouva></zaznam>" +
            "<zaznam><identifikator><idSmlouvy>3</idSmlouvy><idVerze>33</idVerze></identifikator><smlouva><predmet>Third</predmet></smlouva></zaznam></dump>");

        List<ParsedContractRecord> records = [];

        await foreach (ParsedContractRecord rec in ContractRegistryOfficialClient.StreamDumpRecordsAsync(dumpPath, 202611, CancellationToken.None))
        {
            records.Add(rec);
        }

        Assert.Equal(["11", "22", "33"], records.Select(r => r.VersionId).ToArray());
    }

    [Fact]
    public void BuildStoragePath_IsUniquePerDownloadAndBlocksActiveWebExtensions()
    {
        Assert.Matches("^[0-9a-f]{32}\\.pdf$", ContractRegistryAttachmentService.BuildStoragePath("smlouva.PDF"));
        Assert.EndsWith(".docx", ContractRegistryAttachmentService.BuildStoragePath("priloha.docx"), StringComparison.Ordinal);
        Assert.EndsWith(".bin", ContractRegistryAttachmentService.BuildStoragePath("evil.html"), StringComparison.Ordinal);
        Assert.EndsWith(".bin", ContractRegistryAttachmentService.BuildStoragePath("vector.svg"), StringComparison.Ordinal);
        Assert.EndsWith(".bin", ContractRegistryAttachmentService.BuildStoragePath("payload.xml"), StringComparison.Ordinal);
        Assert.EndsWith(".bin", ContractRegistryAttachmentService.BuildStoragePath("script.js"), StringComparison.Ordinal);
        Assert.NotEqual(ContractRegistryAttachmentService.BuildStoragePath("a.pdf"), ContractRegistryAttachmentService.BuildStoragePath("a.pdf"));
    }

    [Fact]
    public void OfficialClient_ValidatesAllowedUrlsAndIndexXml()
    {
        Assert.True(ContractRegistryOfficialClient.IsAllowedMetadataUrl("https://data.smlouvy.gov.cz/index.xml"));
        Assert.True(ContractRegistryOfficialClient.IsAllowedMetadataUrl("https://data.smlouvy.gov.cz/dump_2026_11.xml"));
        Assert.False(ContractRegistryOfficialClient.IsAllowedMetadataUrl("https://evil.example/dump_2026_11.xml"));

        Assert.True(ContractRegistryOfficialClient.IsAllowedAttachmentUrl("https://smlouvy.gov.cz/smlouva/soubor/12345/doc.pdf"));
        Assert.False(ContractRegistryOfficialClient.IsAllowedAttachmentUrl("https://smlouvy.gov.cz/smlouva/12345"));
        Assert.False(ContractRegistryOfficialClient.IsAllowedAttachmentUrl("http://smlouvy.gov.cz/smlouva/soubor/12345/doc.pdf"));
        Assert.False(ContractRegistryOfficialClient.IsAllowedAttachmentUrl("https://smlouvy.gov.cz/smlouva/soubor/12345/doc.pdf/../../admin"));
        Assert.False(ContractRegistryOfficialClient.IsAllowedAttachmentUrl("https://smlouvy.gov.cz/smlouva/soubor/../doc.pdf"));
        Assert.False(ContractRegistryOfficialClient.IsAllowedAttachmentUrl("https://smlouvy.gov.cz/smlouva/soubor/12345/doc.pdf?x=1"));

        string indexXml = """
            <index xmlns="http://portal.gov.cz/rejstriky/ISRS/1.2/">
              <dump>
                <odkaz>https://data.smlouvy.gov.cz/dump_2026_11.xml</odkaz>
                <rok>2026</rok>
                <mesic>11</mesic>
                <velikostDumpu>123456</velikostDumpu>
                <hashDumpu algoritmus="sha256">0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef</hashDumpu>
                <casGenerovani>2026-12-01T00:00:00Z</casGenerovani>
              </dump>
            </index>
            """;

        List<RegistryMonthManifest> months = ContractRegistryOfficialClient.ParseIndexXml(Encoding.UTF8.GetBytes(indexXml));

        Assert.Single(months);
        Assert.Equal(202611, months[0].Month);
        Assert.Equal(123456, months[0].ExpectedBytes);
        Assert.Equal("sha256", months[0].HashAlgorithm);
    }

    [Fact]
    public void RetentionRuleMatcher_MatchesRuleCriteria()
    {
        RetentionRule[] rules =
        [
            new RetentionRule { Name = "Policie ČR", PublisherIcos = ["75151472"] },
            new RetentionRule { Name = "Vězeňská služba ČR", PublisherNameContains = ["vezenska sluzba"] },
        ];

        var policeContract = new ContractSummary
        {
            Id = 1,
            Month = 202611,
            Published = "2026-11-15T10:00:00+01:00",
            Publisher = "Krajské ředitelství policie hlavního města Prahy",
            PublisherIco = "75151472",
            Subject = "Dodávka výstroje",
            ValueWithVatCzk = 500_000m,
        };

        var prisonContract = new ContractSummary
        {
            Id = 2,
            Month = 202611,
            Published = "2026-11-15T10:00:00+01:00",
            Publisher = "Vězeňská služba České republiky",
            PublisherIco = "00212423",
            Subject = "Stravování",
            ValueWithVatCzk = 150_000m,
        };

        var hospitalContract = new ContractSummary
        {
            Id = 3,
            Month = 202611,
            Published = "2026-11-15T10:00:00+01:00",
            Publisher = "Fakultní nemocnice Motol",
            PublisherIco = "00064203",
            Subject = "Léčiva",
            ValueWithVatCzk = 900_000m,
        };

        Assert.Equal(["Policie ČR"], RetentionRuleMatcher.GetMatchingRuleNames(rules, policeContract));
        Assert.Equal(["Vězeňská služba ČR"], RetentionRuleMatcher.GetMatchingRuleNames(rules, prisonContract));
        Assert.Empty(RetentionRuleMatcher.GetMatchingRuleNames(rules, hospitalContract));

        var valueRule = new RetentionRule
        {
            Name = "High value police",
            PublisherNameContains = ["policie"],
            MinValueCzk = 1_000_000m,
        };

        Assert.False(RetentionRuleMatcher.Matches(valueRule, policeContract));
        Assert.True(RetentionRuleMatcher.Matches(valueRule, policeContract with { ValueWithVatCzk = 1_500_000m }));
    }

    [Fact]
    public void RetentionRuleMatcher_MatchesKeywordsAsWordPrefixesWithinTheirField()
    {
        var rule = new RetentionRule { Name = "Stavby", SubjectContains = ["stavby"], PartyNameContains = ["škoda auto"] };

        Assert.True(RetentionRuleMatcher.Matches(rule, new ContractSummary { Subject = "Stavby silnic" }));
        Assert.False(RetentionRuleMatcher.Matches(rule, new ContractSummary { Subject = "Podpora výstavby" }));
        Assert.False(RetentionRuleMatcher.Matches(rule, new ContractSummary { Publisher = "Stavby s.r.o.", Subject = "Opravy" }));
        Assert.True(RetentionRuleMatcher.Matches(rule, new ContractSummary { Subject = "Opravy" }, [new() { Name = "ŠKODA AUTO a.s." }]));
        Assert.False(RetentionRuleMatcher.Matches(rule, new ContractSummary { Subject = "Opravy" }, [new() { Name = "Škodovka" }]));
    }

    [Fact]
    public void SyncAttachments_MatchesFilesByHashAndKeepsOnesRemovedUpstream()
    {
        ParsedAttachment a = new("a.pdf", "sha256", "aa", "https://smlouvy.gov.cz/smlouva/soubor/1/a.pdf");
        ParsedAttachment b = new("b.pdf", "sha256", "bb", "https://smlouvy.gov.cz/smlouva/soubor/2/b.pdf");
        ParsedAttachment c = new("c.pdf", "sha256", "cc", "https://smlouvy.gov.cz/smlouva/soubor/3/c.pdf");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var contract = new CrContractEntry();

        ContractRegistryStore.SyncAttachments(contract, [a, b], now);

        CrAttachmentEntry archivedB = contract.Attachments.Single(e => e.HashValue == "bb");
        archivedB.LocalStatus = (int)LocalAttachmentStatus.Downloaded;
        archivedB.StoragePath = "b.pdf";

        // Upstream drops the first file, which used to shift the others into its position.
        ContractRegistryStore.SyncAttachments(contract, [b, c], now.AddDays(1));

        Assert.Equal(3, contract.Attachments.Count);
        Assert.Equal("b.pdf", archivedB.StoragePath);
        Assert.Null(archivedB.RemovedUpstreamAt);
        Assert.Equal(now.AddDays(1), contract.Attachments.Single(e => e.HashValue == "aa").RemovedUpstreamAt);
        Assert.Equal(2, contract.Attachments.Single(e => e.HashValue == "cc").AttachmentIndex);

        ContractRegistryStore.SyncAttachments(contract, [a, b, c], now.AddDays(2));

        Assert.Equal(3, contract.Attachments.Count);
        Assert.All(contract.Attachments, e => Assert.Null(e.RemovedUpstreamAt));
    }

    [Fact]
    public void AttachmentEmbeddingChunks_RequireMeaningfulTextAndSplitLongContent()
    {
        Assert.Empty(ContractMetadataParser.BuildAttachmentEmbeddingChunks("Smlouva", "scan.pdf", "Str. 1\n\n  12/34 -- 56 ##"));
        Assert.Empty(ContractMetadataParser.BuildAttachmentEmbeddingChunks("Smlouva", "scan.pdf", string.Join(' ', Enumerable.Repeat("1x2/3 4-5 x", 200))));

        string text = string.Join("\n\n", Enumerable.Range(0, 400).Select(i => $"Článek {i}: Prodávající se zavazuje dodat Policii České republiky služební vozidla."));
        List<string> chunks = ContractMetadataParser.BuildAttachmentEmbeddingChunks("Kupní smlouva", "smlouva.pdf", text, maxChunkTokens: 256, maxChunks: 5);

        Assert.Equal(5, chunks.Count);
        Assert.All(chunks, c => Assert.StartsWith("Attachment 'smlouva.pdf' of contract 'Kupní smlouva':\n", c, StringComparison.Ordinal));
        Assert.All(chunks, c => Assert.DoesNotContain("\n\n", c, StringComparison.Ordinal));
        Assert.StartsWith("Článek 0:", chunks[0].Split('\n')[1], StringComparison.Ordinal);
        Assert.Contains(chunks[1].Split('\n')[1][..40], chunks[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ParseDecimal_DropsAmountsOutsideStoredRange()
    {
        Assert.Equal(1234.57m, ContractMetadataParser.ParseDecimal("1 234,567"));
        Assert.Null(ContractMetadataParser.ParseDecimal("10000000000000000"));
    }

    [Fact]
    public void AttachmentRetryPolicy_BacksOffTransientFailuresAndEventuallyGivesUp()
    {
        const long MaxBytes = 1_000;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        (LocalAttachmentStatus status, int attempts, DateTimeOffset? next) = AttachmentRetryPolicy.Apply(LocalAttachmentStatus.Failed, 0, now);
        Assert.Equal(LocalAttachmentStatus.Failed, status);
        Assert.Equal(1, attempts);
        Assert.Equal(now.AddHours(1), next);
        Assert.False(AttachmentRetryPolicy.IsEligible(status, next, null, MaxBytes, force: false, now));
        Assert.True(AttachmentRetryPolicy.IsEligible(status, next, null, MaxBytes, force: false, now.AddHours(2)));

        for (int i = 1; i < 5; i++)
        {
            (status, attempts, next) = AttachmentRetryPolicy.Apply(LocalAttachmentStatus.Failed, attempts, now);
        }

        Assert.Equal(LocalAttachmentStatus.Failed, status);

        (status, attempts, next) = AttachmentRetryPolicy.Apply(LocalAttachmentStatus.Failed, attempts, now);
        Assert.Equal(LocalAttachmentStatus.FailedPermanently, status);
        Assert.Null(next);
        Assert.False(AttachmentRetryPolicy.IsEligible(status, next, null, MaxBytes, force: false, now.AddYears(1)));
        Assert.True(AttachmentRetryPolicy.IsEligible(status, next, null, MaxBytes, force: true, now));

        Assert.Equal((LocalAttachmentStatus.Downloaded, 0, (DateTimeOffset?)null), AttachmentRetryPolicy.Apply(LocalAttachmentStatus.Downloaded, attempts, now));
        Assert.False(AttachmentRetryPolicy.IsEligible(LocalAttachmentStatus.Downloaded, null, 100, MaxBytes, force: true, now));
    }

    [Fact]
    public void AttachmentRetryPolicy_RetriesTooLargeDownloadsOnceTheSizeCapAllows()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;

        Assert.False(AttachmentRetryPolicy.IsEligible(LocalAttachmentStatus.SkippedTooLarge, null, 2_000, 1_000, force: false, now));
        Assert.False(AttachmentRetryPolicy.IsEligible(LocalAttachmentStatus.SkippedTooLarge, null, null, 1_000, force: false, now));
        Assert.True(AttachmentRetryPolicy.IsEligible(LocalAttachmentStatus.SkippedTooLarge, null, 2_000, 5_000, force: false, now));
        Assert.True(AttachmentRetryPolicy.IsEligible(LocalAttachmentStatus.SkippedTooLarge, null, 2_000, 1_000, force: true, now));
    }

    [Fact]
    public async Task ExtractionPipeline_ExtractsOpenXmlAndDetectsScannedPdfEscalation()
    {
        // 1. Test real DOCX extraction via OpenXmlAndPlainTextExtractor
        string docxPath = Path.Combine(_tempDir, "smlouva.docx");

        using (ZipArchive zip = ZipFile.Open(docxPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = zip.CreateEntry("word/document.xml");
            await using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            await writer.WriteAsync("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>Kupní smlouva pro Policii České republiky v hodnotě 500 000 Kč.</w:t></w:r></w:p></w:body></w:document>");
        }

        var openXml = new OpenXmlAndPlainTextExtractor();
        var pipeline = new AttachmentTextExtractionPipeline([openXml]);

        AttachmentExtractionResult docxResult = await pipeline.ExtractBestAsync(docxPath, "smlouva.docx", CancellationToken.None);
        Assert.True(docxResult.Success);
        Assert.False(docxResult.NeedsOcrFallback);
        Assert.Contains("Policii České republiky", docxResult.Text, StringComparison.Ordinal);

        // 2. Test scanned/garbled PDF detection heuristic
        Assert.True(ExtractionQualityHeuristics.LooksLikeScannedOrGarbled("", 3));
        Assert.True(ExtractionQualityHeuristics.LooksLikeScannedOrGarbled("Page 1", 5));
        Assert.False(ExtractionQualityHeuristics.LooksLikeScannedOrGarbled("Kupní smlouva uzavřená mezi Policií České republiky a dodavatelem služebních vozidel.", 1));

        // 3. Test tiered escalation: fast extractor flags NeedsOcrFallback -> pipeline escalates to OCR extractor
        var stubFast = new StubExtractor("FastPDF", priority: 10, needsOcr: true, text: "1");
        var stubOcr = new StubExtractor("OcrFallback", priority: 30, needsOcr: false, text: "Plný text smlouvy z OCR");
        var tieredPipeline = new AttachmentTextExtractionPipeline([stubOcr, stubFast]);

        AttachmentExtractionResult best = await tieredPipeline.ExtractBestAsync(docxPath, "scan.pdf", CancellationToken.None);
        Assert.Equal("OcrFallback", best.ExtractorName);
        Assert.Equal("Plný text smlouvy z OCR", best.Text);

        IReadOnlyList<AttachmentExtractionResult> comparison = await tieredPipeline.CompareAllExtractorsAsync(docxPath, "scan.pdf", CancellationToken.None);
        Assert.Equal(2, comparison.Count);
        Assert.Equal("FastPDF", comparison[0].ExtractorName);
        Assert.Equal("OcrFallback", comparison[1].ExtractorName);
    }

    private sealed class StubExtractor(string name, int priority, bool needsOcr, string text) : IContractAttachmentTextExtractor
    {
        public string Name => name;
        public int Priority => priority;
        public bool IsAvailable => true;
        public string AvailabilityNote => "Stub";
        public bool SupportsExtension(string extension) => true;
        public Task<AttachmentExtractionResult> ExtractAsync(string filePath, string fileName, CancellationToken cancellationToken) =>
            Task.FromResult(new AttachmentExtractionResult { ExtractorName = name, Success = true, Text = text, PageCount = 1, NeedsOcrFallback = needsOcr });
    }
}
