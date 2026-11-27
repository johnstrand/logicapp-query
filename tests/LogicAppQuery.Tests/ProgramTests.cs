using System;
using System.CommandLine;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Spectre.Console.Testing;
using Xunit;

namespace LogicAppQuery.Tests;

public class ProgramTests
{
    [Theory]
    [InlineData("2026-10-16", "2026-10-16T23:59:59.9999000+00:00")]
    [InlineData("2024-02-29", "2024-02-29T23:59:59.9999000+00:00")]
    [InlineData("9999-12-31", "9999-12-31T23:59:59.9999000+00:00")]
    [InlineData("2026-10-16T00:00:00Z", "2026-10-16T00:00:00.0000000+00:00")]
    [InlineData("2026-10-16T12:30:00.1234567+02:00", "2026-10-16T12:30:00.1234567+02:00")]
    public void NormalizeEndDate_OnlyDateInputUsesEndOfDay(string input, string expected)
    {
        var parsed = DateTimeOffset.Parse(input, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal);

        var end = DateFilters.NormalizeEndDate(parsed, input);

        Assert.Equal(expected, end?.ToString("O"));
    }

    [Fact]
    public void NormalizeEndDate_NoEnd_RemainsNull()
    {
        Assert.Null(DateFilters.NormalizeEndDate(null, null));
    }

    [Fact]
    public void NormalizeEndDate_DateOnly_PreservesParsedOffset()
    {
        var parsed = new DateTimeOffset(2026, 10, 16, 0, 0, 0, TimeSpan.FromHours(2));

        var end = DateFilters.NormalizeEndDate(parsed, "2026-10-16");

        Assert.Equal("2026-10-16T23:59:59.9999000+02:00", end?.ToString("O"));
    }

    [Fact]
    public async Task Program_Main_WithHelpArgs_ReturnsZero()
    {
        var assembly = typeof(SearchCommand).Assembly;
        var entryPoint = assembly.EntryPoint;

        var result = entryPoint!.Invoke(null, new object[] { new[] { "--help" } });

        if (result is Task<int> task)
        {
            var code = await task;
            Assert.Equal(0, code);
        }
        else if (result is int code)
        {
            Assert.Equal(0, code);
        }
    }

    [Fact]
    public async Task Program_Main_WithMissingArgs_ReturnsNonZero()
    {
        var assembly = typeof(SearchCommand).Assembly;
        var entryPoint = assembly.EntryPoint;

        var result = entryPoint!.Invoke(null, new object[] { Array.Empty<string>() });

        if (result is Task<int> task)
        {
            var code = await task;
            Assert.NotEqual(0, code);
        }
        else if (result is int code)
        {
            Assert.NotEqual(0, code);
        }
    }

    private sealed class StubArmClient : IArmClient
    {
        public string? LastSubscriptionId { get; private set; }
        public string? LastResourceGroup { get; private set; }
        public Exception? ExceptionOnListApps { get; set; }

        public Task<string> DiscoverResourceGroupAsync(string subscriptionId, string appName, CancellationToken ct)
        {
            LastSubscriptionId = subscriptionId;
            return Task.FromResult("discovered-rg");
        }

        public async IAsyncEnumerable<WorkflowRun> ListRunsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, DateTimeOffset? start, DateTimeOffset? end, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            LastSubscriptionId = subscriptionId;
            LastResourceGroup = resourceGroup;
            yield break;
        }

