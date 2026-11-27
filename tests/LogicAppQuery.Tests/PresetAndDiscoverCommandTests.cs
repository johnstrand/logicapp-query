using System.Net;
using System.Text.Json;
using Azure.Core;
using Microsoft.Data.Sqlite;
using Spectre.Console.Testing;
using Xunit;

namespace LogicAppQuery.Tests;

public class PresetAndDiscoverCommandTests
{
    private static string CreateTempDir() =>
        Path.Combine(Path.GetTempPath(), $"LogicAppQuery_CmdTests_{Guid.NewGuid():N}");

    private sealed class FakeTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => new("fake-token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => new(new AccessToken("fake-token", DateTimeOffset.UtcNow.AddHours(1)));
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> factory) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(factory(request));
        }
    }

    [Fact]
    public async Task PresetCommand_CrudAndJson_WorksEndToEnd()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new PresetStore(dir);
            var console = new TestConsole();
            var jsonWriter = new StringWriter();
            var cmd = new PresetCommand(store, console, jsonWriter);

            Assert.Equal(0, await cmd.AddAsync("prod", "sub-1", "tenant-1", CancellationToken.None));
            Assert.Contains("added", console.Output);

            Assert.Equal(0, await cmd.ListAsync(json: false, CancellationToken.None));
            Assert.Contains("sub-1", console.Output);
            Assert.Contains("tenant-1", console.Output);

            Assert.Equal(0, await cmd.ViewAsync("PROD", json: true, CancellationToken.None));
            using (var doc = JsonDocument.Parse(jsonWriter.ToString()))
            {
                Assert.Equal("prod", doc.RootElement.GetProperty("name").GetString());
                Assert.Equal("sub-1", doc.RootElement.GetProperty("subscriptionId").GetString());
            }

            Assert.Equal(0, await cmd.UpdateAsync("prod", "sub-2", null, clearTenant: true, rename: "prod-renamed", CancellationToken.None));
            Assert.Equal(1, await cmd.ViewAsync("missing", json: false, CancellationToken.None));

            var listWriter = new StringWriter();
            var listCmd = new PresetCommand(store, console, listWriter);
            Assert.Equal(0, await listCmd.ListAsync(json: true, CancellationToken.None));
            using (var listDoc = JsonDocument.Parse(listWriter.ToString()))
            {
                Assert.Equal(1, listDoc.RootElement.GetArrayLength());
                Assert.Equal("prod-renamed", listDoc.RootElement[0].GetProperty("name").GetString());
            }

            Assert.Equal(0, await cmd.RemoveAsync("prod-renamed", CancellationToken.None));
            Assert.Equal(1, await cmd.RemoveAsync("prod-renamed", CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task DiscoverCommand_ListApps_WarmsCacheAndSupportsNoCacheAndJson()
    {
        var dir = CreateTempDir();
        try
        {
            var handler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "value": [
                        {
                          "id": "/subscriptions/sub-1/resourceGroups/rg-app1/providers/Microsoft.Web/sites/app1",
                          "name": "app1",
                          "kind": "workflowapp",
                          "location": "westeurope"
                        }
                      ]
                    }
                    """)
            });
            var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
            var console = new TestConsole();
            console.Profile.Capabilities.Interactive = false;

            // --no-cache should NOT warm RG cache or create directory
            var noCacheJson = new StringWriter();
            var noCacheCmd = new DiscoverCommand(client, dir, console, noCacheJson);
            Assert.Equal(0, await noCacheCmd.ListAppsAsync("sub-1", "tenant-1", null, noCache: true, json: true, CancellationToken.None));
            Assert.False(Directory.Exists(dir));
            Assert.Equal(string.Empty, console.Output); // JSON mode writes nothing to ANSI console
            using (var doc = JsonDocument.Parse(noCacheJson.ToString()))
            {
                Assert.Equal("app1", doc.RootElement[0].GetProperty("name").GetString());
                Assert.Equal("rg-app1", doc.RootElement[0].GetProperty("resourceGroup").GetString());
            }

            // Normal mode renders table and warms RG cache
            var cmd = new DiscoverCommand(client, dir, console);
            Assert.Equal(0, await cmd.ListAppsAsync("sub-1", "tenant-1", null, noCache: false, json: false, CancellationToken.None));
            Assert.Contains("app1", console.Output);
            Assert.Contains("rg-app1", console.Output);
            Assert.Contains("Found 1 Logic App(s).", console.Output);

            await using var rgCache = await ResourceGroupCache.LoadAsync(dir);
            Assert.Equal("rg-app1", await rgCache.TryGetAsync("tenant-1", "sub-1", "app1"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task DiscoverCommand_ListWorkflows_UsesCacheAndRecoversFromStale404()
    {
        var dir = CreateTempDir();
        try
        {
            await using (var rgCache = await ResourceGroupCache.LoadAsync(dir))
            {
                await rgCache.SetAsync("tenant-1", "sub-1", "my-app", "stale-rg");
            }

            var handler = new MockHttpHandler(req =>
            {
                var uri = req.RequestUri!.ToString();
                if (uri.Contains("/resourceGroups/stale-rg/"))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Not found") };
                }
                if (uri.Contains("/resources?"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""
                            {
                              "value": [
                                {
                                  "id": "/subscriptions/sub-1/resourceGroups/new-rg/providers/Microsoft.Web/sites/my-app",
                                  "kind": "workflowapp"
                                }
                              ]
                            }
                            """)
                    };
                }
                if (uri.Contains("/resourceGroups/new-rg/"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""
                            [
                              { "name": "order-flow", "kind": "Stateful", "isDisabled": false, "health": { "state": "Healthy" } }
                            ]
                            """)
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
            var console = new TestConsole();
            console.Profile.Capabilities.Interactive = false;
            var cmd = new DiscoverCommand(client, dir, console);

            Assert.Equal(0, await cmd.ListWorkflowsAsync("sub-1", "tenant-1", "my-app", resourceGroup: null, noCache: false, json: false, CancellationToken.None));
            Assert.Contains("Cached resource group was stale; rediscovered: new-rg", console.Output);
            Assert.Contains("order-flow", console.Output);
            Assert.Contains("Found 1 workflow(s).", console.Output);

            await using var updatedCache = await ResourceGroupCache.LoadAsync(dir);
            Assert.Equal("new-rg", await updatedCache.TryGetAsync("tenant-1", "sub-1", "my-app"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task SearchCommand_CachesResourceGroupAndRecoversFromStale404()
    {
        var dir = CreateTempDir();
        try
        {
            var discoveryCount = 0;
            var activeRg = "rg-initial";

            var handler = new MockHttpHandler(req =>
            {
                var uri = req.RequestUri!;
                if (uri.Host == "my-app.azurewebsites.net")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"payload":"search-target"}""")
                    };
                }
                if (uri.AbsolutePath.EndsWith("/resources"))
                {
                    Interlocked.Increment(ref discoveryCount);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""
                            {"value":[{"id":"/subscriptions/sub-1/resourceGroups/{{activeRg}}/providers/Microsoft.Web/sites/my-app","kind":"workflowapp"}]}
                            """)
                    };
                }
                if (uri.AbsolutePath.Contains($"/resourceGroups/{activeRg}/") && uri.AbsolutePath.EndsWith("/runs"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""
                            {
                              "value": [
                                {
                                  "name": "run1",
                                  "properties": {
                                    "status": "Succeeded",
                                    "startTime": "2026-10-22T08:00:00Z",
                                    "trigger": {
                                      "outputsLink": { "uri": "https://my-app.azurewebsites.net/runtime/content?sig=test", "contentSize": 27 }
                                    }
                                  }
                                }
                              ]
                            }
                            """)
                    };
                }
                if (uri.AbsolutePath.Contains($"/resourceGroups/{activeRg}/") && uri.AbsolutePath.EndsWith("/actions"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"value":[]}""") };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Not found") };
            });

            var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));

            // 1st search: discovers RG and caches it
            var c1 = new TestConsole();
            c1.Profile.Capabilities.Interactive = false;
            var cmd1 = new SearchCommand(client, dir, c1);
            await cmd1.ExecuteAsync("sub-1", "my-app", "wf", "search-target", null, null, CancellationToken.None, tenantId: "tenant-1");
            Assert.Equal(1, discoveryCount);
            Assert.Contains("Found 1 match(es)", c1.Output);

            // 2nd search with fresh ArmClient: reuses cached RG without calling discovery, and still fetches runtime link
            var client2 = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
            var c2 = new TestConsole();
            c2.Profile.Capabilities.Interactive = false;
            var cmd2 = new SearchCommand(client2, dir, c2);
            await cmd2.ExecuteAsync("sub-1", "my-app", "wf", "search-target", null, null, CancellationToken.None, noCache: false, tenantId: "tenant-1");
            Assert.Equal(1, discoveryCount);
            Assert.Contains("(cached)", c2.Output);
            Assert.Contains("Found 1 match(es)", c2.Output);

            // 3rd search: app moved to rg-moved -> cached rg-initial gets 404 -> auto-rediscovers & succeeds
            activeRg = "rg-moved";
            var client3 = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
            var c3 = new TestConsole();
            c3.Profile.Capabilities.Interactive = false;
            var cmd3 = new SearchCommand(client3, dir, c3);
            await cmd3.ExecuteAsync("sub-1", "my-app", "wf", "search-target", null, null, CancellationToken.None, noCache: false, tenantId: "tenant-1");
            Assert.Equal(2, discoveryCount);
            Assert.Contains("Cached resource group was stale; rediscovered: rg-moved", c3.Output);
            Assert.Contains("Found 1 match(es)", c3.Output);

            // 4th search with explicit --resource-group: skips discovery & cache completely
            var client4 = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
            var c4 = new TestConsole();
            c4.Profile.Capabilities.Interactive = false;
            var cmd4 = new SearchCommand(client4, dir, c4);
            await cmd4.ExecuteAsync("sub-1", "my-app", "wf", "search-target", null, null, CancellationToken.None, noCache: false, tenantId: "tenant-1", resourceGroup: "rg-moved");
            Assert.Equal(2, discoveryCount);
            Assert.Contains("Resource group: rg-moved", c4.Output);
            Assert.Contains("Found 1 match(es)", c4.Output);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task PresetCommand_EmptyListViewTableAndErrorPaths_ReturnExpectedExitCodes()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new PresetStore(dir);
            var console = new TestConsole();
            console.Profile.Capabilities.Interactive = false;
            var cmd = new PresetCommand(store, console);

            Assert.Equal(0, await cmd.ListAsync(json: false, CancellationToken.None));
            Assert.Contains("No presets saved.", console.Output);

            Assert.Equal(0, await cmd.AddAsync("prod", "sub-1", null, CancellationToken.None));
            Assert.Equal(1, await cmd.AddAsync("PROD", "sub-2", null, CancellationToken.None));
            Assert.Contains("Error:", console.Output);

            Assert.Equal(0, await cmd.ViewAsync("prod", json: false, CancellationToken.None));
            Assert.Contains("(default)", console.Output);

            Assert.Equal(1, await cmd.UpdateAsync("missing", "sub-2", null, clearTenant: false, rename: null, CancellationToken.None));
            Assert.Equal(1, await cmd.UpdateAsync("prod", null, "tenant-1", clearTenant: true, rename: null, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task DiscoverCommand_EmptyResults_PrintsFriendlyMessages()
    {
        var dir = CreateTempDir();
        try
        {
            var handler = new MockHttpHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(path.EndsWith("/workflows", StringComparison.Ordinal) ? "[]" : """{"value":[]}""")
                };
            });
            var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
            var console = new TestConsole();
            console.Profile.Capabilities.Interactive = false;
            var cmd = new DiscoverCommand(client, dir, console);

            Assert.Equal(0, await cmd.ListAppsAsync("sub-1", null, null, noCache: true, json: false, CancellationToken.None));
            Assert.Contains("No Logic Apps found.", console.Output);

            Assert.Equal(0, await cmd.ListWorkflowsAsync("sub-1", null, "my-app", resourceGroup: "explicit-rg", noCache: true, json: false, CancellationToken.None));
            Assert.Contains("No workflows found.", console.Output);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task DiscoverCommand_ListWorkflows_HandlesCacheMissJsonAndNonStale404()
    {
        var dir = CreateTempDir();
        try
        {
            var discoveryCalls = 0;
            var handler = new MockHttpHandler(req =>
            {
                var uri = req.RequestUri!.ToString();
                if (uri.Contains("/resources?"))
                {
                    Interlocked.Increment(ref discoveryCalls);
                    var rg = uri.Contains("missing-app") ? "rg-missing" : "rg-1";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"value":[{"id":"/subscriptions/sub-1/resourceGroups/{{rg}}/providers/Microsoft.Web/sites/app","kind":"workflowapp"}]}""")
                    };
                }
                if (uri.Contains("/resourceGroups/rg-missing/"))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Not found") };
                }
                if (uri.Contains("/resourceGroups/rg-1/"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""[{"name":"wf-1","kind":"Stateful","isDisabled":false,"health":{"state":"Healthy"}}]""")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
            var console = new TestConsole();
            console.Profile.Capabilities.Interactive = false;
            var jsonWriter = new StringWriter();
            var cmd = new DiscoverCommand(client, dir, console, jsonWriter);

            // Cache miss + JSON output
            Assert.Equal(0, await cmd.ListWorkflowsAsync("sub-1", "t-1", "my-app", resourceGroup: null, noCache: false, json: true, CancellationToken.None));
            Assert.Equal(1, discoveryCalls);
            Assert.Equal(string.Empty, console.Output);
            using (var doc = JsonDocument.Parse(jsonWriter.ToString()))
            {
                Assert.Equal("wf-1", doc.RootElement[0].GetProperty("name").GetString());
            }

            // Cache hit skips discovery
            Assert.Equal(0, await cmd.ListWorkflowsAsync("sub-1", "t-1", "my-app", resourceGroup: null, noCache: false, json: false, CancellationToken.None));
            Assert.Equal(1, discoveryCalls);
            Assert.Contains("wf-1", console.Output);

            // Non-stale 404 (rediscovered RG equals cached RG) rethrows 404
            await using (var rgCache = await ResourceGroupCache.LoadAsync(dir))
            {
                await rgCache.SetAsync("t-1", "sub-1", "missing-app", "rg-missing");
            }
            var ex = await Assert.ThrowsAsync<HttpRequestException>(
                () => cmd.ListWorkflowsAsync("sub-1", "t-1", "missing-app", resourceGroup: null, noCache: false, json: false, CancellationToken.None));
            Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoverCommand_ThrottledRequests_RenderCleanlyInNonInteractiveAndInteractiveModes(bool interactive)
    {
        var dir = CreateTempDir();
        try
        {
            var appCalls = 0;
            var wfCalls = 0;
            var handler = new MockHttpHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/resources", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref appCalls) == 1)
                    {
                        var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                        resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(50));
                        return resp;
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"value":[{"id":"/subscriptions/sub-1/resourceGroups/rg1/providers/Microsoft.Web/sites/app1","name":"app1","kind":"workflowapp","location":"eastus"}]}""")
                    };
                }

                if (path.EndsWith("/workflows", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref wfCalls) == 1)
                    {
                        var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                        resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(50));
                        return resp;
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""[{"name":"wf1","kind":"Stateless","isDisabled":false,"health":{"state":"Healthy"}}]""")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
            var console = new TestConsole();
            console.Profile.Capabilities.Interactive = interactive;
            var cmd = new DiscoverCommand(client, dir, console);

            Assert.Equal(0, await cmd.ListAppsAsync("sub-1", "t-1", null, noCache: true, json: false, CancellationToken.None));
            Assert.Equal(0, await cmd.ListWorkflowsAsync("sub-1", "t-1", "app1", resourceGroup: "rg1", noCache: true, json: false, CancellationToken.None));

            Assert.Contains("app1", console.Output);
            Assert.Contains("wf1", console.Output);
            if (!interactive)
            {
                Assert.Contains("Rate limited: HTTP 429 from management.azure.com.", console.Output);
            }
            else
            {
                Assert.DoesNotContain("Rate limited:", console.Output);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
