using Spectre.Console;
using System.Net;
using System.Text.Json;

namespace LogicAppQuery;

/// <summary>
/// Handles CLI subcommands for discovering Logic App Standard sites and their workflows.
/// </summary>
internal sealed class DiscoverCommand(
    IArmClient armClient,
    string? cacheDirectory = null,
    IAnsiConsole? ansiConsole = null,
    TextWriter? jsonOutput = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IAnsiConsole _console = ansiConsole ?? AnsiConsole.Console;
    private readonly TextWriter _jsonOutput = jsonOutput ?? Console.Out;
    private readonly object _statusLock = new();

    public async Task<int> ListAppsAsync(
        string subscriptionId,
        string? tenantId,
        string? resourceGroup,
        bool noCache,
        bool json,
        CancellationToken ct)
    {
        var apps = await RunWithStatusAsync("Discovering Logic Apps...", json, async () =>
        {
            var list = new List<LogicAppSite>();
            await foreach (var app in armClient.ListLogicAppsAsync(subscriptionId, resourceGroup, ct))
            {
                list.Add(app);
            }
            list.Sort((a, b) =>
            {
                var nameCmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                return nameCmp != 0 ? nameCmp : StringComparer.OrdinalIgnoreCase.Compare(a.ResourceGroup, b.ResourceGroup);
            });
            return list;
        });

        if (!noCache && apps.Count > 0)
        {
            await using var rgCache = await ResourceGroupCache.LoadAsync(cacheDirectory);
            await rgCache.SetManyAsync(tenantId, subscriptionId, apps.Select(a => (a.Name, a.ResourceGroup)));
        }

        if (json)
        {
            await _jsonOutput.WriteLineAsync(JsonSerializer.Serialize(apps, JsonOptions));
            return 0;
        }

        if (apps.Count == 0)
        {
            _console.MarkupLine("[yellow]No Logic Apps found.[/]");
            return 0;
        }

        var table = new Table()
            .AddColumn("Name")
            .AddColumn("Resource Group")
            .AddColumn("Location");

        foreach (var app in apps)
        {
            table.AddRow(
                Escape(app.Name),
                Escape(app.ResourceGroup),
                string.IsNullOrWhiteSpace(app.Location) ? "-" : Escape(app.Location));
        }

        _console.Write(table);
        _console.MarkupLine($"[grey]Found {apps.Count} Logic App(s).[/]");
        return 0;
    }

    public async Task<int> ListWorkflowsAsync(
        string subscriptionId,
        string? tenantId,
        string appName,
        string? resourceGroup,
        bool noCache,
        bool json,
        CancellationToken ct)
    {
        await using var rgCache = noCache || !string.IsNullOrWhiteSpace(resourceGroup)
            ? null
            : await ResourceGroupCache.LoadAsync(cacheDirectory);

        string resolvedRg;
        bool usedCachedRg = false;
        if (!string.IsNullOrWhiteSpace(resourceGroup))
        {
            resolvedRg = resourceGroup.Trim();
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
            }
            else
            {
                resolvedRg = await RunWithStatusAsync(
                    "Discovering resource group...",
                    json,
                    () => armClient.DiscoverResourceGroupAsync(subscriptionId, appName, ct));

                if (rgCache is not null)
                    await rgCache.SetAsync(tenantId, subscriptionId, appName, resolvedRg);
            }
        }

        IReadOnlyList<WorkflowSummary> workflows;
        try
        {
            workflows = await RunWithStatusAsync(
                "Discovering workflows...",
                json,
                () => armClient.ListWorkflowsAsync(subscriptionId, resolvedRg, appName, ct));
        }
        catch (HttpRequestException ex) when (usedCachedRg && ex.StatusCode == HttpStatusCode.NotFound)
        {
            if (rgCache is not null)
                await rgCache.RemoveAsync(tenantId, subscriptionId, appName);

            var rediscoveredRg = await RunWithStatusAsync(
                "Discovering resource group...",
                json,
                () => armClient.DiscoverResourceGroupAsync(subscriptionId, appName, ct));

            if (rediscoveredRg.Equals(resolvedRg, StringComparison.OrdinalIgnoreCase))
                throw;

            if (rgCache is not null)
                await rgCache.SetAsync(tenantId, subscriptionId, appName, rediscoveredRg);

            if (!json)
            {
                _console.MarkupLine($"[yellow]Cached resource group was stale; rediscovered:[/] [green]{Escape(rediscoveredRg)}[/]");
            }

            workflows = await RunWithStatusAsync(
                "Discovering workflows...",
                json,
                () => armClient.ListWorkflowsAsync(subscriptionId, rediscoveredRg, appName, ct));
        }

        if (json)
        {
            await _jsonOutput.WriteLineAsync(JsonSerializer.Serialize(workflows, JsonOptions));
            return 0;
        }

        if (workflows.Count == 0)
        {
            _console.MarkupLine("[yellow]No workflows found.[/]");
            return 0;
        }

        var table = new Table()
            .AddColumn("Name")
            .AddColumn("Kind")
            .AddColumn("State");

        foreach (var wf in workflows)
        {
            table.AddRow(
                Escape(wf.Name),
                string.IsNullOrWhiteSpace(wf.Kind) ? "-" : Escape(wf.Kind),
                string.IsNullOrWhiteSpace(wf.State) ? "-" : Escape(wf.State));
        }

        _console.Write(table);
        _console.MarkupLine($"[grey]Found {workflows.Count} workflow(s).[/]");
        return 0;
    }

    private async Task<T> RunWithStatusAsync<T>(string baseStatus, bool json, Func<Task<T>> action)
    {
        if (json)
            return await action();

        StatusContext? activeStatus = null;
        var activeThrottles = new Dictionary<string, (int Count, DateTimeOffset RetryAt, DateTimeOffset LastLogged)>(StringComparer.OrdinalIgnoreCase);
        Timer? timer = null;

        void RefreshLocked()
        {
            if (activeStatus is null)
                return;

            if (activeThrottles.Count == 0)
            {
                activeStatus.Status(baseStatus);
                return;
            }

            string? host = null;
            var maxRetryAt = DateTimeOffset.MinValue;
            foreach (var kvp in activeThrottles)
            {
                if (host is null || kvp.Value.RetryAt > maxRetryAt)
                {
                    host = kvp.Key;
                    maxRetryAt = kvp.Value.RetryAt;
                }
            }

            var remaining = maxRetryAt - DateTimeOffset.UtcNow;
            activeStatus.Status($"{baseStatus}  |  [yellow]HTTP 429 ({Escape(host!)}), {SearchCommand.FormatRemaining(remaining)}[/]");
        }

        void OnThrottle(ThrottleEvent ev)
        {
            lock (_statusLock)
            {
                if (ev.IsWaiting)
                {
                    activeThrottles.TryGetValue(ev.Host, out var entry);
                    var isNew = entry.Count == 0;
                    entry.Count++;
                    if (ev.RetryAt > entry.RetryAt)
                        entry.RetryAt = ev.RetryAt;

                    if (!_console.Profile.Capabilities.Interactive)
                    {
                        if (isNew || entry.RetryAt - entry.LastLogged > TimeSpan.FromSeconds(1))
                        {
                            entry.LastLogged = entry.RetryAt;
                            _console.MarkupLine(
                                $"[yellow]Rate limited:[/] HTTP 429 from {Escape(ev.Host)}. Waiting {SearchCommand.FormatDelay(ev.Delay)} before retrying.");
                        }
                    }
                    else if (activeStatus is not null)
                    {
                        timer ??= new Timer(_ =>
                        {
                            lock (_statusLock)
                            {
                                if (activeStatus is not null && activeThrottles.Count > 0)
                                    RefreshLocked();
                            }
                        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
                        RefreshLocked();
                    }

                    activeThrottles[ev.Host] = entry;
                }
                else if (activeThrottles.TryGetValue(ev.Host, out var entry))
                {
                    entry.Count--;
                    if (entry.Count <= 0)
                        activeThrottles.Remove(ev.Host);
                    else
                        activeThrottles[ev.Host] = entry;

                    if (activeThrottles.Count == 0)
                    {
                        timer?.Dispose();
                        timer = null;
                    }

                    if (activeStatus is not null && _console.Profile.Capabilities.Interactive)
                        RefreshLocked();
                }
            }
        }

        armClient.ThrottleStatusChanged += OnThrottle;
        try
        {
            return await _console.Status()
                .Spinner(Spinner.Known.Dots)
                .StartAsync(baseStatus, async ctx =>
                {
                    lock (_statusLock)
                    {
                        activeStatus = ctx;
                        RefreshLocked();
                    }

                    try
                    {
                        return await action();
                    }
                    finally
                    {
                        lock (_statusLock)
                        {
                            activeStatus = null;
                            timer?.Dispose();
                            timer = null;
                        }
                    }
                });
        }
        finally
        {
            armClient.ThrottleStatusChanged -= OnThrottle;
            lock (_statusLock)
            {
                timer?.Dispose();
                timer = null;
            }
        }
    }

    private static string Escape(string value) =>
        Markup.Escape(SearchCommand.StripAnsiEscapeSequences(value));
}
