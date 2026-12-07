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

        if (rule.PublisherNameContains.Any(keyword => TextNormalization.MatchesAllTerms(summary.Publisher, keyword)) ||
            rule.SubjectContains.Any(keyword => TextNormalization.MatchesAllTerms(summary.Subject, keyword)))
        {
            return true;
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

            // Party names are matched as one text, like the party-weighted part of the search vector the database filters on.
            string partyNames = string.Join(' ', parties.Select(p => p.Name));

            if (rule.PartyNameContains.Any(keyword => TextNormalization.MatchesAllTerms(partyNames, keyword)))
            {
                return true;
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
}
