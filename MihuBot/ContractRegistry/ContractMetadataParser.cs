using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using MihuBot.Helpers.AI;

#nullable enable

namespace MihuBot.ContractRegistry;

public static class ContractMetadataParser
{
    private static readonly JsonSerializerOptions s_indentedJsonOptions = new() { WriteIndented = true };

    public static ParsedContractRecord ParseXmlRecord(XElement element, int month)
    {
        XElement? identity = Child(element, "identifikator");
        string? contractId = ChildText(identity, "idSmlouvy");
        string? versionId = ChildText(identity, "idVerze");

        XElement? contract = Child(element, "smlouva");
        XElement? publisher = Child(contract, "subjekt");
        ContractParty? publisherDetail = publisher is not null ? ReadXmlParty(publisher) : null;
        string? publisherName = publisherDetail?.Name;
        string? publisherIco = publisherDetail?.Ico;
        string? publisherDataBox = publisherDetail?.DataBox;

        List<XElement> partyElements = contract is not null ? Children(contract, "smluvniStrana") : [];
        XElement? attachmentsRoot = Child(element, "prilohy");
        List<XElement> attachmentElements = attachmentsRoot is not null ? Children(attachmentsRoot, "priloha") : [];

        string? published = ChildText(element, "casZverejneni");
        string? signed = ChildText(contract, "datumUzavreni");
        bool? active = ParseBool(ChildText(element, "platnyZaznam"));
        string? subject = ChildText(contract, "predmet");
        string? reference = ChildText(contract, "cisloSmlouvy");
        string? approvedBy = ChildText(contract, "schvalil");
        string? note = ChildText(contract, "poznamka");
        string? department = ChildText(contract, "utvar");
        string? linkedContractId = TrimmedChildText(contract, "navazanyZaznam");
        string? priceNotStatedReason = TrimmedChildText(contract, "cenaNeuvedena");
        string? procurementNumber = TrimmedChildText(contract, "evidencniCisloZakazky");

        decimal? valueWithoutVat = ParseDecimal(ChildText(contract, "hodnotaBezDph"));
        decimal? valueWithVat = ParseDecimal(ChildText(contract, "hodnotaVcetneDph"));

        XElement? ciziMenaEl = Child(contract, "ciziMena");
        string? foreignCurrency = ChildText(ciziMenaEl, "mena")?.Trim() ?? (ciziMenaEl is not null && !ciziMenaEl.HasElements ? ciziMenaEl.Value.Trim() : null);
        decimal? foreignCurrencyValue = ParseDecimal(ChildText(ciziMenaEl, "hodnota")) ?? ParseDecimal(ChildText(contract, "hodnotaVcetneDphCiziMena"));

        var parties = new List<ContractParty>(partyElements.Count);
        var partyTokens = new List<string>();

        foreach (XElement partyEl in partyElements)
        {
            ContractParty party = ReadXmlParty(partyEl);
            parties.Add(party);
            AddIfPresent(partyTokens, party.Ico);
            AddIfPresent(partyTokens, party.DataBox);
        }

        var attachments = new List<ParsedAttachment>(attachmentElements.Count);
        var attachmentNames = new List<string>(attachmentElements.Count);

        for (int i = 0; i < attachmentElements.Count; i++)
        {
            XElement att = attachmentElements[i];
            string fileName = ChildText(att, "nazevSouboru") ?? $"attachment-{i + 1}";
            XElement? hashEl = Child(att, "hash");
            string? hashAlg = hashEl?.Attribute("algoritmus")?.Value;
            string? hashVal = hashEl?.Value?.Trim();
            string? upstreamUrl = ChildText(att, "odkaz");

            attachments.Add(new ParsedAttachment(fileName, hashAlg, hashVal, upstreamUrl));
            attachmentNames.Add(fileName);
        }

        string canonicalXml = element.ToString(SaveOptions.DisableFormatting);
        string contentHash = Convert.ToHexStringLower(SHA512.HashData(Encoding.UTF8.GetBytes(canonicalXml)));

        string effectiveVersionId = !string.IsNullOrWhiteSpace(versionId)
            ? versionId.Trim()
            : $"hash:{contentHash[..24]}";

        string searchText = BuildSearchText(
            partyTokens,
            [contractId, effectiveVersionId, publisherIco, reference, publisherDataBox, procurementNumber],
            attachmentNames,
            [approvedBy, note, department, priceNotStatedReason]);

        return new ParsedContractRecord
        {
            Month = month,
            ContractId = contractId?.Trim(),
            VersionId = effectiveVersionId,
            Published = published?.Trim(),
            Signed = signed?.Trim(),
            Active = active,
            Subject = subject,
            Publisher = publisherName,
            PublisherIco = publisherIco?.Trim(),
            PublisherDetail = publisherDetail,
            Reference = reference,
            ValueWithoutVatCzk = valueWithoutVat,
            ValueWithVatCzk = valueWithVat,
            ForeignCurrency = string.IsNullOrWhiteSpace(foreignCurrency) ? null : foreignCurrency,
            ForeignCurrencyValue = foreignCurrencyValue,
            ApprovedBy = approvedBy,
            Note = note,
            PriceNotStatedReason = priceNotStatedReason,
            ProcurementNumber = procurementNumber,
            LinkedContractId = linkedContractId,
            Parties = parties,
            Attachments = attachments,
            PublisherSearchText = TextNormalization.ToSearchText(publisherName),
            PartySearchText = BuildPartySearchText(parties),
            SubjectSearchText = TextNormalization.ToSearchText(subject),
            SearchText = searchText,
            ContentHash = contentHash,
        };
    }

