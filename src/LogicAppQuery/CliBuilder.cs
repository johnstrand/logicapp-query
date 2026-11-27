using System.CommandLine;
using Azure.Core;
using Azure.Identity;
using Spectre.Console;

namespace LogicAppQuery;

/// <summary>
/// Constructs the System.CommandLine root command tree for search, preset management, and resource discovery.
/// </summary>
internal static class CliBuilder
{
    internal static RootCommand BuildRootCommand(
        string? dataDirectory = null,
        IAnsiConsole? console = null,
        TextWriter? jsonOutput = null,
        Func<string?, IArmClient>? armClientFactory = null)
    {
        var activeConsole = console ?? AnsiConsole.Console;
        var activeJsonOutput = jsonOutput ?? Console.Out;
        var presetStore = new PresetStore(dataDirectory);

        var presetOpt = new Option<string?>("--preset", "-p")
        {
            Description = "Named connection preset (mutually exclusive with --subscription and --tenant)"
        };
        var subscriptionOpt = new Option<string?>("--subscription", "-s")
        {
            Description = "Azure subscription ID"
        };
        var tenantOpt = new Option<string?>("--tenant", "-t")
        {
            Description = "Azure tenant ID (required when the subscription belongs to a non-default tenant)"
        };
        var resourceGroupOpt = new Option<string?>("--resource-group", "-g")
        {
            Description = "Resource group name (skips ARM discovery when specified)"
        };
        var appOpt = new Option<string>("--app", "-a")
        {
            Required = true,
            Description = "Logic App Standard site name"
        };
        var workflowOpt = new Option<string>("--workflow", "-w")
        {
            Required = true,
            Description = "Workflow name"
        };
        var searchOpt = new Option<string>("--search", "-q")
        {
            Required = true,
            Description = "Search term to find in trigger inputs"
        };
        var startOpt = new Option<DateTimeOffset?>("--start")
        {
            Description = "Filter: include runs starting on or after this time (ISO 8601, e.g. 2024-01-01)"
        };
        var endOpt = new Option<DateTimeOffset?>("--end")
        {
            Description = "Filter: include runs starting on or before this time (ISO 8601; date-only values use 23:59:59.9999)"
        };
        var noCacheOpt = new Option<bool>("--no-cache")
        {
            Description = "Fetch directly from Azure without reading or writing the local cache"
        };

        var root = new RootCommand("Search Logic App Standard workflow run trigger inputs for a given term.");
        root.Add(presetOpt);
        root.Add(subscriptionOpt);
        root.Add(tenantOpt);
        root.Add(resourceGroupOpt);
        root.Add(appOpt);
        root.Add(workflowOpt);
        root.Add(searchOpt);
        root.Add(startOpt);
        root.Add(endOpt);
        root.Add(noCacheOpt);

        root.SetAction(async (ParseResult result, CancellationToken ct) =>
        {
            var presetName = result.GetValue(presetOpt);
            var subscription = result.GetValue(subscriptionOpt);
            var tenant = result.GetValue(tenantOpt);
            var resourceGroup = result.GetValue(resourceGroupOpt);
            var app = result.GetRequiredValue(appOpt);
            var workflow = result.GetRequiredValue(workflowOpt);
            var search = result.GetRequiredValue(searchOpt);
            var start = result.GetValue(startOpt);
            var end = DateFilters.NormalizeEndDate(
                result.GetValue(endOpt), result.GetResult(endOpt)?.Tokens.Select(token => token.Value).FirstOrDefault());
            var noCache = result.GetValue(noCacheOpt);

            return await RunWithAzureClientAsync(
                presetName,
                subscription,
                tenant,
                presetStore,
                activeConsole,
                armClientFactory,
                suppressCancelBanner: false,
                ct,
                async (armClient, conn, token) =>
                {
                    var command = new SearchCommand(armClient, dataDirectory, activeConsole);
                    await command.ExecuteAsync(
                        conn.SubscriptionId,
                        app,
                        workflow,
                        search,
                        start,
                        end,
                        token,
                        noCache,
                        conn.TenantId,
                        resourceGroup);
                    return 0;
                });
        });

        root.Add(BuildPresetCommand(presetStore, activeConsole, activeJsonOutput));
        root.Add(BuildDiscoverCommand(presetStore, dataDirectory, activeConsole, activeJsonOutput, armClientFactory));

        return root;
    }

