using System.Globalization;

#nullable enable

namespace MihuBot.ContractRegistry;

public static class RetentionRuleMatcher
{
    public static bool Matches(RetentionRule rule, ContractSummary summary, IReadOnlyList<ContractParty>? parties = null)
    {
        if (!rule.HasAnyCriteria)
        {
            return false;
        }

        if (rule.MinValueCzk.HasValue)
        {
            decimal? effectiveValue = summary.ValueWithVatCzk ?? summary.ValueWithoutVatCzk;

            if (!effectiveValue.HasValue || effectiveValue.Value < rule.MinValueCzk.Value)
            {
                return false;
            }
        }

        if (rule.PublishedAfter.HasValue)
        {
            if (string.IsNullOrWhiteSpace(summary.Published) ||
                summary.Published.Length < 10 ||
                !DateOnly.TryParseExact(summary.Published.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly pubDate) ||
                pubDate < rule.PublishedAfter.Value)
            {
                return false;
            }
        }

        bool hasEntityOrTextCriteria =
            rule.PublisherIcos.Length > 0 ||
            rule.PartyIcos.Length > 0 ||
            rule.PublisherNameContains.Length > 0 ||
            rule.PartyNameContains.Length > 0 ||
            rule.SubjectContains.Length > 0;

        if (!hasEntityOrTextCriteria)
        {
            return true;
        }

        if (rule.PublisherIcos.Length > 0 && !string.IsNullOrWhiteSpace(summary.PublisherIco))
        {
            string pubIco = summary.PublisherIco.Trim();

            foreach (string ruleIco in rule.PublisherIcos)
            {
                if (string.Equals(pubIco, ruleIco.Trim(), StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        if (rule.PublisherNameContains.Length > 0 && !string.IsNullOrWhiteSpace(summary.Publisher))
        {
            string foldedPublisher = TextNormalization.FoldDiacritics(summary.Publisher);

            foreach (string keyword in rule.PublisherNameContains)
            {
                string foldedKeyword = TextNormalization.FoldDiacritics(keyword);

                if (foldedKeyword.Length > 0 && foldedPublisher.Contains(foldedKeyword, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        if (rule.SubjectContains.Length > 0 && !string.IsNullOrWhiteSpace(summary.Subject))
        {
            string foldedSubject = TextNormalization.FoldDiacritics(summary.Subject);

            foreach (string keyword in rule.SubjectContains)
            {
                string foldedKeyword = TextNormalization.FoldDiacritics(keyword);

                if (foldedKeyword.Length > 0 && foldedSubject.Contains(foldedKeyword, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        if (parties is { Count: > 0 })
        {
            if (rule.PartyIcos.Length > 0)
            {
                foreach (ContractParty party in parties)
                {
                    if (string.IsNullOrWhiteSpace(party.Ico))
                    {
                        continue;
                    }

                    string partyIco = party.Ico.Trim();

                    foreach (string ruleIco in rule.PartyIcos)
                    {
                        if (string.Equals(partyIco, ruleIco.Trim(), StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }
                }
            }

            if (rule.PartyNameContains.Length > 0)
            {
                foreach (ContractParty party in parties)
                {
                    if (string.IsNullOrWhiteSpace(party.Name))
                    {
                        continue;
                    }

                    string foldedParty = TextNormalization.FoldDiacritics(party.Name);

                    foreach (string keyword in rule.PartyNameContains)
                    {
                        string foldedKeyword = TextNormalization.FoldDiacritics(keyword);

                        if (foldedKeyword.Length > 0 && foldedParty.Contains(foldedKeyword, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    public static string[] GetMatchingRuleNames(IReadOnlyList<RetentionRule> rules, ContractSummary summary, IReadOnlyList<ContractParty>? parties = null)
    {
        if (rules.Count == 0)
        {
            return [];
        }

        List<string>? matched = null;

        foreach (RetentionRule rule in rules)
        {
            if (!rule.Enabled)
            {
                continue;
            }

            if (Matches(rule, summary, parties))
            {
                matched ??= [];
                matched.Add(rule.Name);
            }
        }

        return matched is null ? [] : [.. matched];
    }

    public static IReadOnlyList<RetentionRule> GetBuiltInPresets() =>
    [
        new RetentionRule
        {
            Id = "preset-police",
            Name = "Policie ČR",
            Enabled = true,
            PublisherIcos = ["00007064", "75151472", "75151481", "75151499", "75151502", "75151511", "75151529", "75151537", "75151545", "75151553", "75151561", "75151570", "75151588", "72050501", "72052148"],
            PublisherNameContains = ["policie ceske republiky", "krajske reditelstvi policie"],
            DownloadAttachments = true,
            SyncEmbeddings = true,
            MaxAttachmentSizeBytes = 50 * 1024 * 1024,
        },
        new RetentionRule
        {
            Id = "preset-prosecutors",
            Name = "Státní zastupitelství",
            Enabled = true,
            PublisherNameContains = ["statni zastupitelstvi"],
            DownloadAttachments = true,
            SyncEmbeddings = true,
            MaxAttachmentSizeBytes = 50 * 1024 * 1024,
        },
        new RetentionRule
        {
            Id = "preset-prisons",
            Name = "Vězeňská služba ČR",
            Enabled = true,
            PublisherIcos = ["00212423"],
            PublisherNameContains = ["vezenska sluzba"],
            DownloadAttachments = true,
            SyncEmbeddings = true,
            MaxAttachmentSizeBytes = 50 * 1024 * 1024,
        },
        new RetentionRule
        {
            Id = "preset-gibs",
            Name = "GIBS",
            Enabled = true,
            PublisherIcos = ["75155117"],
            PublisherNameContains = ["generalni inspekce bezpecnostnich sboru"],
            DownloadAttachments = true,
            SyncEmbeddings = true,
            MaxAttachmentSizeBytes = 50 * 1024 * 1024,
        },
        new RetentionRule
        {
            Id = "preset-justice",
            Name = "Ministerstvo spravedlnosti & Soudy",
            Enabled = true,
            PublisherIcos = ["00025429"],
            PublisherNameContains = ["ministerstvo spravedlnosti", "nejvyssi soud", "vrchni soud", "krajsky soud", "okresni soud"],
            DownloadAttachments = true,
            SyncEmbeddings = true,
            MaxAttachmentSizeBytes = 50 * 1024 * 1024,
        },
    ];
}