    public static string SerializeStructuredJson(ContractSummary summary, ContractParty? publisher, IReadOnlyList<ContractParty> parties, string? approvedBy, string? note, string? priceNotStatedReason, string? procurementNumber, IReadOnlyList<ContractAttachmentInfo> attachments) =>
        JsonSerializer.Serialize(new
        {
            summary,
            publisher,
            parties,
            approvedBy,
            note,
            priceNotStatedReason,
            procurementNumber,
            attachments,
        }, s_indentedJsonOptions);

    public static string BuildEmbeddingText(ContractSummary summary, IReadOnlyList<ContractParty> parties, IReadOnlyList<string> attachmentFileNames, ContractEmbeddingDetails details)
    {
        var sb = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(summary.Subject))
        {
            sb.Append("Subject: ").AppendLine(summary.Subject.Trim());
        }

        if (!string.IsNullOrWhiteSpace(summary.LinkedContractId))
        {
            sb.Append("Follows up on contract ").Append(summary.LinkedContractId);

            if (!string.IsNullOrWhiteSpace(details.LinkedContractSubject))
            {
                sb.Append(": ").Append(details.LinkedContractSubject.Trim());
            }

            sb.AppendLine();
        }

        if (details.Publisher is { } publisher)
        {
            AppendParty(sb, "Publisher", publisher);
        }

        foreach (ContractParty party in parties)
        {
            AppendParty(sb, "Counterparty", party);
        }

        decimal? effectiveValue = summary.ValueWithVatCzk ?? summary.ValueWithoutVatCzk;

