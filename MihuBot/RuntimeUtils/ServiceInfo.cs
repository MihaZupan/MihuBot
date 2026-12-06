using System.Collections.Concurrent;

namespace MihuBot.RuntimeUtils;

public static class ServiceInfo
{
    public static TimeSpan LastGitHubNCLMentionsQueryTime;
    public static TimeSpan LastGitHubCommentMentionsQueryTime;

    /// <summary>Last durations of dynamically-named queries (e.g. per retention rule), shown on the admin page.</summary>
    public static readonly ConcurrentDictionary<string, TimeSpan> LastQueryTimes = new();
}
