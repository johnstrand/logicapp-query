using Microsoft.Data.Sqlite;
using Xunit;

namespace LogicAppQuery.Tests;

public class ResourceGroupCacheTests
{
    private static string CreateTempDir() =>
        Path.Combine(Path.GetTempPath(), $"LogicAppQuery_RgCacheTests_{Guid.NewGuid():N}");

    [Fact]
    public async Task SetAndTryGet_NormalizesKeysAndIsolatesByTenantSubscriptionApp()
    {
        var dir = CreateTempDir();
        try
        {
            await using var cache = await ResourceGroupCache.LoadAsync(dir);
            await cache.SetAsync(null, "Sub-1", "My-App", "rg-default-tenant");
            await cache.SetAsync("Tenant-A", "Sub-1", "My-App", "rg-tenant-a");
            await cache.SetAsync("Tenant-B", "Sub-1", "My-App", "rg-tenant-b");

            Assert.Equal("rg-default-tenant", await cache.TryGetAsync(null, "sub-1", "my-app"));
            Assert.Equal("rg-default-tenant", await cache.TryGetAsync("   ", "SUB-1", "MY-APP"));
            Assert.Equal("rg-tenant-a", await cache.TryGetAsync(" tenant-a ", "sub-1", "my-app"));
            Assert.Equal("rg-tenant-b", await cache.TryGetAsync("TENANT-B", "sub-1", "my-app"));
            Assert.Null(await cache.TryGetAsync("tenant-c", "sub-1", "my-app"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task SetManyAndRemove_UpdatesAndDeletesEntries()
    {
        var dir = CreateTempDir();
        try
        {
            await using var cache = await ResourceGroupCache.LoadAsync(dir);
            await cache.SetManyAsync("tenant-1", "sub-1",
            [
                ("app-1", "rg-1"),
                ("app-2", "rg-2"),
                ("", "ignored"),
                ("app-3", "")
            ]);

            Assert.Equal("rg-1", await cache.TryGetAsync("tenant-1", "sub-1", "app-1"));
            Assert.Equal("rg-2", await cache.TryGetAsync("tenant-1", "sub-1", "app-2"));
            Assert.Null(await cache.TryGetAsync("tenant-1", "sub-1", "app-3"));

            await cache.RemoveAsync("tenant-1", "sub-1", "APP-1");
            Assert.Null(await cache.TryGetAsync("tenant-1", "sub-1", "app-1"));
            Assert.Equal("rg-2", await cache.TryGetAsync("tenant-1", "sub-1", "app-2"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ResourceGroupCache_CoexistsWithRunCacheInSameDatabase()
    {
        var dir = CreateTempDir();
        try
        {
            await using (var runCache = await RunCache.LoadAsync("app-1", "wf-1", dir))
            {
                await runCache.SetAsync("run-1", new CachedRun("Succeeded", DateTimeOffset.UtcNow, "payload"));
            }

            await using (var rgCache = await ResourceGroupCache.LoadAsync(dir))
            {
                await rgCache.SetAsync("t1", "s1", "app-1", "rg-1");
            }

            await using var verifyRun = await RunCache.LoadAsync("app-1", "wf-1", dir);
            await using var verifyRg = await ResourceGroupCache.LoadAsync(dir);

            Assert.Equal("payload", (await verifyRun.TryGetAsync("run-1"))?.Content);
            Assert.Equal("rg-1", await verifyRg.TryGetAsync("t1", "s1", "app-1"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