        if (effectiveValue.HasValue)
        {
            sb.Append("Value CZK: ").AppendLine(effectiveValue.Value.ToString("N2", CultureInfo.InvariantCulture));
        }
        else if (summary.ForeignCurrencyValue.HasValue && !string.IsNullOrWhiteSpace(summary.ForeignCurrency))
        {
            sb.Append("Value ").Append(summary.ForeignCurrency).Append(": ").AppendLine(summary.ForeignCurrencyValue.Value.ToString("N2", CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(details.PriceNotStatedReason))
        {
            sb.Append("Price not stated: ").AppendLine(details.PriceNotStatedReason.Trim());
        }

        if (!string.IsNullOrWhiteSpace(summary.Signed))
        {
            sb.Append("Signed: ").AppendLine(summary.Signed);
        }

        if (!string.IsNullOrWhiteSpace(summary.Published))
        {
            sb.Append("Published: ").AppendLine(summary.Published);
        }

        if (!string.IsNullOrWhiteSpace(summary.Reference))
        {
            sb.Append("Reference: ").AppendLine(summary.Reference);
        }

        if (!string.IsNullOrWhiteSpace(details.ProcurementNumber))
        {
            sb.Append("Procurement number: ").AppendLine(details.ProcurementNumber);
        }

        if (!string.IsNullOrWhiteSpace(details.ApprovedBy))
        {
            sb.Append("Approved by: ").AppendLine(details.ApprovedBy.Trim());
        }

        if (attachmentFileNames.Count > 0)
        {
            sb.Append("Attachments: ").AppendLine(string.Join(", ", attachmentFileNames));
        }

        if (!string.IsNullOrWhiteSpace(details.Note))
        {
            sb.Append("Note: ").AppendLine(details.Note.Trim());
        }

        string text = sb.ToString().Trim();
        // text-embedding-3-small has an 8,191-token context window; keep a small safety margin.
        const int MaxEmbeddingTokens = 8000;

        if (text.Length > MaxEmbeddingTokens)
        {
            int cutoff = VectorSearchHelper.EmbeddingTokenizer.GetIndexByTokenCount(text, MaxEmbeddingTokens, out _, out _);

            if (cutoff < text.Length)
            {
                text = text[..cutoff];
            }
        }

        return text;
    }

    private static void AppendParty(StringBuilder sb, string role, ContractParty party)
    {
        sb.Append(role).Append(": ").Append(party.Name?.Trim() ?? party.Ico ?? "Unknown");

        List<string> qualifiers = [];

        if (!string.IsNullOrWhiteSpace(party.Ico) && !string.IsNullOrWhiteSpace(party.Name))
        {
            qualifiers.Add($"ICO {party.Ico}");
        }

        if (!string.IsNullOrWhiteSpace(party.Type))
        {
            qualifiers.Add(GetPartyTypeName(party.Type));
        }

        if (ParseBool(party.IsPayer) == true)
        {
            qualifiers.Add("payer");
        }

        if (ParseBool(party.IsRecipient) == true)
        {
            qualifiers.Add("recipient");
        }

        if (qualifiers.Count > 0)
        {
            sb.Append(" (").AppendJoin(", ", qualifiers).Append(')');
        }

        if (!string.IsNullOrWhiteSpace(party.Department))
        {
            sb.Append("; Department: ").Append(party.Department.Trim());
        }

        if (!string.IsNullOrWhiteSpace(party.Address))
        {
            sb.Append("; Address: ").Append(party.Address.Trim());
        }

        sb.AppendLine();
    }

    public const int MinMeaningfulAttachmentLetters = 200;

    /// <summary>Describes an <c>identifikace</c> party type code; unknown codes are returned as-is.</summary>
    public static string GetPartyTypeName(string type) => type switch
    {
        "PO" => "Legal entity",
        "PFO" => "Sole trader",
        "OVM" => "Public authority",
        "FO" => "Individual",
        _ => type
    };

    /// <summary>
    /// Splits extracted attachment text into ~10% overlapping embedding chunks of up to <paramref name="maxChunkTokens"/> tokens,
    /// each prefixed with the file name and contract subject for context. Returns no chunks when the text doesn't carry a meaningful
    /// amount of information (too few letters, or mostly symbols/digits as produced by failed OCR).
    /// </summary>
    public static List<string> BuildAttachmentEmbeddingChunks(string? contractSubject, string fileName, string? extractedText, int maxChunkTokens = 1024, int maxChunks = 64)
    {
        if (string.IsNullOrWhiteSpace(extractedText))
        {
            return [];
        }

        string text = CollapseWhitespace(extractedText);
        int letters = 0;
        int nonSpace = 0;

        foreach (char c in text)
        {
            if (c != ' ')
            {
                nonSpace++;

                if (char.IsLetter(c))
                {
                    letters++;
                }
            }
        }

        if (letters < MinMeaningfulAttachmentLetters || letters * 2 < nonSpace)
        {
            return [];
        }

        string header = string.IsNullOrWhiteSpace(contractSubject)
            ? $"Attachment '{fileName}':\n"
            : $"Attachment '{fileName}' of contract '{contractSubject.Trim()}':\n";

        var chunks = new List<string>();
        int position = 0;

        while (position < text.Length && chunks.Count < maxChunks)
        {
            ReadOnlySpan<char> remaining = text.AsSpan(position);
            ReadOnlySpan<char> window = remaining[..Math.Min(remaining.Length, maxChunkTokens * 16)];
            int length = VectorSearchHelper.EmbeddingTokenizer.GetIndexByTokenCount(window, maxChunkTokens, out _, out _);

            if (length <= 0)
            {
                break;
            }

            // Prefer ending a chunk on a word boundary when more text follows.
            if (length < remaining.Length)
            {
                int lastSpace = remaining[..length].LastIndexOf(' ');

                if (lastSpace > length / 2)
                {
                    length = lastSpace;
                }
            }

            ReadOnlySpan<char> chunk = remaining[..length].Trim();

            if (!chunk.IsEmpty)
            {
                chunks.Add(string.Concat(header, chunk));
            }

            if (length >= remaining.Length)
            {
                break;
            }

            // Start the next chunk ~10% before this one ended (on a word boundary) so text split across a boundary stays intact.
            int overlapStart = length - (length / 10);
            int nextSpace = remaining[overlapStart..length].IndexOf(' ');

            position += nextSpace > 0 ? overlapStart + nextSpace : length;
        }

        return chunks;
    }

    private static string CollapseWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool pendingSpace = false;

        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || c == '\0')
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static ContractParty ReadXmlParty(XElement element) => new()
    {
        Name = ChildText(element, "nazev"),
        Ico = ChildText(element, "ico")?.Trim(),
        DataBox = ChildText(element, "datovaSchranka")?.Trim(),
        Address = ChildText(element, "adresa"),
        Department = ChildText(element, "utvar"),
        IsRecipient = ChildText(element, "prijemce"),
        IsPayer = ChildText(element, "platce"),
        Type = TrimmedChildText(element, "identifikace"),
    };