    private static Command BuildPresetCommand(
        PresetStore presetStore,
        IAnsiConsole console,
        TextWriter jsonOutput)
    {
        var presetCmd = new Command("preset", "Manage saved Azure connection presets.");

        var nameArg = new Argument<string>("name") { Description = "Preset name" };
        var subOpt = new Option<string>("--subscription", "-s")
        {
            Required = true,
            Description = "Azure subscription ID"
        };
        var tenantOpt = new Option<string?>("--tenant", "-t")
        {
            Description = "Optional Azure tenant ID"
        };

        var addCmd = new Command("add", "Save a new connection preset.");
        addCmd.Add(nameArg);
        addCmd.Add(subOpt);
        addCmd.Add(tenantOpt);
        addCmd.SetAction(async (ParseResult result, CancellationToken ct) =>
        {
            var cmd = new PresetCommand(presetStore, console, jsonOutput);
            return await cmd.AddAsync(
                result.GetRequiredValue(nameArg),
                result.GetRequiredValue(subOpt),
                result.GetValue(tenantOpt),
                ct);
        });

        var listJsonOpt = new Option<bool>("--json") { Description = "Output as JSON" };
        var listCmd = new Command("list", "List all saved connection presets.");
        listCmd.Add(listJsonOpt);
        listCmd.SetAction(async (ParseResult result, CancellationToken ct) =>
        {
            var cmd = new PresetCommand(presetStore, console, jsonOutput);
            return await cmd.ListAsync(result.GetValue(listJsonOpt), ct);
        });

        var viewNameArg = new Argument<string>("name") { Description = "Preset name" };
        var viewJsonOpt = new Option<bool>("--json") { Description = "Output as JSON" };
        var viewCmd = new Command("view", "View details for a saved connection preset.");
        viewCmd.Add(viewNameArg);
        viewCmd.Add(viewJsonOpt);
        viewCmd.SetAction(async (ParseResult result, CancellationToken ct) =>
        {
            var cmd = new PresetCommand(presetStore, console, jsonOutput);
            return await cmd.ViewAsync(
                result.GetRequiredValue(viewNameArg),
                result.GetValue(viewJsonOpt),
                ct);
        });

        var updateNameArg = new Argument<string>("name") { Description = "Preset name" };
        var updateSubOpt = new Option<string?>("--subscription", "-s") { Description = "New Azure subscription ID" };
        var updateTenantOpt = new Option<string?>("--tenant", "-t") { Description = "New Azure tenant ID" };
        var clearTenantOpt = new Option<bool>("--clear-tenant") { Description = "Clear the saved tenant ID" };
        var renameOpt = new Option<string?>("--rename") { Description = "New name for the preset" };
        var updateCmd = new Command("update", "Update an existing connection preset.");
        updateCmd.Add(updateNameArg);
        updateCmd.Add(updateSubOpt);
        updateCmd.Add(updateTenantOpt);
        updateCmd.Add(clearTenantOpt);
        updateCmd.Add(renameOpt);
        updateCmd.SetAction(async (ParseResult result, CancellationToken ct) =>
        {
            var cmd = new PresetCommand(presetStore, console, jsonOutput);
            return await cmd.UpdateAsync(
                result.GetRequiredValue(updateNameArg),
                result.GetValue(updateSubOpt),
                result.GetValue(updateTenantOpt),
                result.GetValue(clearTenantOpt),
                result.GetValue(renameOpt),
                ct);
        });

        var removeNameArg = new Argument<string>("name") { Description = "Preset name" };
        var removeCmd = new Command("remove", "Remove a saved connection preset.");
        removeCmd.Add(removeNameArg);
        removeCmd.SetAction(async (ParseResult result, CancellationToken ct) =>
        {
            var cmd = new PresetCommand(presetStore, console, jsonOutput);
            return await cmd.RemoveAsync(result.GetRequiredValue(removeNameArg), ct);
        });

        presetCmd.Add(addCmd);
        presetCmd.Add(listCmd);
        presetCmd.Add(viewCmd);
        presetCmd.Add(updateCmd);
        presetCmd.Add(removeCmd);

        return presetCmd;
    }

