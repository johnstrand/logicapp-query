using Xunit;

namespace LogicAppQuery.Tests;

public class ConnectionResolverTests
{
    private static string CreateTempDir() =>
        Path.Combine(Path.GetTempPath(), $"LogicAppQuery_ResolverTests_{Guid.NewGuid():N}");

    [Fact]
    public async Task ResolveAsync_WithPreset_ReturnsPresetConnection()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new PresetStore(dir);
            await store.AddAsync("prod", "sub-prod", "tenant-prod");

            var resolved = await ConnectionResolver.ResolveAsync("PROD", null, null, store);
            Assert.Equal("sub-prod", resolved.SubscriptionId);
            Assert.Equal("tenant-prod", resolved.TenantId);
            Assert.Equal("prod", resolved.PresetName);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ResolveAsync_WithExplicitSubscription_ReturnsNormalizedConnection()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new PresetStore(dir);
            var resolved = await ConnectionResolver.ResolveAsync(null, " sub-1 ", "   ", store);
            Assert.Equal("sub-1", resolved.SubscriptionId);
            Assert.Null(resolved.TenantId);
            Assert.Null(resolved.PresetName);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ResolveAsync_RejectsMutuallyExclusiveOrMissingOrUnknownOptions()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new PresetStore(dir);
            await store.AddAsync("prod", "sub-prod", null);

            await Assert.ThrowsAsync<ArgumentException>(
                () => ConnectionResolver.ResolveAsync("prod", "sub-other", null, store));
            await Assert.ThrowsAsync<ArgumentException>(
                () => ConnectionResolver.ResolveAsync("prod", null, "tenant-other", store));
            await Assert.ThrowsAsync<ArgumentException>(
                () => ConnectionResolver.ResolveAsync(null, null, null, store));
            await Assert.ThrowsAsync<KeyNotFoundException>(
                () => ConnectionResolver.ResolveAsync("missing", null, null, store));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
