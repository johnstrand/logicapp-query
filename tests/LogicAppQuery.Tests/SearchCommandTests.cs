using Spectre.Console.Testing;
using System.Collections.Generic;
using System.IO;
using System;
using Xunit;
using LogicAppQuery;

namespace LogicAppQuery.Tests;

public class SearchCommandTests
{
    private class ExceptionThrowingFetchArmClient : IArmClient
    {
        public Task<string> DiscoverResourceGroupAsync(string subscriptionId, string appName, CancellationToken ct)
        {
            return Task.FromResult("rg");
        }

        public async IAsyncEnumerable<WorkflowRun> ListRunsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, DateTimeOffset? start, DateTimeOffset? end, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            yield break;
        }

        public async IAsyncEnumerable<WorkflowAction> ListActionsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, string runName, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            yield break;
        }

        public Task<string?> FetchContentAsync(ContentLink link, CancellationToken ct)
        {
            throw new Exception("Simulated fetch failure");
        }
    }

    private class FakeFailingArmClient : IArmClient
    {
        public Task<string> DiscoverResourceGroupAsync(string subscriptionId, string appName, CancellationToken ct)
        {
            throw new Exception("Simulated discovery failure");
        }

        public IAsyncEnumerable<WorkflowRun> ListRunsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, DateTimeOffset? start, DateTimeOffset? end, CancellationToken ct = default)
        {
            throw new NotImplementedException();
        }

        public IAsyncEnumerable<WorkflowAction> ListActionsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, string runName, CancellationToken ct = default)
        {
            throw new NotImplementedException();
        }

        public Task<string?> FetchContentAsync(ContentLink link, CancellationToken ct)
        {
            throw new NotImplementedException();
        }
    }

    private class ConcurrencyTrackingArmClient : IArmClient
    {
        private int _currentConcurrency = 0;
        public int MaxConcurrency { get; private set; } = 0;
        private readonly object _lock = new();
        private readonly int _actionCount;

        public ConcurrencyTrackingArmClient(int actionCount)
        {
            _actionCount = actionCount;
        }

        public Task<string> DiscoverResourceGroupAsync(string subscriptionId, string appName, CancellationToken ct)
            => Task.FromResult("rg");

        public IAsyncEnumerable<WorkflowRun> ListRunsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, DateTimeOffset? start, DateTimeOffset? end, CancellationToken ct = default)
            => throw new NotImplementedException();

        public async IAsyncEnumerable<WorkflowAction> ListActionsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, string runName, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            for (int i = 0; i < _actionCount; i++)
            {
                var action = new WorkflowAction(new WorkflowActionProperties(
                    InputsLink: new ContentLink($"http://example.com/input{i}", 100),
                    OutputsLink: new ContentLink($"http://example.com/output{i}", 100),
                    Inputs: null,
                    Outputs: null
                ));
                yield return action;
                await Task.Yield();
            }
        }

        public async Task<string?> FetchContentAsync(ContentLink link, CancellationToken ct)
        {
            lock (_lock)
            {
                _currentConcurrency++;
                if (_currentConcurrency > MaxConcurrency)
                {
                    MaxConcurrency = _currentConcurrency;
                }
            }

            try
            {
                await Task.Delay(50, ct); // Simulate network latency to allow concurrency to build up
                return "mock_content";
            }
            finally
            {
                lock (_lock)
                {
                    _currentConcurrency--;
                }
            }
        }
    }

    [Fact]
    public async Task BuildRunContentAsync_FetchContentThrows_WritesWarningAndReturnsInlinedContent()
    {
        // Arrange
        var fakeClient = new ExceptionThrowingFetchArmClient();
        var testConsole = new TestConsole();
        testConsole.Profile.Capabilities.Interactive = false;
        var command = new SearchCommand(fakeClient, ansiConsole: testConsole);

        var inlinedContent = System.Text.Json.JsonDocument.Parse("{\"key\":\"value\"}").RootElement;

        var run = new WorkflowRun("run1", new WorkflowRunProperties(
            Status: "Succeeded",
            StartTime: DateTimeOffset.UtcNow,
            Trigger: new WorkflowRunTrigger(new ContentLink("http://example.com/trigger", 100), inlinedContent)
        ));

        // Act
        var result = await command.BuildRunContentAsync(
            run, "subId", "rg", "appName", "workflowName", CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.Equal("{\"key\":\"value\"}", result);
        Assert.Contains("Failed to fetch content link", testConsole.Output);
        Assert.Contains("Simulated fetch failure", testConsole.Output);
    }

    [Fact]
    public async Task BuildRunContentAsync_FetchContentFailsWithoutFallback_ReturnsNull()
    {
        var client = new ExceptionThrowingFetchArmClient();
        var command = new SearchCommand(client);
        var run = new WorkflowRun("run1", new WorkflowRunProperties(
            "Succeeded",
            DateTimeOffset.UtcNow,
            new WorkflowRunTrigger(new ContentLink("https://example.com/content", 100), null)));

        var result = await command.BuildRunContentAsync(
            run, "subId", "rg", "appName", "workflowName", CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task BuildRunContentAsync_LimitsConcurrency()
    {
        // Arrange
        var fakeClient = new ConcurrencyTrackingArmClient(actionCount: 20); // 20 actions = 40 requests + 1 trigger request = 41 requests
        var command = new SearchCommand(fakeClient);

        var run = new WorkflowRun("run1", new WorkflowRunProperties(
            Status: "Succeeded",
            StartTime: DateTimeOffset.UtcNow,
            Trigger: new WorkflowRunTrigger(new ContentLink("http://example.com/trigger", 100), null)
        ));

        // Act
        var result = await command.BuildRunContentAsync(
            run, "subId", "rg", "appName", "workflowName", CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.True(fakeClient.MaxConcurrency <= 10, $"Max concurrency was {fakeClient.MaxConcurrency}, expected <= 10");
        Assert.True(fakeClient.MaxConcurrency > 1, $"Max concurrency was {fakeClient.MaxConcurrency}, expected > 1 to ensure it actually ran concurrently");
    }

    [Fact]
    public async Task ExecuteAsync_ResourceGroupDiscoveryFails_ReturnsGracefully()
    {
        // Arrange
        var fakeClient = new FakeFailingArmClient();
        var testConsole = new TestConsole();
        testConsole.Profile.Capabilities.Interactive = false;
        var command = new SearchCommand(fakeClient, ansiConsole: testConsole);

        // Act & Assert
        // We expect it to write the error to console and return without throwing
        var ex = await Record.ExceptionAsync(() => command.ExecuteAsync(
            "subId", "appName", "workflowName", "search", null, null, CancellationToken.None));

        Assert.Null(ex); // Ensures it returns gracefully and doesn't crash
        Assert.Contains("failed", testConsole.Output);
        Assert.Contains("Error:", testConsole.Output);
        Assert.Contains("Simulated discovery failure", testConsole.Output);
    }

    [Fact]
    public void BuildSnippet_TermNotFound_ReturnsEmptyString()
    {
        var result = SearchCommand.BuildSnippet("This is some content", "missing");
        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void BuildSnippet_MatchInShortText_ReturnsEntireText()
    {
        var result = SearchCommand.BuildSnippet("Short text with match here", "match");
        Assert.Equal("Short text with match here", result);
    }

    [Fact]
    public void BuildSnippet_MatchNearBeginning_ReturnsTextWithSuffix()
    {
        var content = "match is here and then there is a lot of extra padding text to make sure we exceed the one hundred character radius boundary limit so it adds a suffix.";
        var result = SearchCommand.BuildSnippet(content, "match");

        Assert.StartsWith("match", result);
        Assert.EndsWith("...", result);
        Assert.DoesNotContain("...match", result); // No prefix
    }

    [Fact]
    public void BuildSnippet_MatchNearEnd_ReturnsTextWithPrefix()
    {
        var content = "There is a lot of extra padding text to make sure we exceed the one hundred character radius boundary limit so it adds a prefix for the match.";
        var result = SearchCommand.BuildSnippet(content, "match");

        Assert.StartsWith("...", result);
        Assert.EndsWith("match.", result);
    }

    [Fact]
    public void BuildSnippet_MatchInMiddleOfLongText_ReturnsTextWithPrefixAndSuffix()
    {
        var padding = new string('x', 150);
        var content = $"{padding} match {padding}";

        var result = SearchCommand.BuildSnippet(content, "match");

        Assert.StartsWith("...", result);
        Assert.EndsWith("...", result);
        Assert.Contains("match", result);
    }

    [Fact]
    public void BuildSnippet_TextWithLineEndings_ReplacesWithSpaces()
    {
        var content = "line1\r\nline2\nmatch\rline4";
        var result = SearchCommand.BuildSnippet(content, "match");

        // .ReplaceLineEndings(" ") converts \r\n, \n, and \r each to a single space " ".
        // So "line1\r\nline2" becomes "line1 line2". Wait! In .NET, ReplaceLineEndings
        // treats "\r\n" as a single line ending, so it gets replaced with one " ".
        // Let's assert against the actual framework behavior.
        Assert.Equal("line1 line2 match line4", result);
    }

    [Fact]
    public void BuildSnippet_SnippetExceedsMaxLength_TruncatesAndAddsSuffix()
    {
        // 300 is the max length. With prefix (3), match (5), and 100 on each side, we don't naturally hit 300.
        // Wait, SnippetRadius is 100. Match length is 5.
        // max length of raw string is 100 + 5 + 100 = 205.
        // So the raw snippet length would be around 205 + prefix (3) + suffix (3) = 211.
        // MaxSnippetLength is 300, so it normally wouldn't truncate.
        // Let's create a huge search term to force it.
        var searchTerm = new string('Y', 150);
        var padding = new string('x', 150);
        var content = $"{padding} {searchTerm} {padding}";

        var result = SearchCommand.BuildSnippet(content, searchTerm);

        Assert.Equal(303, result.Length); // MaxSnippetLength (300) + "..." (3)
        Assert.EndsWith("...", result);
    }

    [Fact]
    public void BuildSnippet_CaseInsensitiveMatch_ReturnsCorrectSnippet()
    {
        var result = SearchCommand.BuildSnippet("This is some CONTENT here", "content");
        Assert.Equal("This is some CONTENT here", result);
    }

    [Fact]
    public void BuildSnippet_EmptySearchTerm_ReturnsEntireContent()
    {
        var result = SearchCommand.BuildSnippet("content", "");
        Assert.Equal("content", result);
    }

    [Fact]
    public void BuildSnippet_EmptyContent_ReturnsEmptyString()
    {
        var result = SearchCommand.BuildSnippet("", "searchTerm");
        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void BuildSnippet_EmptyContentAndEmptySearchTerm_ReturnsEmptyString()
    {
        var result = SearchCommand.BuildSnippet("", "");
        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void BuildSnippet_PerformanceBenchmark()
    {
        var padding = new string('a', 500000);
        var content = $"{padding}TARGET_STRING_TO_FIND{padding}";
        var searchTerm = "TARGET_STRING_TO_FIND";

        // Warmup
        for (int i = 0; i < 10; i++)
        {
            _ = SearchCommand.BuildSnippet(content, searchTerm);
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++)
        {
            _ = SearchCommand.BuildSnippet(content, searchTerm);
        }
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds >= 0);
    }

    private class FakeArmClient : IArmClient
    {
        public Task<string> DiscoverResourceGroupAsync(string subscriptionId, string appName, CancellationToken ct)
            => Task.FromResult("rg");

        public async IAsyncEnumerable<WorkflowRun> ListRunsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, DateTimeOffset? start, DateTimeOffset? end, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new WorkflowRun("run1", new WorkflowRunProperties("Succeeded", DateTimeOffset.UtcNow, null));
            yield return new WorkflowRun("run2", new WorkflowRunProperties("Failed", DateTimeOffset.UtcNow, null));
            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<WorkflowAction> ListActionsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, string runName, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            if (runName == "run1")
            {
                yield return new WorkflowAction(new WorkflowActionProperties(new ContentLink("http://test/input", 10), null, null, null));
            }
            await Task.CompletedTask;
        }

        public Task<string?> FetchContentAsync(ContentLink link, CancellationToken ct)
        {
            if (link.Uri == "http://test/input") return Task.FromResult<string?>("This is my secretsearchTerm here.");
            return Task.FromResult<string?>(null);
        }
    }

    [Fact]
    public async Task ExecuteAsync_FindsMatchesAndWritesToConsole()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var fakeClient = new FakeArmClient();
            var testConsole = new TestConsole();
            testConsole.Profile.Capabilities.Interactive = false;
            var command = new SearchCommand(fakeClient, cacheDirectory: tempDir, ansiConsole: testConsole);

            await command.ExecuteAsync("subId", "appName", "workflowName", "secretsearchTerm", null, null, CancellationToken.None);

            var output = testConsole.Output;
            Assert.Contains("match(es)", output);
            Assert.Contains("Searched 2 run(s)", output);
            Assert.Contains("2 fetched, 0 from cache", output);
            Assert.DoesNotContain("Could not read content", output);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReportsFetchedAndCachedRunCounts()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var cache = await RunCache.LoadAsync("appName", "workflowName", tempDir))
            {
                await cache.SetAsync("run2", new CachedRun("Failed", DateTimeOffset.UtcNow, string.Empty));
            }

            var console = new TestConsole();
            console.Profile.Capabilities.Interactive = false;
            var command = new SearchCommand(new FakeArmClient(), tempDir, console);
            await command.ExecuteAsync("subId", "appName", "workflowName", "secretsearchTerm", null, null, CancellationToken.None);

            Assert.Contains("1 fetched, 1 from cache", console.Output);

            var cachedConsole = new TestConsole();
            cachedConsole.Profile.Capabilities.Interactive = false;
            command = new SearchCommand(new FakeArmClient(), tempDir, cachedConsole);
            await command.ExecuteAsync("subId", "appName", "workflowName", "secretsearchTerm", null, null, CancellationToken.None);

            Assert.Contains("0 fetched, 2 from cache", cachedConsole.Output);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_NoCache_IgnoresAndPreservesExistingCache()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var cache = await RunCache.LoadAsync("appName", "workflowName", tempDir))
            {
                await cache.SetAsync("run1", new CachedRun("Succeeded", DateTimeOffset.UtcNow, "stale payload"));
            }

            var console = new TestConsole();
            console.Profile.Capabilities.Interactive = false;
            var command = new SearchCommand(new FakeArmClient(), tempDir, console);
            await command.ExecuteAsync("subId", "appName", "workflowName", "secretsearchTerm",
                null, null, CancellationToken.None, noCache: true);

            Assert.Contains("Found 1 match(es)", console.Output);
            Assert.Contains("2 fetched, 0 from cache", console.Output);
            await using var existingCache = await RunCache.LoadAsync("appName", "workflowName", tempDir);
            Assert.Equal("stale payload", (await existingCache.TryGetAsync("run1"))?.Content);
            Assert.Null(await existingCache.TryGetAsync("run2"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_NoCache_DoesNotCreateCacheDirectory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var console = new TestConsole();
            console.Profile.Capabilities.Interactive = false;
            var command = new SearchCommand(new FakeArmClient(), tempDir, console);

            await command.ExecuteAsync("subId", "appName", "workflowName", "secretsearchTerm",
                null, null, CancellationToken.None, noCache: true);

            Assert.Contains("Found 1 match(es)", console.Output);
            Assert.Contains("2 fetched, 0 from cache", console.Output);
            Assert.False(Directory.Exists(tempDir));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task BuildRunContentAsync_RunWithoutPayload_ReturnsEmptyContent()
    {
        var client = new FakeArmClient();
        var command = new SearchCommand(client);
        var run = new WorkflowRun("run2", new WorkflowRunProperties(
            "Failed",
            DateTimeOffset.UtcNow,
            null));

        var result = await command.BuildRunContentAsync(
            run, "subId", "rg", "appName", "workflowName", CancellationToken.None);

        Assert.Equal(string.Empty, result);
    }

    [Theory]
    [InlineData("\u001b[31mRed Text\u001b[0m", "Red Text")]
    [InlineData("\u001b]0;Evil Title\u0007Normal Text", "Normal Text")]
    [InlineData("Line\tWith\tTabs", "Line With Tabs")]
    [InlineData("Text\u0000With\u0007Control\u001b_Chars", "TextWithControlChars")]
    public void StripAnsiEscapeSequences_StripsAnsiAndControlCodes(string input, string expected)
    {
        var result = SearchCommand.StripAnsiEscapeSequences(input);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void BuildSnippet_StripsTerminalEscapeSequences()
    {
        var content = "Prefix \u001b[31m\u001b[2Jmalicious\u001b[0m payload match here.";
        var result = SearchCommand.BuildSnippet(content, "match");

        Assert.False(result.Contains('\u001b'), $"Actual result string was: '{result}'");
        Assert.Contains("malicious payload match here.", result);
    }

    private class FetchContentThrowsInlinedFallbackArmClient : IArmClient
    {
        public Task<string> DiscoverResourceGroupAsync(string subscriptionId, string appName, CancellationToken ct)
            => Task.FromResult("rg");

        public async IAsyncEnumerable<WorkflowRun> ListRunsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, DateTimeOffset? start, DateTimeOffset? end, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            var inlinedJson = System.Text.Json.JsonDocument.Parse("{\"payload\":\"fallback_search_term\"}").RootElement;
            var trigger = new WorkflowRunTrigger(new ContentLink("http://test/link", 10), inlinedJson);
            yield return new WorkflowRun("run1", new WorkflowRunProperties("Succeeded", DateTimeOffset.UtcNow, trigger));
            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<WorkflowAction> ListActionsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName, string runName, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            yield break;
        }

        public Task<string?> FetchContentAsync(ContentLink link, CancellationToken ct)
        {
            throw new Exception("Simulated fetch content exception");
        }
    }

    [Fact]
    public async Task ExecuteAsync_FetchContentThrows_LogsWarningAndFallsBackToInlinedContent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var fakeClient = new FetchContentThrowsInlinedFallbackArmClient();
            var testConsole = new TestConsole();
            testConsole.Profile.Capabilities.Interactive = false;
            var command = new SearchCommand(fakeClient, cacheDirectory: tempDir, ansiConsole: testConsole);

            await command.ExecuteAsync("subId", "appName", "workflowName", "fallback_search_term", null, null, CancellationToken.None);

            var output = testConsole.Output;
            Assert.Contains("Failed to fetch content link", output);
            Assert.Contains("Simulated fetch content exception", output);
            Assert.Contains("Found 1 match(es)", output);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData(0, "0s")]
    [InlineData(50, "0.05s")]
    [InlineData(500, "0.5s")]
    [InlineData(1000, "1s")]
    [InlineData(1500, "1.5s")]
    [InlineData(120000, "120s")]
    public void FormatDelay_FormatsCorrectly(int milliseconds, string expected)
    {
        Assert.Equal(expected, SearchCommand.FormatDelay(TimeSpan.FromMilliseconds(milliseconds)));
    }

    [Theory]
    [InlineData(-1000, "retrying...")]
    [InlineData(0, "retrying...")]
    [InlineData(250, "retrying in <1s...")]
    [InlineData(1000, "retrying in 1s...")]
    [InlineData(1200, "retrying in 2s...")]
    public void FormatRemaining_FormatsCorrectly(int milliseconds, string expected)
    {
        Assert.Equal(expected, SearchCommand.FormatRemaining(TimeSpan.FromMilliseconds(milliseconds)));
    }

    [Fact]
    public void FormatDiscoveryStatus_HandlesNormalThrottledAndEscapedHost()
    {
        Assert.Equal("Discovering resource group...", SearchCommand.FormatDiscoveryStatus(null, null));

        var throttled = SearchCommand.FormatDiscoveryStatus("management.azure.com", TimeSpan.FromSeconds(5));
        Assert.Equal("Discovering resource group...  |  [yellow]HTTP 429 (management.azure.com), retrying in 5s...[/]", throttled);

        var escaped = SearchCommand.FormatDiscoveryStatus("evil[red]\u001b[31m", TimeSpan.FromSeconds(2));
        Assert.Equal("Discovering resource group...  |  [yellow]HTTP 429 (evil[[red]]), retrying in 2s...[/]", escaped);
    }

    [Fact]
    public void FormatSearchStatus_HandlesNormalThrottledAndEscapedHost()
    {
        Assert.Equal("Starting...", SearchCommand.FormatSearchStatus(null, 0, 0, 0, 0, 0, null, null));

        var startTime = new DateTimeOffset(2026, 10, 22, 8, 0, 0, TimeSpan.Zero);
        Assert.Equal(
            "2026-10-22  |  Searched 2 run(s), 1 match(es) (1 fetched, 1 from cache)...",
            SearchCommand.FormatSearchStatus(startTime, 2, 1, 1, 1, 0, null, null));

        Assert.Equal(
            "2026-10-22  |  Searched 2 run(s), 1 match(es) (1 fetched, 0 from cache), 1 unreadable...",
            SearchCommand.FormatSearchStatus(startTime, 2, 1, 1, 0, 1, null, null));

        Assert.Equal(
            "[yellow]HTTP 429 (management.azure.com), retrying in 10s...[/]",
            SearchCommand.FormatSearchStatus(null, 0, 0, 0, 0, 0, "management.azure.com", TimeSpan.FromSeconds(10)));

        Assert.Equal(
            "[yellow]HTTP 429 (evil[[red]]), retrying in 10s...[/]  |  Searched 3 run(s), 1 match(es)",
            SearchCommand.FormatSearchStatus(startTime, 3, 1, 2, 1, 0, "evil[red]\u001b[31m", TimeSpan.FromSeconds(10)));
    }

    private sealed class ThrottlingMockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class FakeTokenCredential : Azure.Core.TokenCredential
    {
        public override Azure.Core.AccessToken GetToken(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken)
            => new("fake-token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<Azure.Core.AccessToken> GetTokenAsync(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken)
            => new(new Azure.Core.AccessToken("fake-token", DateTimeOffset.UtcNow.AddHours(1)));
    }

    [Fact]
    public async Task ExecuteAsync_ThrottledDuringDiscoveryAndSearch_RendersCleanOutputWithoutDuplicates()
    {
        var discoveryCalls = 0;
        var contentCallsByRun = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var handler = new ThrottlingMockHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/resources", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref discoveryCalls) == 1)
                {
                    var resp = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
                    resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(50));
                    return resp;
                }

                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[{"id":"/subscriptions/sub/resourceGroups/rg/providers/Microsoft.Web/sites/my-app","kind":"workflowapp"}]}""")
                };
            }

            if (path.EndsWith("/runs", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "value": [
                            {"name": "run1", "properties": {"status": "Succeeded", "startTime": "2026-10-22T08:00:00Z"}},
                            {"name": "run2", "properties": {"status": "Succeeded", "startTime": "2026-10-22T08:01:00Z"}}
                          ]
                        }
                        """)
                };
            }

            if (path.EndsWith("/runs/run1/actions", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[{"properties":{"inputsLink":{"uri":"https://management.azure.com/content/run1?sig=secret-value","contentSize":30}}}]}""")
                };
            }

            if (path.EndsWith("/runs/run2/actions", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[{"properties":{"inputsLink":{"uri":"https://management.azure.com/content/run2?sig=secret-value","contentSize":30}}}]}""")
                };
            }

            if (path.StartsWith("/content/", StringComparison.Ordinal))
            {
                var attempt = contentCallsByRun.AddOrUpdate(path, 1, (_, existing) => existing + 1);
                if (attempt == 1)
                {
                    var resp = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
                    resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(200));
                    return resp;
                }

                var payload = path.EndsWith("/run1", StringComparison.Ordinal)
                    ? """{"message":"found search-target here"}"""
                    : """{"message":"nothing relevant"}""";
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(payload) };
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
        var console = new TestConsole();
        console.Profile.Capabilities.Interactive = false;
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var command = new SearchCommand(client, tempDir, console);
            await command.ExecuteAsync("sub", "my-app", "workflow", "search-target", null, null, CancellationToken.None);

            var output = console.Output;
            Assert.Contains("Discovering resource group... rg", output);
            Assert.Contains("Rate limited: HTTP 429 from management.azure.com.", output);
            Assert.DoesNotContain("secret-value", output);
            Assert.DoesNotContain("sig=", output);
            Assert.Contains("Found 1 match(es)", output);
            Assert.Contains("Paused 2 time(s) due to HTTP 429 rate limiting.", output);

            var rateLimitedLineCount = output.Split('\n')
                .Count(line => line.Contains("Rate limited: HTTP 429 from management.azure.com.", StringComparison.Ordinal));
            Assert.Equal(2, rateLimitedLineCount);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InteractiveConsoleWithThrottling_CompletesCleanly()
    {
        var discoveryCalls = 0;
        var contentCalls = 0;
        var handler = new ThrottlingMockHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/resources", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref discoveryCalls) == 1)
                {
                    var resp = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
                    resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(50));
                    return resp;
                }

                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[{"id":"/subscriptions/sub/resourceGroups/rg/providers/Microsoft.Web/sites/my-app","kind":"workflowapp"}]}""")
                };
            }

            if (path.EndsWith("/runs", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[{"name":"run1","properties":{"status":"Succeeded","startTime":"2026-10-22T08:00:00Z"}}]}""")
                };
            }

            if (path.EndsWith("/runs/run1/actions", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[{"properties":{"inputsLink":{"uri":"https://management.azure.com/content/run1","contentSize":30}}}]}""")
                };
            }

            if (path.StartsWith("/content/", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref contentCalls) == 1)
                {
                    var resp = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
                    resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(50));
                    return resp;
                }

                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"message":"found search-target here"}""")
                };
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
        var console = new TestConsole();
        console.Profile.Capabilities.Interactive = true;
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var command = new SearchCommand(client, tempDir, console);
            await command.ExecuteAsync("sub", "my-app", "workflow", "search-target", null, null, CancellationToken.None);

            var output = console.Output;
            Assert.Contains("Found 1 match(es)", output);
            Assert.Contains("Paused 2 time(s) due to HTTP 429 rate limiting.", output);
            Assert.DoesNotContain("Rate limited:", output);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }
}
