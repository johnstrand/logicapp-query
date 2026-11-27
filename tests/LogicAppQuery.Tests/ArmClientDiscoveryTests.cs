using System.Net;
using Azure.Core;
using Xunit;

namespace LogicAppQuery.Tests;

public class ArmClientDiscoveryTests
{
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
    public async Task ListLogicAppsAsync_FiltersToWorkflowAppsAndFollowsPagination()
    {
        var handler = new MockHttpHandler(req =>
        {
            if (req.RequestUri!.ToString().Contains("page2"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "value": [
                            {
                              "id": "/subscriptions/sub1/resourceGroups/rg-two/providers/Microsoft.Web/sites/logic-two",
                              "kind": "functionapp,workflowapp",
                              "location": "westeurope"
                            }
                          ]
                        }
                        """)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "value": [
                        {
                          "id": "/subscriptions/sub1/resourceGroups/rg-one/providers/Microsoft.Web/sites/regular-web",
                          "name": "regular-web",
                          "kind": "app",
                          "location": "eastus"
                        },
                        {
                          "id": "/subscriptions/sub1/resourceGroups/rg-one/providers/Microsoft.Web/sites/logic-one",
                          "name": "logic-one",
                          "kind": "functionapp,workflowapp",
                          "location": "northeurope"
                        }
                      ],
                      "nextLink": "https://management.azure.com/page2"
                    }
                    """)
            };
        });

        var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
        var apps = new List<LogicAppSite>();
        await foreach (var app in client.ListLogicAppsAsync("sub1", null, CancellationToken.None))
        {
            apps.Add(app);
        }

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("/subscriptions/sub1/resources?", handler.Requests[0].RequestUri!.ToString());
        Assert.Equal(2, apps.Count);
        Assert.Equal(new LogicAppSite("logic-one", "rg-one", "northeurope"), apps[0]);
        Assert.Equal(new LogicAppSite("logic-two", "rg-two", "westeurope"), apps[1]);
    }

    [Fact]
    public async Task ListLogicAppsAsync_WithResourceGroup_UsesResourceGroupScopedEndpoint()
    {
        var handler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {
                  "value": [
                    {
                      "id": "/subscriptions/sub1/resourceGroups/my-rg/providers/Microsoft.Web/sites/my-logic",
                      "name": "my-logic",
                      "kind": "workflowapp",
                      "location": "eastus"
                    }
                  ]
                }
                """)
        });

        var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
        var apps = new List<LogicAppSite>();
        await foreach (var app in client.ListLogicAppsAsync("sub1", "my-rg", CancellationToken.None))
        {
            apps.Add(app);
        }

        Assert.Single(apps);
        Assert.Contains("/subscriptions/sub1/resourceGroups/my-rg/resources?", handler.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task ListWorkflowsAsync_SupportsArrayAndValueNextLinkShapesAndSortsByName()
    {
        var handler = new MockHttpHandler(req =>
        {
            if (req.RequestUri!.ToString().Contains("page2"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "value": [
                            {
                              "name": "my-app/alpha-flow",
                              "properties": {
                                "kind": "Stateful",
                                "flowState": "Enabled",
                                "health": { "state": "Healthy" }
                              }
                            }
                          ]
                        }
                        """)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "value": [
                        {
                          "name": "zeta-flow",
                          "kind": "Stateless",
                          "isDisabled": true,
                          "health": { "state": "Unhealthy" }
                        }
                      ],
                      "nextLink": "https://management.azure.com/page2"
                    }
                    """)
            };
        });

        var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
        var workflows = await client.ListWorkflowsAsync("sub1", "rg1", "my-app", CancellationToken.None);

        Assert.Equal(2, workflows.Count);
        Assert.Equal(new WorkflowSummary("alpha-flow", "Stateful", "Enabled"), workflows[0]);
        Assert.Equal(new WorkflowSummary("zeta-flow", "Stateless", "Disabled (Unhealthy)"), workflows[1]);

        // Also verify raw top-level JSON array response
        var arrayHandler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                [
                  { "name": "wf-b", "kind": "Stateless", "isDisabled": false, "health": { "state": "Healthy" } },
                  { "name": "wf-a", "kind": "Stateful", "isDisabled": true, "health": { "state": "Healthy" } }
                ]
                """)
        });
        var arrayClient = new ArmClient(new FakeTokenCredential(), new HttpClient(arrayHandler));
        var arrayWorkflows = await arrayClient.ListWorkflowsAsync("sub1", "rg1", "my-app", CancellationToken.None);

        Assert.Equal(2, arrayWorkflows.Count);
        Assert.Equal(new WorkflowSummary("wf-a", "Stateful", "Disabled"), arrayWorkflows[0]);
        Assert.Equal(new WorkflowSummary("wf-b", "Stateless", "Enabled"), arrayWorkflows[1]);
    }

    [Fact]
    public async Task ListWorkflowsAsync_InvalidAppName_ThrowsArgumentException()
    {
        var handler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));

        await Assert.ThrowsAsync<ArgumentException>(
            () => client.ListWorkflowsAsync("sub1", "rg1", "bad_app!", CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RegisterWorkflowHost_AllowsRuntimeContentFetchWithoutDiscovery()
    {
        var handler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("runtime-payload")
        });
        var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));
        var link = new ContentLink("https://my-app.azurewebsites.net/runtime/content?sig=test", 20);

        Assert.Null(await client.FetchContentAsync(link, CancellationToken.None));
        Assert.Empty(handler.Requests);

        client.RegisterWorkflowHost("my-app");
        Assert.Equal("runtime-payload", await client.FetchContentAsync(link, CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ListWorkflowsAsync_NotFound_ExposesStatusCodeOnHttpRequestException()
    {
        var handler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("Not found")
        });
        var client = new ArmClient(new FakeTokenCredential(), new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.ListWorkflowsAsync("sub1", "stale-rg", "my-app", CancellationToken.None));

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }
}
