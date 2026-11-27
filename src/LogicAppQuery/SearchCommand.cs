using Spectre.Console;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LogicAppQuery;

internal partial class SearchCommand(IArmClient armClient, string? cacheDirectory = null, IAnsiConsole? ansiConsole = null)
{
    const int SnippetRadius = 100;
    const int MaxSnippetLength = 300;
    private readonly object _consoleLock = new();

    private readonly IAnsiConsole _console = ansiConsole ?? AnsiConsole.Console;

    public async Task ExecuteAsync(
        string subscriptionId,
        string appName,
        string workflowName,
        string searchTerm,
        DateTimeOffset? start,
        DateTimeOffset? end,
        CancellationToken ct,
        bool noCache = false,
        string? tenantId = null,
        string? resourceGroup = null)
    {
        _console.MarkupLine($"[bold]App:[/]      [cyan]{Markup.Escape(StripAnsiEscapeSequences(appName))}[/]");
        _console.MarkupLine($"[bold]Workflow:[/] [cyan]{Markup.Escape(StripAnsiEscapeSequences(workflowName))}[/]");
        _console.MarkupLine($"[bold]Search:[/]   [yellow]{Markup.Escape(StripAnsiEscapeSequences(searchTerm))}[/]");
        if (start.HasValue) _console.MarkupLine($"[bold]From:[/]     {start.Value.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC");
        if (end.HasValue)   _console.MarkupLine($"[bold]To:[/]       {end.Value.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC");
        _console.WriteLine();

        using var statusDisplay = new StatusDisplay(_console, _consoleLock);
        armClient.ThrottleStatusChanged += statusDisplay.OnThrottleStatusChanged;
        try
        {
            await using var rgCache = noCache || !string.IsNullOrWhiteSpace(resourceGroup)
                ? null
                : await ResourceGroupCache.LoadAsync(cacheDirectory);

            string resolvedRg;
            bool usedCachedRg = false;
            if (!string.IsNullOrWhiteSpace(resourceGroup))
            {
                resolvedRg = resourceGroup.Trim();
                armClient.RegisterWorkflowHost(appName);
                _console.MarkupLine($"[grey]Resource group:[/] [green]{Markup.Escape(StripAnsiEscapeSequences(resolvedRg))}[/]");
            }
            else
            {
                var cachedRg = rgCache is not null
                    ? await rgCache.TryGetAsync(tenantId, subscriptionId, appName)
                    : null;

                if (cachedRg is not null)
                {
                    resolvedRg = cachedRg;
                    usedCachedRg = true;
                    armClient.RegisterWorkflowHost(appName);
                    _console.MarkupLine($"[grey]Discovering resource group...[/] [green]{Markup.Escape(StripAnsiEscapeSequences(resolvedRg))}[/] [dim](cached)[/]");
                }
                else
                {
                    try
                    {
                        resolvedRg = await DiscoverResourceGroupWithSpinnerAsync(statusDisplay, subscriptionId, appName, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        _console.MarkupLine("[grey]Discovering resource group...[/] [red]failed[/]");
                        _console.MarkupLine($"[red]Error:[/] {Markup.Escape(StripAnsiEscapeSequences(ex.Message))}");
                        return;
                    }

                    if (rgCache is not null)
                        await rgCache.SetAsync(tenantId, subscriptionId, appName, resolvedRg);

                    _console.MarkupLine($"[grey]Discovering resource group...[/] [green]{Markup.Escape(StripAnsiEscapeSequences(resolvedRg))}[/]");
                }
            }
            _console.WriteLine();

            await using var cache = noCache ? null : await RunCache.LoadAsync(appName, workflowName, cacheDirectory);

            SearchState state = null!;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                state = new SearchState
                {
                    Cache = cache,
                    SubscriptionId = subscriptionId,
                    ResourceGroup = resolvedRg,
                    AppName = appName,
                    WorkflowName = workflowName,
                    SearchTerm = searchTerm
                };

                try
                {
                    await _console.Status()
                        .Spinner(Spinner.Known.Dots)
                        .StartAsync("Starting...", async ctx =>
                        {
                            statusDisplay.BeginSearch(ctx, state);
                            try
                            {
                                var options = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount * 2, CancellationToken = ct };
                                await Parallel.ForEachAsync(armClient.ListRunsAsync(
                                    subscriptionId, resolvedRg, appName, workflowName, start, end, ct), options, async (run, token) =>
                                {
                                    await ProcessRunAsync(run, state, statusDisplay, token);
                                });
                            }
                            finally
                            {
                                statusDisplay.EndStatus();
                            }
                        });
                    break;
                }
                catch (HttpRequestException ex) when (attempt == 0 && usedCachedRg && state.RunCount == 0 && ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    if (rgCache is not null)
                        await rgCache.RemoveAsync(tenantId, subscriptionId, appName);

                    var rediscoveredRg = await DiscoverResourceGroupWithSpinnerAsync(statusDisplay, subscriptionId, appName, ct);
                    if (rediscoveredRg.Equals(resolvedRg, StringComparison.OrdinalIgnoreCase))
                        throw;

                    if (rgCache is not null)
                        await rgCache.SetAsync(tenantId, subscriptionId, appName, rediscoveredRg);

                    _console.MarkupLine($"[yellow]Cached resource group was stale; rediscovered:[/] [green]{Markup.Escape(StripAnsiEscapeSequences(rediscoveredRg))}[/]");
                    resolvedRg = rediscoveredRg;
                    usedCachedRg = false;
                }
            }

            _console.Write(new Rule());
            _console.MarkupLine(
                state.MatchCount > 0
                    ? $"Searched [bold]{state.RunCount}[/] run(s). Found [bold green]{state.MatchCount}[/] match(es)."
                    : $"Searched [bold]{state.RunCount}[/] run(s). [yellow]No matches found.[/]");
            _console.MarkupLine($"[grey]{state.FetchCount} fetched, {state.CacheHits} from cache.[/]");
            if (state.FetchFailCount > 0)
                _console.MarkupLine($"[yellow]Warning:[/] Could not read content for {state.FetchFailCount} run(s) — they were skipped.");
            if (statusDisplay.ThrottlePauseCount > 0)
                _console.MarkupLine($"[grey]Paused {statusDisplay.ThrottlePauseCount} time(s) due to HTTP 429 rate limiting.[/]");
        }
        finally
        {
            armClient.ThrottleStatusChanged -= statusDisplay.OnThrottleStatusChanged;
        }
    }

    private async Task<string> DiscoverResourceGroupWithSpinnerAsync(
        StatusDisplay statusDisplay,
        string subscriptionId,
        string appName,
        CancellationToken ct)
    {
        return await _console.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync("Discovering resource group...", async ctx =>
            {
                statusDisplay.BeginDiscovery(ctx);
                try
                {
                    return await armClient.DiscoverResourceGroupAsync(subscriptionId, appName, ct);
                }
                finally
                {
                    statusDisplay.EndStatus();
                }
            });
    }

    private async Task ProcessRunAsync(WorkflowRun run, SearchState state, StatusDisplay statusDisplay, CancellationToken token)
    {
        Interlocked.Increment(ref state.RunCount);
        statusDisplay.UpdateSearchProgress(run.Properties.StartTime);

        var isTerminal = RunCache.IsTerminal(run.Properties.Status);
        string? content;

        var cached = isTerminal && state.Cache is not null ? await state.Cache.TryGetAsync(run.Name) : null;

        if (cached is not null)
        {
            content = cached.Content;
            Interlocked.Increment(ref state.CacheHits);
        }
        else
        {
            content = await BuildRunContentAsync(
                run, state.SubscriptionId, state.ResourceGroup, state.AppName, state.WorkflowName, token);

            if (content is null)
            {
                Interlocked.Increment(ref state.FetchFailCount);
                return; // `continue` in `foreach` becomes `return` in `ForEachAsync` delegate
            }

            Interlocked.Increment(ref state.FetchCount);

            if (isTerminal && state.Cache is not null)
                await state.Cache.SetAsync(run.Name, new CachedRun(
                    run.Properties.Status, run.Properties.StartTime, content));
        }

        var index = content.IndexOf(state.SearchTerm, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
            return;

        Interlocked.Increment(ref state.MatchCount);
        var snippet = BuildSnippet(content, state.SearchTerm, index);
        var statusColor = run.Properties.Status switch
        {
            "Succeeded"              => "green",
            "Failed"                 => "red",
            "Running"                => "blue",
            "Cancelled" or "Skipped" => "grey",
            _                        => "white"
        };

        lock (_consoleLock) // prevent concurrent console writes from overlapping
        {
            _console.MarkupLine(
                $"[bold green]MATCH[/]  " +
                $"[grey]{run.Properties.StartTime.UtcDateTime:yyyy-MM-dd HH:mm:ss}[/]  " +
                $"[{statusColor}]{Markup.Escape(StripAnsiEscapeSequences(run.Properties.Status))}[/]  " +
                $"[dim]{Markup.Escape(StripAnsiEscapeSequences(run.Name))}[/]");
            _console.MarkupLine($"  [dim italic]{Markup.Escape(snippet)}[/]");
            _console.WriteLine();
        }
    }

    internal async Task<string?> BuildRunContentAsync(
        WorkflowRun run,
        string subscriptionId,
        string resourceGroup,
        string appName,
        string workflowName,
        CancellationToken ct)
    {
        var tasks = new List<Task<string?>>();
        using var semaphore = new SemaphoreSlim(10, 10);

        async Task<string?> FetchWithSemaphoreAsync(ContentLink? link, JsonElement? inlined, CancellationToken token)
        {
            await semaphore.WaitAsync(token);
            try
            {
                return await FetchContentPartAsync(link, inlined, token);
            }
            finally
            {
                semaphore.Release();
            }
        }

        // Trigger outputs (the actual inbound payload)
        tasks.Add(FetchWithSemaphoreAsync(
            run.Properties.Trigger?.OutputsLink,
            run.Properties.Trigger?.Outputs,
            ct));

        // All action inputs and outputs
        await foreach (var action in armClient.ListActionsAsync(
            subscriptionId, resourceGroup, appName, workflowName, run.Name, ct))
        {
            tasks.Add(FetchWithSemaphoreAsync(
                action.Properties.InputsLink,
                action.Properties.Inputs,
                ct));

            tasks.Add(FetchWithSemaphoreAsync(
                action.Properties.OutputsLink,
                action.Properties.Outputs,
                ct));
        }

        var results = await Task.WhenAll(tasks);
        var parts = results
            .Where(result => !string.IsNullOrEmpty(result))
            .ToList();

        if (parts.Count > 0)
            return string.Join("\n", parts);

        return results.All(result => result is not null) ? string.Empty : null;
    }

    async Task<string?> FetchContentPartAsync(
        ContentLink? link,
        JsonElement? inlined,
        CancellationToken ct)
    {
        if (link is not null)
        {
            try
            {
                var fetched = await armClient.FetchContentAsync(link, ct);
                if (fetched is not null) { return fetched; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                lock (_consoleLock)
                {
                    _console.MarkupLine($"[yellow]Warning:[/] Failed to fetch content link ({Markup.Escape(StripAnsiEscapeSequences(ex.Message))}). Falling back to inlined content.");
                }
            }
        }

        if (inlined is { ValueKind: not JsonValueKind.Undefined } el)
            return el.GetRawText();

        return link is null ? string.Empty : null;
    }

    private sealed class SearchState
    {
        public int RunCount;
        public int MatchCount;
        public int FetchFailCount;
        public int FetchCount;
        public int CacheHits;
        public DateTimeOffset? LatestRunStartTime;

        public required RunCache? Cache { get; init; }
        public required string SubscriptionId { get; init; }
        public required string ResourceGroup { get; init; }
        public required string AppName { get; init; }
        public required string WorkflowName { get; init; }
        public required string SearchTerm { get; init; }
    }

    private sealed class StatusDisplay(IAnsiConsole console, object consoleLock) : IDisposable
    {
        private sealed class HostThrottleState
        {
            public int ActiveCount;
            public DateTimeOffset RetryAt;
            public DateTimeOffset LastLoggedRetryAt;
        }

        private readonly Dictionary<string, HostThrottleState> _activeThrottles = new(StringComparer.OrdinalIgnoreCase);
        private StatusContext? _activeStatus;
        private bool _isDiscovery;
        private SearchState? _searchState;
        private Timer? _countdownTimer;
        private bool _disposed;

        public int ThrottlePauseCount { get; private set; }

        public void BeginDiscovery(StatusContext ctx)
        {
            lock (consoleLock)
            {
                if (_disposed) return;
                _activeStatus = ctx;
                _isDiscovery = true;
                _searchState = null;
                if (console.Profile.Capabilities.Interactive && _activeThrottles.Count > 0)
                    StartTimerLocked();
                RefreshStatusLocked();
            }
        }

        public void BeginSearch(StatusContext ctx, SearchState state)
        {
            lock (consoleLock)
            {
                if (_disposed) return;
                _activeStatus = ctx;
                _isDiscovery = false;
                _searchState = state;
                if (console.Profile.Capabilities.Interactive && _activeThrottles.Count > 0)
                    StartTimerLocked();
                RefreshStatusLocked();
            }
        }

        public void EndStatus()
        {
            lock (consoleLock)
            {
                _activeStatus = null;
                _isDiscovery = false;
                _searchState = null;
                StopTimerLocked();
            }
        }

        public void UpdateSearchProgress(DateTimeOffset runStartTime)
        {
            lock (consoleLock)
            {
                if (_disposed) return;
                if (_searchState is not null)
                    _searchState.LatestRunStartTime = runStartTime;
                if (_activeStatus is not null)
                    RefreshStatusLocked();
            }
        }

        public void OnThrottleStatusChanged(ThrottleEvent ev)
        {
            lock (consoleLock)
            {
                if (_disposed) return;

                if (ev.IsWaiting)
                {
                    var wasAnyActive = _activeThrottles.Count > 0;
                    if (!_activeThrottles.TryGetValue(ev.Host, out var hostState))
                    {
                        hostState = new HostThrottleState();
                        _activeThrottles[ev.Host] = hostState;
                    }

                    var isNewHostEpisode = hostState.ActiveCount == 0;
                    hostState.ActiveCount++;
                    if (ev.RetryAt > hostState.RetryAt)
                        hostState.RetryAt = ev.RetryAt;

                    if (!wasAnyActive)
                        ThrottlePauseCount++;

                    if (!console.Profile.Capabilities.Interactive)
                    {
                        if (isNewHostEpisode || hostState.RetryAt - hostState.LastLoggedRetryAt > TimeSpan.FromSeconds(1))
                        {
                            hostState.LastLoggedRetryAt = hostState.RetryAt;
                            console.MarkupLine(
                                $"[yellow]Rate limited:[/] HTTP 429 from {Markup.Escape(StripAnsiEscapeSequences(ev.Host))}. Waiting {FormatDelay(ev.Delay)} before retrying.");
                        }
                    }
                    else if (_activeStatus is not null)
                    {
                        StartTimerLocked();
                        RefreshStatusLocked();
                    }
                }
                else
                {
                    if (_activeThrottles.TryGetValue(ev.Host, out var hostState))
                    {
                        hostState.ActiveCount--;
                        if (hostState.ActiveCount <= 0)
                            _activeThrottles.Remove(ev.Host);
                    }

                    if (_activeThrottles.Count == 0)
                        StopTimerLocked();

                    if (_activeStatus is not null && console.Profile.Capabilities.Interactive)
                        RefreshStatusLocked();
                }
            }
        }

        private void OnTimerTick(object? state)
        {
            lock (consoleLock)
            {
                if (_disposed || _activeStatus is null || _activeThrottles.Count == 0)
                    return;
                RefreshStatusLocked();
            }
        }

        private void StartTimerLocked()
        {
            _countdownTimer ??= new Timer(OnTimerTick, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        private void StopTimerLocked()
        {
            _countdownTimer?.Dispose();
            _countdownTimer = null;
        }

        private void RefreshStatusLocked()
        {
            if (_activeStatus is null)
                return;

            string? throttledHost = null;
            TimeSpan? remaining = null;
            if (_activeThrottles.Count > 0)
            {
                var maxRetryAt = DateTimeOffset.MinValue;
                foreach (var kvp in _activeThrottles)
                {
                    if (throttledHost is null || kvp.Value.RetryAt > maxRetryAt)
                    {
                        throttledHost = kvp.Key;
                        maxRetryAt = kvp.Value.RetryAt;
                    }
                }

                remaining = maxRetryAt - DateTimeOffset.UtcNow;
            }

            if (_isDiscovery)
            {
                _activeStatus.Status(FormatDiscoveryStatus(throttledHost, remaining));
            }
            else if (_searchState is not null)
            {
                _activeStatus.Status(FormatSearchStatus(
                    _searchState.LatestRunStartTime,
                    Volatile.Read(ref _searchState.RunCount),
                    Volatile.Read(ref _searchState.MatchCount),
                    Volatile.Read(ref _searchState.FetchCount),
                    Volatile.Read(ref _searchState.CacheHits),
                    Volatile.Read(ref _searchState.FetchFailCount),
                    throttledHost,
                    remaining));
            }
        }

        public void Dispose()
        {
            lock (consoleLock)
            {
                _disposed = true;
                _activeStatus = null;
                _isDiscovery = false;
                _searchState = null;
                StopTimerLocked();
            }
        }
    }

    internal static string FormatDelay(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
            return "0s";
        if (delay < TimeSpan.FromSeconds(1))
            return $"{delay.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s";
        if (delay.TotalSeconds == Math.Truncate(delay.TotalSeconds))
            return $"{(long)delay.TotalSeconds}s";
        return $"{delay.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)}s";
    }

    internal static string FormatRemaining(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
            return "retrying...";
        if (remaining < TimeSpan.FromSeconds(1))
            return "retrying in <1s...";
        return $"retrying in {(long)Math.Ceiling(remaining.TotalSeconds)}s...";
    }

    internal static string FormatDiscoveryStatus(string? throttledHost, TimeSpan? remaining)
    {
        if (throttledHost is null)
            return "Discovering resource group...";

        var safeHost = Markup.Escape(StripAnsiEscapeSequences(throttledHost));
        return $"Discovering resource group...  |  [yellow]HTTP 429 ({safeHost}), {FormatRemaining(remaining ?? TimeSpan.Zero)}[/]";
    }

    internal static string FormatSearchStatus(
        DateTimeOffset? latestRunStartTime,
        int runCount,
        int matchCount,
        int fetchCount,
        int cacheHits,
        int fetchFailCount,
        string? throttledHost,
        TimeSpan? remaining)
    {
        if (throttledHost is not null)
        {
            var safeHost = Markup.Escape(StripAnsiEscapeSequences(throttledHost));
            var throttleText = $"[yellow]HTTP 429 ({safeHost}), {FormatRemaining(remaining ?? TimeSpan.Zero)}[/]";
            return runCount == 0
                ? throttleText
                : $"{throttleText}  |  Searched {runCount} run(s), {matchCount} match(es)";
        }

        if (runCount == 0 || latestRunStartTime is null)
            return "Starting...";

        return $"{latestRunStartTime.Value.UtcDateTime:yyyy-MM-dd}  |  " +
               $"Searched {runCount} run(s), {matchCount} match(es)" +
               $" ({fetchCount} fetched, {cacheHits} from cache)" +
               (fetchFailCount > 0 ? $", {fetchFailCount} unreadable" : "") +
               "...";
    }

    [GeneratedRegex("\u001b(?:][^\u0007\u001b]*(?:\u0007|\u001b\\\\)|\\[[0-?]*[ -/]*[@-~]|[@-Z\\\\-_])")]
    private static partial Regex AnsiEscapeRegex();

    internal static string StripAnsiEscapeSequences(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var sanitized = AnsiEscapeRegex().Replace(input, string.Empty);
        var sb = new StringBuilder(sanitized.Length);
        foreach (var c in sanitized)
        {
            if (!char.IsControl(c))
            {
                sb.Append(c);
            }
            else if (c == '\t')
            {
                sb.Append(' ');
            }
        }
        return sb.ToString();
    }

    internal static string BuildSnippet(string content, string searchTerm, int matchIndex = -1)
    {
        var idx = matchIndex >= 0 ? matchIndex : content.IndexOf(searchTerm, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return string.Empty;

        var start  = Math.Max(0, idx - SnippetRadius);
        var end    = Math.Min(content.Length, idx + searchTerm.Length + SnippetRadius);
        var raw    = content[start..end].ReplaceLineEndings(" ");
        var prefix = start > 0 ? "..." : "";
        var suffix = end < content.Length ? "..." : "";
        var snippet = $"{prefix}{raw}{suffix}";
        if (snippet.Length > MaxSnippetLength)
        {
            snippet = $"{snippet.AsSpan(0, MaxSnippetLength)}...";
        }
        return StripAnsiEscapeSequences(snippet);
    }
}
