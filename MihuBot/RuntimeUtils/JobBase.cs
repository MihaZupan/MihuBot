using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Azure;
using Azure.Core;
using Azure.ResourceManager;
using Azure.ResourceManager.Network;
using Azure.ResourceManager.Resources;
using Azure.ResourceManager.Resources.Deployments;
using Azure.ResourceManager.Resources.Deployments.Models;
using Azure.Storage.Sas;
using Microsoft.DotNet.Helix.Client;
using Microsoft.DotNet.Helix.Client.Models;
using MihuBot.Configuration;
using MihuBot.DB.GitHub;
using MihuBot.Helpers.Cloud;
using Octokit;
using static MihuBot.Helpers.Cloud.HetznerClient;

namespace MihuBot.RuntimeUtils;

public abstract class JobBase
{
    // Accessing the StorageClient ensures the underlying container has been created.
    private string ArtifactsContainer => Parent.ArtifactsStorage.ContainerName;
    private string LogsContainer => Parent.LogsStorage.ContainerName;

    protected TimeSpan MaxJobDuration { get; set; } = TimeSpan.FromHours(5);

    public const string IssueRepositoryOwner = "MihuBot";
    public const string IssueRepositoryName = "runtime-utils";
    protected const int CommentLengthLimit = 65_000;

    private readonly int IdleTimeoutMs;

    public readonly DateTime StartTime = DateTime.UtcNow;
    protected readonly RuntimeUtilsService Parent;
    private readonly RollingLog _logs = new(100_000);
    private long _artifactsCount;
    private long _totalArtifactsSize;
    private string _logsArtifactPath;
    protected readonly CancellationTokenSource _idleTimeoutCts = new();
    protected readonly List<(string FileName, string Url, long Size)> Artifacts = new();

    protected TaskCompletionSource JobCompletionTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CommentInfo GitHubComment { get; }
    public string GithubCommenterLogin { get; }
    public string PatchContent { get; private set; }

    protected virtual string RepoOwner => GitHubComment?.RepoOwner() ?? "dotnet";
    protected virtual string RepoName => GitHubComment?.RepoName() ?? "runtime";

    /// <summary>
    /// Configuration the job can't run without. Checked before any resources are provisioned.
    /// </summary>
    protected virtual OptionalFeature[] RequiredFeatures => [];

    protected Logger Logger => Parent.Logger;
    public GitHubClient Github => Parent.Github;
    protected HttpClient Http => Parent.Http;
    protected IConfigurationService ConfigurationService => Parent.ConfigurationService;
    protected HetznerClient Hetzner => Parent.Hetzner;

    public Stopwatch Stopwatch { get; private set; } = Stopwatch.StartNew();
    public bool Completed => !Stopwatch.IsRunning;

    protected bool SuppressTrackingIssue { get; set; }
    public Issue TrackingIssue { get; private set; }
    public PullRequest PullRequest { get; private set; }

    private string _jobTitle;
    public string JobTitle
    {
        get
        {
            return _jobTitle ??= Create();

            string Create()
            {
                string title =
                    PullRequest is not null ? $"[{PullRequest.User.Login}] {PullRequest.Title}" :
                    Metadata.TryGetValue("PrRepo", out string prRepo) ? $"{prRepo}/{Metadata["PrBranch"]}" :
                    GitHubComment is not null ? $"For {GithubCommenterLogin} in {RepoOwner}/{RepoName}#{GitHubComment.Issue.Number}" :
                    GithubCommenterLogin is not null ? $"For {GithubCommenterLogin}" :
                    $"{StartTime.ToISODateTime()}";

                return $"[{JobTitlePrefix}] {title}";
            }
        }
    }

    private string JobType => GetType().Name;

    public abstract string JobTitlePrefix { get; }

    public string TestedPROrBranchLink { get; set; }
    public string JobId { get; } = Guid.NewGuid().ToString("N");
    public string ExternalId { get; } = Snowflake.NextString();

    private string _firstErrorMessage;
    protected string FirstErrorMessage => _firstErrorMessage;
    public string ErrorMessage => _firstErrorMessage;
    protected virtual bool PostErrorAsGitHubComment => false;

    // An error the runner asked us to surface to the user even though the job as a whole succeeded.
    public const string UserVisibleErrorArtifactFileName = "UserVisibleError.json";
    private sealed record UserVisibleError(string Summary, string Details, bool PostComment);
    private UserVisibleError _userVisibleError;

    private bool _manuallyCancelled;
    public bool WasCancelled => _manuallyCancelled;
    private readonly bool _forceHelix;

    public Dictionary<string, string> Metadata { get; } = new(StringComparer.OrdinalIgnoreCase);

    public DateTime? InitialRemoteRunnerContact { get; set; }
    public SystemHardwareInfo LastSystemInfo { get; set; }
    public string LastProgressSummary { get; set; }

    public bool ShouldDeleteVM { get; set; }
    public string RemoteLoginCredentials { get; protected set; }

    public string CustomArguments
    {
        get => Metadata["CustomArguments"];
        set => Metadata["CustomArguments"] = value;
    }

    public string LogsUrl => $"{Constants.PublicBaseUrl}/api/RuntimeUtils/Jobs/Progress?jobId={ExternalId}";
    public string ProgressUrl => $"{LogsUrl}&live=true";
    public string ProgressDashboardUrl => $"{Constants.PublicBaseUrl}/runtime-utils/{ExternalId}";
    public string DiffExamplesUrl => $"{ProgressDashboardUrl}/diffs";
    public bool HasDiffExamples => DiffExamplesReport.HasReport(GetArtifactsSnapshot());

    public int TotalProgressSiteViews;
    public int CurrentProgressSiteViews;

    public JobBase(RuntimeUtilsService parent, string githubCommenterLogin, string arguments, CommentInfo comment = null)
    {
        Parent = parent;
        GitHubComment = comment;
        GithubCommenterLogin = githubCommenterLogin ?? comment?.User?.Login;

        IdleTimeoutMs = Parent.ConfigurationService.GetOrDefault(null, $"{nameof(RuntimeUtilsService)}.{nameof(IdleTimeoutMs)}", 6 * 60 * 1000);

        Metadata.Add("JobId", JobId);
        Metadata.Add("ExternalId", ExternalId);
        Metadata.Add("JobType", JobType);
        Metadata.Add("JobStartTime", StartTime.Ticks.ToString());

        arguments ??= string.Empty;
        arguments = arguments.SplitLines()[0].Trim();
        Metadata.Add("CustomArguments", arguments);

        Uri sasUri = new Uri(Parent.RunnerPersistentStorage.GetContainerUrl(MaxJobDuration, writeAccess: false));
        Metadata.Add("PersistentStateSasUri", sasUri.AbsoluteUri);

        // Writable storage for build caches shared between runners (see the runner's BuildCache helper).
        if (Parent.RunnerCacheBlobContainerClient is { } runnerCacheContainer)
        {
            Uri runnerCacheSasUri = runnerCacheContainer.GenerateSasUri(
                BlobContainerSasPermissions.Read | BlobContainerSasPermissions.Write | BlobContainerSasPermissions.Create,
                DateTimeOffset.UtcNow.Add(MaxJobDuration));

            Metadata.Add("RunnerCacheSasUri", runnerCacheSasUri.AbsoluteUri);
        }

        ShouldDeleteVM = GetConfigFlag("ShouldDeleteVM", true);
        SuppressTrackingIssue = IsFromAdmin && CustomArguments.Contains("-noTrackingIssue", StringComparison.OrdinalIgnoreCase);

        TestedPROrBranchLink = comment?.HtmlUrl;

        Logger.DebugLog($"Starting {JobType}: {ProgressDashboardUrl}");
    }