    private static Command BuildDiscoverCommand(
        PresetStore presetStore,
        string? dataDirectory,
        IAnsiConsole console,
        TextWriter jsonOutput,
        Func<string?, IArmClient>? armClientFactory)
    {
        var discoverCmd = new Command("discover", "Discover Logic App Standard sites and workflows in Azure.");

        var appsPresetOpt = new Option<string?>("--preset", "-p") { Description = "Named connection preset" };
        var appsSubOpt = new Option<string?>("--subscription", "-s") { Description = "Azure subscription ID" };
        var appsTenantOpt = new Option<string?>("--tenant", "-t") { Description = "Azure tenant ID" };
        var appsRgOpt = new Option<string?>("--resource-group", "-g") { Description = "Filter by resource group" };
        var appsNoCacheOpt = new Option<bool>("--no-cache") { Description = "Do not write discovered resource groups to the local cache" };
        var appsJsonOpt = new Option<bool>("--json") { Description = "Output as JSON" };

        var appsCmd = new Command("apps", "List Logic App Standard sites in a subscription.");
        appsCmd.Add(appsPresetOpt);
        appsCmd.Add(appsSubOpt);
        appsCmd.Add(appsTenantOpt);
        appsCmd.Add(appsRgOpt);
        appsCmd.Add(appsNoCacheOpt);
        appsCmd.Add(appsJsonOpt);
        appsCmd.SetAction(async (ParseResult result, CancellationToken ct) =>
        {
            var json = result.GetValue(appsJsonOpt);
            return await RunWithAzureClientAsync(
                result.GetValue(appsPresetOpt),
                result.GetValue(appsSubOpt),
                result.GetValue(appsTenantOpt),
                presetStore,
                console,
                armClientFactory,
                suppressCancelBanner: json,
                ct,
                async (armClient, conn, token) =>
                {
                    var cmd = new DiscoverCommand(armClient, dataDirectory, console, jsonOutput);
                    return await cmd.ListAppsAsync(
                        conn.SubscriptionId,
                        conn.TenantId,
                        result.GetValue(appsRgOpt),
                        result.GetValue(appsNoCacheOpt),
                        json,
                        token);
                });
        });

        var wfPresetOpt = new Option<string?>("--preset", "-p") { Description = "Named connection preset" };
        var wfSubOpt = new Option<string?>("--subscription", "-s") { Description = "Azure subscription ID" };
        var wfTenantOpt = new Option<string?>("--tenant", "-t") { Description = "Azure tenant ID" };
        var wfAppOpt = new Option<string>("--app", "-a") { Required = true, Description = "Logic App Standard site name" };
        var wfRgOpt = new Option<string?>("--resource-group", "-g") { Description = "Resource group name (skips ARM discovery when specified)" };
        var wfNoCacheOpt = new Option<bool>("--no-cache") { Description = "Fetch directly without reading or writing the resource group cache" };
        var wfJsonOpt = new Option<bool>("--json") { Description = "Output as JSON" };

        var workflowsCmd = new Command("workflows", "List workflows within a Logic App Standard site.");
        workflowsCmd.Add(wfPresetOpt);
        workflowsCmd.Add(wfSubOpt);
        workflowsCmd.Add(wfTenantOpt);
        workflowsCmd.Add(wfAppOpt);
        workflowsCmd.Add(wfRgOpt);
        workflowsCmd.Add(wfNoCacheOpt);
        workflowsCmd.Add(wfJsonOpt);
        workflowsCmd.SetAction(async (ParseResult result, CancellationToken ct) =>
        {
            var json = result.GetValue(wfJsonOpt);
            return await RunWithAzureClientAsync(
                result.GetValue(wfPresetOpt),
                result.GetValue(wfSubOpt),
                result.GetValue(wfTenantOpt),
                presetStore,
                console,
                armClientFactory,
                suppressCancelBanner: json,
                ct,
                async (armClient, conn, token) =>
                {
                    var cmd = new DiscoverCommand(armClient, dataDirectory, console, jsonOutput);
                    return await cmd.ListWorkflowsAsync(
                        conn.SubscriptionId,
                        conn.TenantId,
                        result.GetRequiredValue(wfAppOpt),
                        result.GetValue(wfRgOpt),
                        result.GetValue(wfNoCacheOpt),
                        json,
                        token);
                });
        });

        discoverCmd.Add(appsCmd);
        discoverCmd.Add(workflowsCmd);

        return discoverCmd;
    }