        public async IAsyncEnumerable<WorkflowAction> ListActionsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, string runName, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            yield break;
        }

        public Task<string?> FetchContentAsync(ContentLink link, CancellationToken ct) => Task.FromResult<string?>(null);

        public async IAsyncEnumerable<LogicAppSite> ListLogicAppsAsync(string subscriptionId, string? resourceGroup, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            if (ExceptionOnListApps is not null)
                throw ExceptionOnListApps;

            LastSubscriptionId = subscriptionId;
            LastResourceGroup = resourceGroup;
            yield return new LogicAppSite("app-one", resourceGroup ?? "rg-one", "westeurope");
            await Task.CompletedTask;
        }

        public Task<IReadOnlyList<WorkflowSummary>> ListWorkflowsAsync(string subscriptionId, string resourceGroup, string appName, CancellationToken ct = default)
        {
            LastSubscriptionId = subscriptionId;
            LastResourceGroup = resourceGroup;
            return Task.FromResult<IReadOnlyList<WorkflowSummary>>([new WorkflowSummary("flow-one", "Stateful", "Enabled")]);
        }
    }

    [Fact]
    public async Task CliBuilder_PresetDiscoverAndSearch_RoutesAndValidatesOptions()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"LogicAppQuery_CliTests_{Guid.NewGuid():N}");
        try
        {
            var console = new TestConsole();
            console.Profile.Capabilities.Interactive = false;
            var jsonWriter = new StringWriter();
            var stubArm = new StubArmClient();
            string? capturedFactoryTenant = null;

            var root = CliBuilder.BuildRootCommand(dir, console, jsonWriter, tenant =>
            {
                capturedFactoryTenant = tenant;
                return stubArm;
            });

            // 1. Add preset (subcommands must not require root's --app/--workflow/--search)
            Assert.Equal(0, await root.Parse(["preset", "add", "prod", "-s", "sub-prod", "-t", "tenant-prod"]).InvokeAsync());
            Assert.Contains("added", console.Output);

            // 2. View preset
            Assert.Equal(0, await root.Parse(["preset", "view", "prod"]).InvokeAsync());
            Assert.Contains("sub-prod", console.Output);

            // 3. Discover apps with preset + --json
            Assert.Equal(0, await root.Parse(["discover", "apps", "-p", "prod", "-g", "rg-filter", "--json"]).InvokeAsync());
            Assert.Equal("tenant-prod", capturedFactoryTenant);
            Assert.Equal("sub-prod", stubArm.LastSubscriptionId);
            Assert.Equal("rg-filter", stubArm.LastResourceGroup);
            using (var doc = JsonDocument.Parse(jsonWriter.ToString()))
            {
                Assert.Equal("app-one", doc.RootElement[0].GetProperty("name").GetString());
            }

            // 4. Discover workflows with preset
            Assert.Equal(0, await root.Parse(["discover", "workflows", "--preset", "prod", "-a", "app-one"]).InvokeAsync());
            Assert.Contains("flow-one", console.Output);

            // 5. Root search with preset + explicit -g
            Assert.Equal(0, await root.Parse(["-p", "prod", "-g", "explicit-rg", "-a", "app-one", "-w", "flow-one", "-q", "needle"]).InvokeAsync());
            Assert.Equal("explicit-rg", stubArm.LastResourceGroup);

            // 6. Reject --preset combined with --subscription or --tenant
            Assert.Equal(1, await root.Parse(["-p", "prod", "-s", "other", "-a", "app-one", "-w", "flow-one", "-q", "needle"]).InvokeAsync());
            Assert.Contains("cannot be combined", console.Output);

            // 7. Reject missing both --preset and --subscription
            Assert.Equal(1, await root.Parse(["discover", "apps"]).InvokeAsync());
            Assert.Contains("Either --preset or --subscription is required.", console.Output);

            // 8. Update and remove preset
            Assert.Equal(0, await root.Parse(["preset", "update", "prod", "--clear-tenant", "--rename", "prod2"]).InvokeAsync());
            Assert.Equal(0, await root.Parse(["preset", "list"]).InvokeAsync());
            Assert.Contains("prod2", console.Output);
            Assert.Equal(0, await root.Parse(["preset", "remove", "prod2"]).InvokeAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task CliBuilder_CancellationAndUnexpectedException_ReturnOneWithCleanMessage()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"LogicAppQuery_CliErrTests_{Guid.NewGuid():N}");
        try
        {
            var console = new TestConsole();
            console.Profile.Capabilities.Interactive = false;
            var stubArm = new StubArmClient();

            var root = CliBuilder.BuildRootCommand(dir, console, new StringWriter(), _ => stubArm);

            stubArm.ExceptionOnListApps = new OperationCanceledException();
            Assert.Equal(1, await root.Parse(["discover", "apps", "-s", "sub-1"]).InvokeAsync());
            Assert.Contains("Cancelled.", console.Output);

            stubArm.ExceptionOnListApps = new InvalidOperationException("boom");
            Assert.Equal(1, await root.Parse(["discover", "apps", "-s", "sub-1"]).InvokeAsync());
            Assert.Contains("Error: boom", console.Output);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