    public JobBase(RuntimeUtilsService parent, BranchReference branch, string githubCommenterLogin, string arguments)
        : this(parent, githubCommenterLogin, arguments)
    {
        InitMetadata("dotnet/runtime", "main", branch.Repository, branch.Branch.Name);

        TestedPROrBranchLink = $"https://github.com/{branch.Repository}/tree/{branch.Branch.Name}";
    }

    public JobBase(RuntimeUtilsService parent, string baseRepository, string baseBranch, string baseCommit, string patchContent, string testedLink, string githubCommenterLogin, string arguments, bool forceHelix)
        : this(parent, githubCommenterLogin, arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseRepository);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);
        ArgumentException.ThrowIfNullOrWhiteSpace(patchContent);

        InitMetadata(baseRepository, baseBranch, baseRepository, baseBranch);
        Metadata.Add("HasPatch", bool.TrueString);
        if (baseCommit is not null)
        {
            Metadata.Add("BaseCommit", baseCommit);
        }

        PatchContent = patchContent;
        _forceHelix = forceHelix;
        SuppressTrackingIssue = githubCommenterLogin is null;

        TestedPROrBranchLink = testedLink ?? $"https://github.com/{baseRepository}/tree/{baseBranch}";
    }

    public JobBase(RuntimeUtilsService parent, PullRequest pullRequest, string githubCommenterLogin, string arguments, CommentInfo comment)
        : this(parent, githubCommenterLogin, arguments, comment)
    {
        PullRequest = pullRequest;

        InitMetadata(
            PullRequest.Base.Repository.FullName, PullRequest.Base.Ref,
            PullRequest.Head.Repository.FullName, PullRequest.Head.Ref);

        TestedPROrBranchLink = PullRequest.HtmlUrl;
    }

    private void InitMetadata(string baseRepo, string baseBranch, string prRepo, string prBranch)
    {
        Metadata.Add("BaseRepo", baseRepo);
        Metadata.Add("BaseBranch", baseBranch);
        Metadata.Add("PrRepo", prRepo);
        Metadata.Add("PrBranch", prBranch);
    }

    protected bool ShouldLinkToPROrBranch =>
        GetConfigFlag("LinkToPR", true) &&
        !CustomArguments.Contains("-NoPRLink", StringComparison.OrdinalIgnoreCase);

    public bool UseArm => CustomArguments.Contains("-arm", StringComparison.OrdinalIgnoreCase);
    protected string Architecture => UseArm ? "ARM64" : "X64";
    protected bool Fast => CustomArguments.Contains("-fast", StringComparison.OrdinalIgnoreCase);
    protected virtual bool UseWindows => CustomArguments.Contains("-win", StringComparison.OrdinalIgnoreCase);
    protected bool UseHetzner => CustomArguments.Contains("-hetzner", StringComparison.OrdinalIgnoreCase);
    protected virtual bool UseHelix => _forceHelix || CustomArguments.Contains("-helix", StringComparison.OrdinalIgnoreCase);
    protected virtual bool RunUsingGitHubActions => false;
    protected virtual bool RunUsingAzurePipelines => false;

    public bool IsFromAdmin => Parent.CheckGitHubAdminPermissions(GithubCommenterLogin);

    public virtual RunnerCapabilities GetRequiredRunnerCapabilities()
    {
        string jobType = GetType().Name;
        string os = UseWindows ? "windows" : "linux";
        string arch = UseArm ? "arm64" : "x64";
        Metadata.TryGetValue("BaseRepo", out string baseRepo);
        Metadata.TryGetValue("BaseBranch", out string baseBranch);
        return new RunnerCapabilities(jobType, os, arch, baseRepo ?? "", baseBranch ?? "");
    }

    protected bool ShouldMentionJobInitiator { get; set; }

    /// <summary>
    /// The container Linux Helix work items run in. Overridable with '-docker &lt;image&gt;'.
    /// </summary>
    private string GetHelixDockerImage(string queueId)
    {
        if (IsFromAdmin && TryGetArgument("docker", out string image))
        {
            return image;
        }

        // The queue may not be the one we asked for, so go by what it says rather than by UseArm.
        bool arm = queueId.Contains("arm", StringComparison.OrdinalIgnoreCase);
        string architecture = arm ? "arm64" : "amd64";

        // It has to be one of the '-helix-' images. Those carry the helix-scripts Python package and a
        // 'helixbot' user (uid 1000) that Helix runs the container as, and they chmod 755 '/root' so that
        // the work item scripts Helix mounts under it are readable. A plain build image fails immediately
        // with "cannot open /root/commands/helix_docker_work.sh: Permission denied".
        // Note that these images tag arm64 as 'arm64v8'.
        string imageArchitecture = arm ? "arm64v8" : "amd64";

        return GetConfigFlag($"HelixDockerImage{architecture}", $"mcr.microsoft.com/dotnet-buildtools/prereqs:ubuntu-24.04-helix-{imageArchitecture}");
    }

    protected bool GetConfigFlag(string name, bool @default)
    {
        if (ConfigurationService.TryGet(null, $"RuntimeUtils.{name}", out string flagStr) &&
            bool.TryParse(flagStr, out bool flag))
        {
            return flag;
        }

        return @default;
    }

    protected string GetConfigFlag(string name, string @default)
    {
        if (ConfigurationService.TryGet(null, $"RuntimeUtils.{name}", out string flag))
        {
            return flag;
        }

        return @default;
    }

    protected bool TryGetArgument(string argument, [NotNullWhen(true)] out string value) =>
        StringHelpers.TryGetArgument(CustomArguments, argument, out value);

    public async Task RunJobAsync()
    {
        try
        {
            Log("Starting ...");

            if (!ProgramState.AzureEnabled)
            {
                throw new InvalidOperationException("No Azure support. Aborting ...");
            }

            if (Parent.GetMissingFeature(RequiredFeatures) is { } missingFeature)
            {
                throw new InvalidOperationException($"Missing configuration for '{missingFeature.Description}' ({string.Join(", ", missingFeature.Keys)}). Aborting ...");
            }

            if (CustomArguments.Contains("-noTimeLimit", StringComparison.OrdinalIgnoreCase))
            {
                MaxJobDuration = IsFromAdmin ? TimeSpan.FromDays(7) : MaxJobDuration * 2;
            }

            ShouldMentionJobInitiator = GetConfigFlag("ShouldMentionJobInitiator", true);

            Exception initializationException = null;

            try
            {
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                await ParsePRListAsync(CustomArguments, "dependsOn", timeoutCts.Token);
                await ParsePRListAsync(CustomArguments, "combineWith", timeoutCts.Token);

                await InitializeAsync(timeoutCts.Token);

                Metadata.Add("JobMaxEndTime", (StartTime + MaxJobDuration).Ticks.ToString());
            }
            catch (Exception ex)
            {
                initializationException = ex;
            }

            bool startGithubActions = RunUsingGitHubActions && initializationException is null;

            if (SuppressTrackingIssue)
            {
                if (startGithubActions)
                {
                    await Logger.DebugAsync($"Can't use GH Actions when tracking issue is suppressed: <{ProgressDashboardUrl}>");
                }
            }
            else
            {
                string customArguments = !string.IsNullOrWhiteSpace(CustomArguments)
                    ? $"Using arguments: ````{CustomArguments}````"
                    : string.Empty;

                TrackingIssue = await Github.Issue.Create(
                    IssueRepositoryOwner,
                    IssueRepositoryName,
                    new NewIssue(JobTitle.TruncateWithDotDotDot(80))
                    {
                        Body =
                            $"""
                            Job is in progress - see {ProgressDashboardUrl}
                            {(ShouldLinkToPROrBranch ? TestedPROrBranchLink : "")}
                            {customArguments}

                            {(startGithubActions ? $"<!-- RUN_AS_GITHUB_ACTION_{ExternalId} -->" : "")}
                            """
                    });
            }

            using var jobTimeoutCts = new CancellationTokenSource(MaxJobDuration);
            var jobTimeout = jobTimeoutCts.Token;

            using var idleCtsReg = _idleTimeoutCts.Token.Register(() =>
            {
                if (FirstErrorMessage is null)
                {
                    _firstErrorMessage = "Job idle timeout exceeded, terminating ...";
                    Log(FirstErrorMessage);
                }

                jobTimeoutCts.Cancel();
            });

            using var jobTimeoutReg = jobTimeout.Register(() =>
            {
                if (FirstErrorMessage is null)
                {
                    _firstErrorMessage = "Job duration exceeded, terminating ...";
                    Log(FirstErrorMessage);
                }

                JobCompletionTcs.TrySetCanceled();
            });

            Log($"Using custom arguments: '{CustomArguments}'");

            if (initializationException is not null)
            {
                throw initializationException;
            }

            if (RunUsingGitHubActions)
            {
                Log("Starting runner on GitHub actions ...");
            }

            if (RunUsingAzurePipelines)
            {
                await AzurePipelinesHelper.TriggerWebhookAsync(Logger, Http, "MihuBot", "MihuBot",
                    Parent.Configuration["RuntimeUtils:AzurePipelinesWebhookSecret"], $"{{\"job_id\":\"{ExternalId}\"}}");

                Log("Starting runner on Azure Pipelines ...");
                _idleTimeoutCts.CancelAfter(IdleTimeoutMs * 4);
            }

            await RunJobAsyncCore(jobTimeout);

            LastSystemInfo = null;

            await SaveLogsArtifactAsync();
        }
        catch (Exception ex)
        {
            LastSystemInfo = null;
            _firstErrorMessage ??= ex.Message;

            Log($"Uncaught exception: {ex}");

            try
            {
                await SaveLogsArtifactAsync();
            }
            catch { }

            if (!_manuallyCancelled)
            {
                await Logger.DebugAsync(ex.ToString());
            }

            await UpdateIssueBodyAsync(
                $"""
                Something went wrong with the [Job]({ProgressDashboardUrl}) after {GetElapsedTime()} :man_shrugging:

                ```
                {_firstErrorMessage ?? ex.ToString()}
                ```
                """);
        }
        finally
        {
            Stopwatch.Stop();

            NotifyJobCompletion();

            await Parent.SaveCompletedJobRecordAsync(new CompletedJobRecord
            {
                ExternalId = ExternalId,
                Title = JobTitle,
                StartedAt = StartTime,
                Duration = Stopwatch.Elapsed,
                TestedPROrBranchLink = TestedPROrBranchLink,
                TrackingIssueUrl = TrackingIssue?.HtmlUrl,
                Metadata = Metadata,
                Artifacts = GetArtifactsSnapshot(),
                LogsArtifactUrl = _logsArtifactPath is null ? null : Parent.LogsStorage.GetFileUrl(_logsArtifactPath, TimeSpan.MaxValue, writeAccess: false),
                ErrorMessage = ErrorMessage,
                WasCancelled = WasCancelled,
            });

            if (ShouldMentionJobInitiator && GithubCommenterLogin is not null && TrackingIssue is not null)
            {
                try
                {
                    await Github.Issue.Comment.Create(IssueRepositoryOwner, IssueRepositoryName, TrackingIssue.Number, $"@{GithubCommenterLogin}");
                }
                catch (Exception ex)
                {
                    Logger.DebugLog($"Failed to mention job initiator ({GithubCommenterLogin}): {ex}");
                }
            }
        }
    }

    protected virtual async Task SaveLogsArtifactAsync()
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(_logs.ToString()));

        try
        {
            string path = $"{ExternalId}.txt";
            await Parent.Storage.UploadAsync(LogsContainer, path, stream, CancellationToken.None);
            _logsArtifactPath = path;
        }
        catch (Exception ex)
        {
            await Logger.DebugAsync(ex.ToString());
        }

        stream.Position = 0;
        await ArtifactReceivedAsync("logs.txt", stream, CancellationToken.None);
    }

    protected virtual Task InitializeAsync(CancellationToken jobTimeout) => Task.CompletedTask;

    protected abstract Task RunJobAsyncCore(CancellationToken jobTimeout);

    private async Task ParsePRListAsync(string arguments, string argumentName, CancellationToken cancellationToken)
    {
        string argument = $"-{argumentName} ";

        int offset = arguments.IndexOf(argument, StringComparison.OrdinalIgnoreCase);
        if (offset < 0) return;

        arguments = arguments.Substring(offset + argument.Length);

        int length = arguments.IndexOf(' ');
        if (length >= 0)
        {
            arguments = arguments.Substring(0, length);
        }

        List<(string Repo, string Branch)> branches = [];

        foreach (string arg in arguments.ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(arg => arg.Trim('#', '<', '>')))
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(branches.Count, 100);

            cancellationToken.ThrowIfCancellationRequested();

            if (GitHubHelper.TryParseIssueOrPRNumber(arg, out int prNumber) && prNumber is > 0 and < 1_000_000_000)
            {
                try
                {
                    PullRequest prInfo = await Github.PullRequest.Get(RepoOwner, RepoName, prNumber);
                    string repo = prInfo.Head.Repository.FullName;
                    string branch = prInfo.Head.Ref;

                    Log($"PR {prNumber}: {repo}/{branch}");
                    branches.Add((repo, branch));
                }
                catch
                {
                    Log($"Failed to get PR info for {prNumber}");
                    throw;
                }
            }

            if (await GitHubHelper.TryParseGithubRepoAndBranch(Github, arg) is { } repoBranch)
            {
                Log($"Branch: {repoBranch.Repository}/{repoBranch.Branch.Name}");
                branches.Add((repoBranch.Repository, repoBranch.Branch.Name));
            }
        }

        string prInfoStr = string.Join(',', branches.Select(pr => $"{pr.Repo};{pr.Branch}"));
        Log($"Adding {argumentName}: {prInfoStr}");
        Metadata.Add(argumentName, prInfoStr);
    }

    public string GetElapsedTime(bool includeSeconds = true) => Stopwatch.Elapsed.ToElapsedTime(includeSeconds);

    private async Task UpdateIssueBodyAsync(string newBody)
    {
        if (TrackingIssue is null)
        {
            Log($"No tracking issue. New body:\n{newBody}");
            return;
        }

        IssueUpdate update = TrackingIssue.ToUpdate();
        update.Body = newBody;
        await Github.Issue.Update(IssueRepositoryOwner, IssueRepositoryName, TrackingIssue.Number, update);
    }

    protected async Task SetFinalTrackingIssueBodyAsync(string customInfo = "")
    {
        string error = FirstErrorMessage is { } message
            ? $"\n```\n{message}\n```\n"
            : string.Empty;

        string userVisibleError = string.Empty;
        if (_userVisibleError is { } uve && uve.Summary.Length > 0)
        {
            userVisibleError = $"\n{FormatWarningAlert(uve.Summary)}\n";

            if (!string.IsNullOrEmpty(uve.Details))
            {
                userVisibleError += $"\n{uve.Details}\n";
            }
        }

        string runnerDelay = InitialRemoteRunnerContact.HasValue
            ? $" (remote runner delay: {(InitialRemoteRunnerContact.Value - StartTime).ToElapsedTime(true)})"
            : string.Empty;

        string customArguments = !string.IsNullOrWhiteSpace(CustomArguments)
            ? $"Using arguments: ````{CustomArguments}````"
            : string.Empty;

        string mainCommitLink = TryFindLogLine(l => l.Contains("main commit: ", StringComparison.Ordinal)) is { } mainCommit
            ? $"Main commit: https://github.com/{Metadata["BaseRepo"]}/commit/{mainCommit.Split(' ')[^1]}"
            : string.Empty;

        string prCommitLink = TryFindLogLine(l => l.Contains("pr commit: ", StringComparison.Ordinal)) is { } prCommit
            ? $"PR commit: https://github.com/{Metadata["PrRepo"]}/commit/{prCommit.Split(' ')[^1]}"
            : string.Empty;

        await UpdateIssueBodyAsync(
            $$"""
            [Job]({{ProgressDashboardUrl}}) completed in {{GetElapsedTime()}}{{runnerDelay}}.
            {{(ShouldLinkToPROrBranch ? TestedPROrBranchLink : "")}}
            {{customArguments}}
            {{mainCommitLink}}
            {{prCommitLink}}
            {{error}}
            {{userVisibleError}}

            {{customInfo}}

            {{(HasDiffExamples && !customInfo.Contains(DiffExamplesUrl, StringComparison.Ordinal) ? $"[Browse diff examples]({DiffExamplesUrl})" : "")}}

            {{GetArtifactList()}}
            """);

        if (_userVisibleError is { PostComment: true, Summary.Length: > 0 } &&
            PullRequest is not null &&
            ShouldLinkToPROrBranch)
        {
            string jobLink = TrackingIssue?.HtmlUrl ?? ProgressDashboardUrl;
            string trigger =
                GitHubComment?.HtmlUrl is { } commentUrl ? $", triggered by {commentUrl}" :
                GithubCommenterLogin is { } login ? $", triggered by [@{login}](https://github.com/{login})" :
                string.Empty;

            string comment = $"{FormatWarningAlert(_userVisibleError.Summary)}\n\n<sub>See job details in {jobLink}{trigger}.</sub>";

            try
            {
                await Github.Issue.Comment.Create(RepoOwner, RepoName, PullRequest.Number, comment);

                if (GitHubComment is not null)
                {
                    ShouldMentionJobInitiator = false;
                }
            }
            catch (Exception ex)
            {
                await Logger.DebugAsync("Failed to post user-visible error comment", ex);
            }
        }
    }

    // Wraps runner-provided plain Markdown in a GitHub '[!WARNING]' alert (blockquote).
    private static string FormatWarningAlert(string summary)
    {
        return "> [!WARNING]\n" + string.Join('\n', summary.SplitLines().Select(l => $"> {l}".Trim()));
    }

    protected string GetArtifactList()
    {
        if (Artifacts.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();

        builder.AppendLine("Artifacts:");

        lock (Artifacts)
        {
            foreach (var (FileName, Url, Size) in Artifacts)
            {
                builder.AppendLine($"- [{FileName}]({Url}) ({Size.GetRoughSizeString()})");
            }
        }

        builder.AppendLine();

        return builder.ToString();
    }

    internal CompletedJobRecord.Artifact[] GetArtifactsSnapshot()
    {
        lock (Artifacts)
        {
            return [.. Artifacts.Select(a => new CompletedJobRecord.Artifact(a.FileName, a.Url, a.Size))];
        }
    }

    public void Log(string line)
    {
        TimeSpan elapsed = Stopwatch.Elapsed;
        int hours = elapsed.Hours;
        int minutes = elapsed.Minutes;
        int seconds = elapsed.Seconds;

        RawLogsReceived([$"[{hours:D2}:{minutes:D2}:{seconds:D2}]* {line}"]);
    }

    public void RawLogsReceived(ReadOnlySpan<string> lines)
    {
        _logs.AddLines(lines);
        _idleTimeoutCts.CancelAfter(IdleTimeoutMs);

        foreach (string line in lines)
        {
            // ERROR: System.Exception: foo
            if (line.StartsWith("ERROR: ", StringComparison.Ordinal) &&
                Interlocked.CompareExchange(ref _firstErrorMessage, line, null) is null &&
                PullRequest is not null &&
                PostErrorAsGitHubComment)
            {
                PostErrorComment();
            }
        }

        void PostErrorComment()
        {
            if (!GetConfigFlag("PostErrorComments", true))
            {
                return;
            }

            Task.Run(async () =>
            {
                try
                {
                    string comment =
                        $"""
                        ```
                        {_firstErrorMessage}
                        ```
                        """;

                    await Github.Issue.Comment.Create(RepoOwner, RepoName, PullRequest.Number, comment);
                }
                catch (Exception ex)
                {
                    await Logger.DebugAsync($"Failed to post comment for message '{_firstErrorMessage}'", ex);
                }
            });
        }
    }

    public async Task ArtifactReceivedAsync(string fileName, Stream contentStream, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _artifactsCount) > 128)
        {
            Interlocked.Decrement(ref _artifactsCount);
            Log($"Too many artifacts received, skipping {fileName}");
            return;
        }

        if (fileName == UserVisibleErrorArtifactFileName)
        {
            (byte[] bytes, Stream replacement) = await ReadArtifactAndReplaceStreamAsync(contentStream, 1024 * 1024, cancellationToken);
            contentStream = replacement;

            try
            {
                _userVisibleError = JsonSerializer.Deserialize<UserVisibleError>(bytes);
            }
            catch (Exception ex)
            {
                Log($"Failed to parse {fileName}: {ex}");
            }
        }

        Stream newStream = await InterceptArtifactAsync(fileName, contentStream, cancellationToken);
        contentStream = newStream ?? contentStream;

        string blobPath = $"{ExternalId}/{fileName}";
        await Parent.Storage.UploadAsync(ArtifactsContainer, blobPath, contentStream, cancellationToken);

        if (newStream is not null)
        {
            await newStream.DisposeAsync();
        }

        long size = (await Parent.Storage.GetFileEntryAsync(ArtifactsContainer, blobPath, cancellationToken))?.ContentLength ?? 0;

        string publicUrl = Parent.ArtifactsStorage.GetFileUrl(blobPath, TimeSpan.MaxValue, writeAccess: false);
        var entry = await Parent.UrlShortener.CreateAsync(ProgressDashboardUrl, new Uri(publicUrl));

        lock (Artifacts)
        {
            const long GB = 1024 * 1024 * 1024;
            const long ArtifactSizeLimit = 16 * GB;

            if (ArtifactSizeLimit - _totalArtifactsSize < size)
            {
                Log($"Artifact '{fileName}' was not saved because it would exceed the {ArtifactSizeLimit.GetRoughSizeString()} limit");
                _ = Parent.Storage.DeleteAsync(ArtifactsContainer, blobPath, CancellationToken.None);
                return;
            }

            Artifacts.Add((fileName, entry.ShortUrl, size));
            _totalArtifactsSize += size;
        }

        Log($"Saved artifact '{fileName}' to {entry.ShortUrl} ({size.GetRoughSizeString()})");
    }

    protected virtual Task<Stream> InterceptArtifactAsync(string fileName, Stream contentStream, CancellationToken cancellationToken) => Task.FromResult<Stream>(null);

    protected async Task<(byte[] Bytes, Stream ReplacementStream)> ReadArtifactAndReplaceStreamAsync(Stream stream, int lengthLimitBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream(new byte[lengthLimitBytes]);
        await stream.CopyToAsync(buffer, cancellationToken);
        buffer.SetLength(buffer.Position);
        buffer.Position = 0;
        byte[] bytes = buffer.ToArray();
        return (bytes, new MemoryStream(bytes));
    }

    public async Task StreamLogsAsync(StreamWriter writer, int? tail, CancellationToken cancellationToken)
    {
        await foreach (string line in StreamLogsAsync(tail, cancellationToken))
        {
            if (line is null)
            {
                await writer.FlushAsync(cancellationToken);
            }
            else
            {
                await writer.WriteLineAsync(line.AsMemory(), cancellationToken);
            }
        }
    }

    public string[] GetLogSnapshot(int? tail) => _logs.GetTail(tail ?? int.MaxValue);

    public void NotifyJobCompletion()
    {
        if (JobCompletionTcs.TrySetResult())
        {
            Logger.DebugLog($"Finished job {ProgressDashboardUrl} in {GetElapsedTime()}");
        }

        _idleTimeoutCts.CancelAfter(Timeout.InfiniteTimeSpan);
    }

    public IAsyncEnumerable<string> StreamLogsAsync(CancellationToken cancellationToken) =>
        StreamLogsAsync(tail: null, cancellationToken);

    public async IAsyncEnumerable<string> StreamLogsAsync(int? tail, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int position = tail.HasValue ? _logs.GetPositionForTail(tail.Value) : 0;
        int cooldown = 100;
        string[] lines = new string[100];
        Stopwatch lastYield = Stopwatch.StartNew();
        int lastReadCount = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            int read = _logs.Get(lines, ref position);

            for (int i = 0; i < read; i++)
            {
                yield return lines[i];
            }

            lines.AsSpan(0, read).Clear();

            if (read > 0)
            {
                cooldown = 0;
                lastYield.Restart();

                if (read != lines.Length)
                {
                    yield return null;
                }
            }
            else
            {
                if (lastReadCount == lines.Length)
                {
                    yield return null;
                }

                if (Completed)
                {
                    break;
                }

                cooldown = Math.Clamp(cooldown + 10, 100, 1000);

                try
                {
                    await Task.Delay(cooldown, cancellationToken);
                }
                catch (TaskCanceledException)
                {
                    break;
                }

                if (lastYield.Elapsed.TotalSeconds > 10)
                {
                    lastYield.Restart();
                    yield return null;
                }
            }

            lastReadCount = read;
        }
    }

    protected string TryFindLogLine(Predicate<string> predicate)
    {
        int position = 0;
        string[] lines = new string[100];

        while (true)
        {
            int read = _logs.Get(lines, ref position);

            if (read == 0)
            {
                break;
            }

            foreach (string line in lines.AsSpan(0, read))
            {
                if (predicate(line))
                {
                    return line;
                }
            }
        }

        return null;
    }

    public void FailFast(string message, bool cancelledByAuthor)
    {
        if (Completed || _idleTimeoutCts.IsCancellationRequested)
        {
            return;
        }

        _manuallyCancelled = true;

        if (cancelledByAuthor)
        {
            ShouldMentionJobInitiator = false;
        }

        message = $"!!! FailFast: {message}";

        _firstErrorMessage = message;
        Log(message);
        _idleTimeoutCts.Cancel();
    }

    internal void ReleasePatchContent() => PatchContent = null;

    protected async Task<bool> TrySignalAvailableRunnerAsync()
    {
        if (UseHetzner ||
            UseHelix ||
            Metadata.ContainsKey("BaseCommit") ||
            CustomArguments.Contains("-NoPreparedRunner", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!IsFromAdmin)
        {
            return false;
        }

        if (Metadata.TryGetValue("PrRepo", out string prRepo) &&
            prRepo != Metadata.GetValueOrDefault("BaseRepo") &&
            !Parent.CheckGitHubAdminPermissions(prRepo.Split('/')[0]))
        {
            return false;
        }

        Log("Checking for available runners");

        string runnerId;

        for (int attempt = 1; ; attempt++)
        {
            runnerId = Parent.TrySignalAvailableRunner(this);

            if (runnerId is not null)
            {
                break;
            }

            if (attempt <= 3)
            {
                await Task.Delay(attempt * 100);
                continue;
            }

            return false;
        }

        Log($"Signaled an available runner: {runnerId}");

        Stopwatch stopwatch = Stopwatch.StartNew();

        while (stopwatch.Elapsed.TotalSeconds < 20)
        {
            if (InitialRemoteRunnerContact.HasValue)
            {
                return true;
            }

            await Task.Delay(500);
        }

        Log("Signaled runner did not respond");
        return false;
    }

    protected async Task RunOnNewVirtualMachineAsync(int defaultAzureCoreCount, CancellationToken jobTimeout)
    {
        bool useIntelCpu = CustomArguments.Contains("-intel", StringComparison.OrdinalIgnoreCase);
        bool forceHetzner = GetConfigFlag("ForceHetzner", false);
        bool useHetzner = forceHetzner || UseHetzner;
        bool useHelix = UseHelix || UseWindows;

        if (useHetzner && Hetzner is null)
        {
            if (forceHetzner && !useHelix)
            {
                throw new InvalidOperationException("Hetzner is not configured");
            }

            Log("Hetzner is not configured, falling back to an Azure VM");
            useHetzner = false;
        }

        // Every Linux job runs on Ubuntu - the VMs use its cloud image, and Helix work items run in a container
        // (see GetHelixDockerImage) rather than on the queue's own machine - so apt-get is always available.
        // curl is present on both, wget is not, so it's installed before anything reaches for it.
        //
        // Helix runs the container as the non-root 'helixbot' user, but everything below (and the runner
        // itself, which apt-get installs dotnet/runtime's build dependencies) expects to be root, so the
        // script re-execs itself through helixbot's passwordless sudo first.
        //
        // The runner treats the directory it starts in as its scratch space (it clones dotnet/runtime,
        // writes artifact directories, and so on into it), so it is given a sibling of the source clone
        // rather than the project directory itself. Keeping the two apart means the runner's own build can
        // never see that tree - globbing a dotnet/runtime clone into Runner.csproj breaks the build outright.
        string linuxStartupScript =
            $"""
            if [ "$(id -u)" -ne 0 ]; then exec sudo bash "$0"; fi

            export DEBIAN_FRONTEND=noninteractive
            export APT_OPTS="-o DPkg::Lock::Timeout=600 -o Acquire::Retries=3"
            export PATH=/usr/local/dotnet:$PATH
            export HOME=/root

            curl -fsSL https://mihubot.xyz/api/RuntimeUtils/Jobs/Metadata/{JobId} >/dev/null &

            apt-get $APT_OPTS update || apt-get $APT_OPTS update
            apt-get $APT_OPTS install -y git wget || apt-get $APT_OPTS install -y git wget
            apt-get $APT_OPTS install -y dotnet-sdk-11.0 || apt-get $APT_OPTS install -y dotnet-sdk-11.0

            if ! dotnet --list-sdks 2>/dev/null | grep -q "^11\."; then
                curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 11.0 --quality daily --install-dir /usr/local/dotnet
            fi

            {(useHelix ? "" : "cd /home")}
            git clone --no-tags --single-branch --progress https://github.com/MihaZupan/runtime-utils
            mkdir -p runner-work
            cd runner-work
            JOB_ID={JobId} dotnet run -c Release --project ../runtime-utils/Runner
            """;

        if (useHelix)
        {
            // Helix machines are reused for other work items, so don't leave the (potentially huge) scratch space behind.
            linuxStartupScript =
                $"""
                {linuxStartupScript}

                cd ..
                rm -rf runner-work runtime-utils
                """;
        }

        string windowsStartupScript =
            $"""
            winget install -e --id Git.Git --source winget
            $Env:PATH += ";C:\Program Files\Git\cmd"

            git clone --no-tags --single-branch --progress https://github.com/MihaZupan/runtime-utils

            Invoke-WebRequest 'https://dot.net/v1/dotnet-install.ps1' -OutFile 'dotnet-install.ps1'
            ./dotnet-install.ps1 -Verbose -Channel '9.0' -InstallDir dotnet-install
            ./dotnet-install.ps1 -Verbose -Channel '11.0' -Quality daily -InstallDir dotnet-install

            New-Item -ItemType Directory -Force -Path runner-work
            cd runner-work

            $env:JOB_ID = '{JobId}';
            ../dotnet-install/dotnet run -c Release --project ../runtime-utils/Runner

            cd ..
            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue runner-work, runtime-utils, dotnet-install
            """;

        // cloud-init concatenates every runcmd entry into one script before running it, so the whole
        // startup script is passed as a single literal block scalar.
        string cloudInitScript =
            $"""
            #cloud-config
            runcmd:
              - |
            """;
        cloudInitScript = $"{cloudInitScript}\n{string.Join('\n', linuxStartupScript.SplitLines().Select(line => $"      {line}"))}";

        if (useHelix)
        {
            await RunAsHelixJobAsync(jobTimeout);
        }
        else if (useHetzner)
        {
            await RunHetznerVirtualMachineAsync(jobTimeout);
        }
        else
        {
            await RunAzureVirtualMachineAsync(jobTimeout);
        }

        async Task RunAzureVirtualMachineAsync(CancellationToken jobTimeout)
        {
            if (!Parent.Configuration.IsPersonalAzureEnabled())
            {
                throw new InvalidOperationException("Azure VM provisioning is disabled (Azure:PersonalEnabled=false). Use a non-Azure runner instead.");
            }

            if (Metadata.ContainsKey("StartedViaMcp"))
            {
                defaultAzureCoreCount = Math.Min(defaultAzureCoreCount, 8);
            }

            if (Fast)
            {
                defaultAzureCoreCount *= 2;
            }

            // Larger VMs have enough RAM for a ram disk.
            bool needsFastSideDisk = defaultAzureCoreCount < 8;

            string cpuType = UseArm ? "ARM64" : (useIntelCpu ? "X64Intel" : "X64Amd");

            string defaultVmSize =
                UseArm ? (needsFastSideDisk ? "DXpds_v6" : "DXps_v6") :
                useIntelCpu ? "DXds_v7" :
                //fast ? "FXas_v6" :
                (needsFastSideDisk ? "DXads_v7" : "DXas_v7");
            defaultVmSize = $"Standard_{defaultVmSize.Replace("X", defaultAzureCoreCount.ToString())}";

            string vmConfigName = $"{(Fast ? "Fast" : "")}{cpuType}";

            if (!IsFromAdmin || !TryGetArgument("vmSize", out string vmSize))
            {
                vmSize = GetConfigFlag($"Azure.VMSize{vmConfigName}", defaultVmSize);
            }

            string templateJson = await Http.GetStringAsync("https://gist.githubusercontent.com/MihaZupan/5385b7153709beae35cdf029eabf50eb/raw/AzureVirtualMachineTemplate.json", jobTimeout);

            string password = $"{JobId}aA1";

            var armClient = new ArmClient(ProgramState.AzureCredential);
            var subscription = await armClient.GetDefaultSubscriptionAsync(jobTimeout);

            bool deploymentComplete = false;

            AzureLocation[] locations = [AzureLocation.EastUS2, AzureLocation.EastUS, AzureLocation.WestUS3];

            for (int locationIndex = 0; locationIndex < locations.Length; locationIndex++)
            {
                AzureLocation location = locations[locationIndex];
                try
                {
                    Log($"Creating a new Azure VM ({vmSize}) in {location.DisplayName} ...");
                    await CreateDeploymentAsync(location);
                    break;
                }
                catch (Exception ex)
                {
                    Logger.DebugLog($"Failed to create VM in {location.DisplayName}: {ex}.");

                    bool willRetry = !deploymentComplete && locationIndex < locations.Length - 1;

                    string message = $"Failed to create VM in {location.DisplayName}: {(ex as RequestFailedException)?.ErrorCode ?? "unknown"}.";

                    Log(message + (willRetry ? " Retrying ..." : ""));

                    if (willRetry)
                    {
                        continue;
                    }

                    if (deploymentComplete)
                    {
                        throw; // Rethrow full stack
                    }

                    throw new Exception(message); // Redact Azure error info
                }
            }

            async Task CreateDeploymentAsync(AzureLocation location)
            {
                var deploymentContent = new ArmDeploymentContent(new ArmDeploymentProperties(ArmDeploymentMode.Incremental)
                {
                    Template = BinaryData.FromString(templateJson),
                    Parameters = BinaryData.FromObjectAsJson(new
                    {
                        runnerId = new { value = JobId },
                        osDiskSizeGiB = new { value = int.Parse(GetConfigFlag($"Azure.VMDisk{vmConfigName}", (defaultAzureCoreCount * 8).ToString())) },
                        virtualMachineSize = new { value = vmSize },
                        adminPassword = new { value = password },
                        customData = new { value = Convert.ToBase64String(Encoding.UTF8.GetBytes(cloudInitScript)) },
                        imageReference = new
                        {
                            value = new
                            {
                                publisher = "canonical",
                                offer = "ubuntu-24_04-lts",
                                sku = UseArm ? "server-arm64" : "server",
                                version = "latest"
                            }
                        }
                    })
                });

                Log("Creating a new Azure resource group for this deployment ...");

                string resourceGroupName = $"runtime-utils-runner-{location.Name}-{JobId}";
                var resourceGroupData = new ResourceGroupData(location);
                var resourceGroups = subscription.GetResourceGroups();
                var resourceGroup = (await resourceGroups.CreateOrUpdateAsync(WaitUntil.Completed, resourceGroupName, resourceGroupData, jobTimeout)).Value;

                try
                {
                    Log($"Starting deployment of Azure VM ({vmSize}) ...");
                    _idleTimeoutCts.CancelAfter(IdleTimeoutMs * 4);

                    string deploymentName = $"runner-deployment-{location.Name}-{JobId}";
                    var armDeployments = ResourcesDeploymentsExtensions.GetArmDeployments(resourceGroup);
                    var deployment = (await armDeployments.CreateOrUpdateAsync(WaitUntil.Completed, deploymentName, deploymentContent, jobTimeout)).Value;

                    Log("Azure deployment complete");
                    deploymentComplete = true;

                    if ((await resourceGroup.GetPublicIPAddresses().GetAllAsync(jobTimeout).FirstOrDefaultAsync(jobTimeout)) is { } ip)
                    {
                        RemoteLoginCredentials = $"ssh runner@{ip.Data.IPAddress}  {password}";
                    }

                    await JobCompletionTcs.Task;
                }
                finally
                {
                    if (ShouldDeleteVM)
                    {
                        Log("Deleting the VM resource group");

                        QueueResourceDeletion(async () =>
                        {
                            await resourceGroup.DeleteAsync(WaitUntil.Completed, cancellationToken: CancellationToken.None);
                        }, resourceGroupName);
                    }
                    else
                    {
                        Log("Configuration opted not to delete the VM");
                    }
                }
            }
        }

        async Task RunHetznerVirtualMachineAsync(CancellationToken jobTimeout)
        {
            string cpuType = UseArm ? "ARM64" : (useIntelCpu ? "X64Intel" : "X64Amd");

            if (!IsFromAdmin || !TryGetArgument("serverType", out string serverType))
            {
                serverType = Fast
                    ? GetConfigFlag($"Hetzner.VMSizeFast{cpuType}", UseArm ? "cax41" : (useIntelCpu ? "cx53" : "cpx62"))
                    : GetConfigFlag($"Hetzner.VMSize{cpuType}", UseArm ? "cax31" : (useIntelCpu ? "cx43" : "cpx42"));
            }

            Log($"Starting a Hetzner VM ({serverType}) ...");

            HetznerServerResponse server = await Hetzner.CreateServerAsync(
                $"runner-{JobId}",
                GetConfigFlag($"HetznerImage{Architecture}", "ubuntu-24.04"),
                GetConfigFlag($"HetznerLocation{cpuType}", "hel1"),
                serverType,
                cloudInitScript,
                jobTimeout);

            HetznerServerResponse.HetznerServer serverInfo = server.Server ?? throw new Exception("No server info");
            HetznerServerResponse.HetznerServerType vmType = serverInfo.ServerType;

            try
            {
                Log($"VM starting (CpuType={cpuType} CPU={vmType?.Cores} Memory={vmType?.Memory}) ...");

                if (serverInfo.PublicNet.Ipv4?.Ip is { } ip)
                {
                    RemoteLoginCredentials = $"ssh root@{ip}  {server.RootPassword}";
                }

                await JobCompletionTcs.Task;
            }
            finally
            {
                if (ShouldDeleteVM)
                {
                    Log("Deleting the VM");

                    QueueResourceDeletion(async () =>
                    {
                        await Hetzner.DeleteServerAsync(serverInfo.Id, CancellationToken.None);
                    }, serverInfo.Id.ToString());
                }
                else
                {
                    Log("Configuration opted not to delete the VM");
                }
            }
        }

        async Task RunAsHelixJobAsync(CancellationToken jobTimeout)
        {
            if (!TryGetArgument("queue", out string queueId))
            {
                queueId = Parent.HelixAvailability.SelectQueue(UseWindows, UseArm, out string explanation);

                Log($"Selected Helix queue '{queueId}': {explanation}");
            }

            bool useWindows = queueId.Contains("win", StringComparison.OrdinalIgnoreCase);

            if (UseWindows != useWindows)
            {
                Log($"WARNING: Expected UseWindows={UseWindows}, but queue '{queueId}' indicates UseWindows={useWindows}. Adjusting ...");
            }

            // Linux work items run inside a container so that the job doesn't depend on whatever the queue's
            // own image happens to ship (Azure Linux, Ubuntu, ...) - the runner only ever sees Ubuntu.
            // Helix runs the container as the non-root 'helixbot' user, which has passwordless sudo
            // (see the startup script).
            // Helix takes the container to use as part of the queue id, in the form 'queue@image'.
            string targetQueue = queueId;
            string dockerImage = null;

            if (!useWindows)
            {
                dockerImage = GetHelixDockerImage(queueId);
                targetQueue = $"{queueId}@{dockerImage}";

                Log($"Running the work item inside '{dockerImage}'");
            }

            Log($"Submitting a Helix job ({targetQueue}) ...");

            IHelixApi api = ApiFactory.GetAnonymous();

            IJobDefinition jobDefinition = api.Job.Define()
                .WithType($"MihuBot/runtime-utils/{JobType}")
                .WithTargetQueue(targetQueue)
                .WithCreator("MihuBot")
                .WithSource($"MihuBot/{Snowflake.FromString(ExternalId)}/{GithubCommenterLogin}")
                .WithProperty("DashboardUrl", ProgressDashboardUrl)
                .WithProperty("JobType", JobType)
                .WithProperty("JobTitle", JobTitle)
                .WithProperty("CustomArguments", CustomArguments)
                .WithProperty("StartTime", StartTime.ToISODateTime())
                .WithProperty("MaxJobDuration", MaxJobDuration.ToElapsedTime())
                .WithProperty("Trigger", GitHubComment?.HtmlUrl ?? GithubCommenterLogin ?? "N/A")
                .WithProperty("TestedPROrBranch", TestedPROrBranchLink)
                .WithMaxRetryCount(0);

            Metadata["HelixQueue"] = queueId;

            if (dockerImage is not null)
            {
                Metadata["HelixDockerImage"] = dockerImage;
            }

            if (TrackingIssue is not null)
            {
                jobDefinition = jobDefinition.WithProperty("TrackingIssue", TrackingIssue.HtmlUrl);
            }

            ISentJob job = await jobDefinition
                .DefineWorkItem("runner")
                .WithCommand(useWindows ? "PowerShell -NoProfile -ExecutionPolicy Bypass -Command \"& './start-runner.ps1'\"" : "bash ./start-runner.sh")
                .WithSingleFilePayload(useWindows ? "start-runner.ps1" : "start-runner.sh", useWindows ? windowsStartupScript : linuxStartupScript)
                .WithTimeout(MaxJobDuration + TimeSpan.FromMinutes(5))
                .AttachToJob()
                .SendAsync(cancellationToken: jobTimeout);

            try
            {
                Stopwatch jobDelayStopwatch = Stopwatch.StartNew();

                JobSummary summary = await api.Job.SummaryAsync(job.CorrelationId, jobTimeout);
                Log($"Job queued {summary.DetailsUrl}");

                try
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));

                    while (!JobCompletionTcs.Task.IsCompleted && await timer.WaitForNextTickAsync(jobTimeout))
                    {
                        JobDetails details = await api.Job.DetailsAsync(job.CorrelationId, jobTimeout);

                        if (details.WorkItems.Waiting > 0 || details.WorkItems.Unscheduled > 0)
                        {
                            Log($"Waiting for Helix job to start ({(int)jobDelayStopwatch.Elapsed.TotalSeconds} sec) ...");

                            if (jobDelayStopwatch.ElapsedMilliseconds > IdleTimeoutMs * 10)
                            {
                                _idleTimeoutCts.Cancel();
                            }

                            continue;
                        }

                        if (details.WorkItems.Running > 0)
                        {
                            continue;
                        }

                        // Nothing is running, which doesn't necessarily mean the job is over.
                        // Helix silently retries the work item (regardless of MaxRetryCount) when the machine it
                        // landed on can't start the container - a broken Docker daemon, for example. Retries are
                        // attempts of the same work item rather than new ones, and the API reports them oddly:
                        // 'workitems' returns one row per attempt, all with the work item's current state, while
                        // 'workitems/runner' returns the record of the last attempt that finished. A job on its
                        // third attempt therefore lists three identical 'Running' rows next to details claiming
                        // it failed with the second attempt's exit code.
                        // A retry also spends a couple of minutes in none of the states above, so treating the
                        // first sighting of that as the end of the job kills one that is about to run just fine.
                        // The 'Finished' count is no help in telling the two apart either, as it also covers
                        // Helix's own 'HelixController Work Queueing' item, which completes right after the job
                        // is submitted.

                        // Once the runner has checked in, it reports its own progress, so the idle timeout is what
                        // decides whether it's still alive - what Helix thinks of the work item no longer matters.
                        if (InitialRemoteRunnerContact.HasValue)
                        {
                            continue;
                        }

                        // Until then, this is indistinguishable from still waiting for a machine, so it's treated
                        // as such - the log line doubles as the idle timeout heartbeat.
                        Log($"No Helix work items are running yet ({(int)jobDelayStopwatch.Elapsed.TotalSeconds} sec) ...");

                        if (jobDelayStopwatch.ElapsedMilliseconds > IdleTimeoutMs * 10)
                        {
                            Log("No more running Helix work items.");
                            _idleTimeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                            break;
                        }
                    }
                }
                catch when (_idleTimeoutCts.IsCancellationRequested) { }

                await JobCompletionTcs.Task;
            }
            catch
            {
                try
                {
                    using var shortCts = new CancellationTokenSource(TimeSpan.FromMinutes(1));

                    IImmutableList<WorkItemSummary> workItems = await api.WorkItem.ListAsync(job.CorrelationId, shortCts.Token);

                    // Every attempt Helix made at the work item is listed separately under the same name and
                    // points at the same details, which describe the last attempt that finished - so save the
                    // console output once, and keep in mind it may be from an earlier attempt than the one
                    // that actually failed the job.
                    foreach (WorkItemSummary workItem in workItems
                        .Where(w => w.Name == "runner")
                        .DistinctBy(w => w.DetailsUrl))
                    {
                        JsonDocument json = JsonDocument.Parse(await Http.GetStringAsync(workItem.DetailsUrl, shortCts.Token));
                        if (json.RootElement.TryGetProperty("ConsoleOutputUri", out JsonElement consoleOutputUriProp))
                        {
                            string consoleOutputUri = consoleOutputUriProp.GetString();
                            Log($"Work item '{workItem.Name}' console output: {consoleOutputUri}");

                            using Stream consoleOutput = await Http.GetStreamAsync(consoleOutputUri, shortCts.Token);
                            await ArtifactReceivedAsync("HelixConsole.log", consoleOutput, shortCts.Token);
                        }
                    }
                }
                catch { }

                throw;
            }
            finally
            {
                if (_idleTimeoutCts.IsCancellationRequested)
                {
                    Log("Cancelling the Helix job");

                    QueueResourceDeletion(async () =>
                    {
                        await api.Job.CancelAsync(job.CorrelationId, job.HelixCancellationToken, CancellationToken.None);
                    }, job.CorrelationId);
                }
            }
        }

        void QueueResourceDeletion(Func<Task> func, string info)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await func();
                }
                catch (Exception ex)
                {
                    await Logger.DebugAsync($"Failed to delete resource {info}", ex);
                }
            }, CancellationToken.None);
        }
    }
}