    private static async Task<int> RunWithAzureClientAsync(
        string? presetName,
        string? subscriptionId,
        string? tenantId,
        PresetStore presetStore,
        IAnsiConsole console,
        Func<string?, IArmClient>? armClientFactory,
        bool suppressCancelBanner,
        CancellationToken ct,
        Func<IArmClient, ResolvedConnection, CancellationToken, Task<int>> action)
    {
        ResolvedConnection conn;
        try
        {
            conn = await ConnectionResolver.ResolveAsync(presetName, subscriptionId, tenantId, presetStore, ct);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
            console.MarkupLine($"[red]Error:[/] {Markup.Escape(SearchCommand.StripAnsiEscapeSequences(ex.Message))}");
            return 1;
        }

        HttpClient? ownedHttp = null;
        IArmClient armClient;
        if (armClientFactory is not null)
        {
            armClient = armClientFactory(conn.TenantId);
        }
        else
        {
            ownedHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
            armClient = new ArmClient(CreateCredential(conn.TenantId), ownedHttp);
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var keyboardTask = Task.CompletedTask;

        try
        {
            if (armClientFactory is null && !Console.IsInputRedirected)
            {
                if (!suppressCancelBanner)
                {
                    console.MarkupLine("[grey]Press Esc or Ctrl+C to cancel.[/]");
                }
                keyboardTask = SearchCancellation.WatchForEscapeAsync(cancellation,
                    () => Console.KeyAvailable ? Console.ReadKey(intercept: true).Key : null);
            }

            return await action(armClient, conn, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            console.MarkupLine("[yellow]Cancelled.[/]");
            return 1;
        }
        catch (Exception ex)
        {
            console.MarkupLine($"[red]Error:[/] {Markup.Escape(SearchCommand.StripAnsiEscapeSequences(ex.Message))}");
            console.WriteException(ex, ExceptionFormats.ShortenEverything);
            return 1;
        }
        finally
        {
            cancellation.Cancel();
            await keyboardTask;
            ownedHttp?.Dispose();
        }
    }

    private static TokenCredential CreateCredential(string? tenantId)
    {
        // Use AzureCliCredential first so 'az login' is always preferred over environment
        // variables or Managed Identity (which DefaultAzureCredential would try first).
        // Fall back to DefaultAzureCredential for CI/CD or other environments.
        var cliOptions = tenantId is not null
            ? new AzureCliCredentialOptions { TenantId = tenantId }
            : new AzureCliCredentialOptions();
        var defaultOptions = tenantId is not null
            ? new DefaultAzureCredentialOptions { TenantId = tenantId }
            : new DefaultAzureCredentialOptions();

        return new ChainedTokenCredential(
            new AzureCliCredential(cliOptions),
            new AzurePowerShellCredential(),
            new DefaultAzureCredential(defaultOptions));
    }
}