    public static string BuildPartySearchText(IEnumerable<ContractParty> parties) => TextNormalization.ToSearchText(string.Join(' ', parties.Select(p => p.Name)));

    /// <summary>Builds the normalized text of the searchable fields without their own weight in the search vector (publisher, party names and subject have their own).</summary>
    public static string BuildSearchText(IEnumerable<string> partyTokens, IEnumerable<string?> identifiers, IEnumerable<string> attachmentNames, IEnumerable<string?> notes)
    {
        var parts = new List<string>();

        foreach (string token in partyTokens)
        {
            AddIfPresent(parts, token);
        }

        foreach (string? id in identifiers)
        {
            AddIfPresent(parts, id);
        }

        foreach (string name in attachmentNames)
        {
            AddIfPresent(parts, name);
        }

        foreach (string? note in notes)
        {
            AddIfPresent(parts, note);
        }

        return TextNormalization.ToSearchText(string.Join(' ', parts));
    }

    private static XElement? Child(XElement? element, string localName) =>
        element?.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, localName, StringComparison.Ordinal));

    private static List<XElement> Children(XElement element, string localName) =>
        [.. element.Elements().Where(e => string.Equals(e.Name.LocalName, localName, StringComparison.Ordinal))];

    private static string? ChildText(XElement? element, string localName) => Child(element, localName)?.Value;

    private static string? TrimmedChildText(XElement? element, string localName) =>
        ChildText(element, localName)?.Trim() is { Length: > 0 } text ? text : null;

    private static bool? ParseBool(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        ReadOnlySpan<char> trimmed = value.AsSpan().Trim();

        if (trimmed is "1" || trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (trimmed is "0" || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return null;
    }

    // Matches the NUMERIC(18,2) columns; a single implausible upstream value must not fail the whole month import.
    private const decimal MaxStoredAmount = 9_999_999_999_999_999.99m;

    public static decimal? ParseDecimal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string cleaned = value.Trim().Replace(" ", "", StringComparison.Ordinal).Replace(',', '.');

        if (decimal.TryParse(cleaned, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out decimal parsed) &&
            Math.Abs(parsed) <= MaxStoredAmount)
        {
            return Math.Round(parsed, 2, MidpointRounding.AwayFromZero);
        }

        return null;
    }

    private static void AddIfPresent(List<string> list, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            list.Add(value.Trim());
        }
    }
}
