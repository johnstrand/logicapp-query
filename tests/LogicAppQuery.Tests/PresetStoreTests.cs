using Xunit;

namespace LogicAppQuery.Tests;

public class PresetStoreTests
{
    private static string CreateTempDir() =>
        Path.Combine(Path.GetTempPath(), $"LogicAppQuery_PresetTests_{Guid.NewGuid():N}");

    [Fact]
    public async Task AddGetList_PersistsAndSortsCaseInsensitively()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new PresetStore(dir);

            var p1 = await store.AddAsync("  Prod ", " sub-1 ", " tenant-1 ");
            var p2 = await store.AddAsync("dev", "sub-2", "   ");

            Assert.Equal("Prod", p1.Name);
            Assert.Equal("sub-1", p1.SubscriptionId);
            Assert.Equal("tenant-1", p1.TenantId);
            Assert.Null(p2.TenantId);

            // Reload via new instance to verify persistence in presets.json
            var reloaded = new PresetStore(dir);
            Assert.True(File.Exists(Path.Combine(dir, "presets.json")));

            var fetched = await reloaded.GetAsync("PROD");
            Assert.NotNull(fetched);
            Assert.Equal("Prod", fetched.Name);
            Assert.Equal("sub-1", fetched.SubscriptionId);
            Assert.Equal("tenant-1", fetched.TenantId);

            var list = await reloaded.ListAsync();
            Assert.Equal(2, list.Count);
            Assert.Equal("dev", list[0].Name);
            Assert.Equal("Prod", list[1].Name);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task AddAsync_DuplicateOrBlankInputs_ThrowsExpectedExceptions()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new PresetStore(dir);
            await store.AddAsync("Prod", "sub-1", null);

            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddAsync("prod", "sub-2", null));
            await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("   ", "sub-2", null));
            await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync("staging", "", null));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task UpdateAsync_SupportsPartialUpdatesClearTenantAndRename()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new PresetStore(dir);
            await store.AddAsync("prod", "sub-1", "tenant-1");
            await store.AddAsync("dev", "sub-2", null);

            // Update subscription only
            var u1 = await store.UpdateAsync("PROD", "sub-1-new", null, clearTenant: false, newName: null);
            Assert.Equal("prod", u1.Name);
            Assert.Equal("sub-1-new", u1.SubscriptionId);
            Assert.Equal("tenant-1", u1.TenantId);

            // Clear tenant and change casing of same preset name
            var u2 = await store.UpdateAsync("prod", null, null, clearTenant: true, newName: "Prod");
            Assert.Equal("Prod", u2.Name);
            Assert.Equal("sub-1-new", u2.SubscriptionId);
            Assert.Null(u2.TenantId);

            // Set tenant and rename to new distinct name
            var u3 = await store.UpdateAsync("Prod", null, "tenant-2", clearTenant: false, newName: "production");
            Assert.Equal("production", u3.Name);
            Assert.Equal("tenant-2", u3.TenantId);

            Assert.Null(await store.GetAsync("prod"));
            Assert.NotNull(await store.GetAsync("production"));

            // Validation errors
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.UpdateAsync("production", null, null, clearTenant: false, newName: "DEV"));
            await Assert.ThrowsAsync<ArgumentException>(
                () => store.UpdateAsync("production", null, "t", clearTenant: true, newName: null));
            await Assert.ThrowsAsync<ArgumentException>(
                () => store.UpdateAsync("production", null, null, clearTenant: false, newName: null));
            await Assert.ThrowsAsync<KeyNotFoundException>(
                () => store.UpdateAsync("missing", "sub", null, clearTenant: false, newName: null));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task RemoveAsync_RemovesExistingAndReturnsFalseForMissing()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new PresetStore(dir);
            await store.AddAsync("prod", "sub-1", null);

            Assert.True(await store.RemoveAsync("PROD"));
            Assert.False(await store.RemoveAsync("prod"));
            Assert.Empty(await store.ListAsync());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task BlankNameAndInvalidUpdateArguments_HandledCleanly()
    {
        var dir = CreateTempDir();
        try
        {
            var store = new PresetStore(dir);
            await store.AddAsync("prod", "sub-1", null);

            Assert.Null(await store.GetAsync("   "));
            Assert.False(await store.RemoveAsync("   "));

            await Assert.ThrowsAsync<ArgumentException>(() => store.UpdateAsync("   ", "sub", null, false, null));
            await Assert.ThrowsAsync<ArgumentException>(() => store.UpdateAsync("prod", "   ", null, false, null));
            await Assert.ThrowsAsync<ArgumentException>(() => store.UpdateAsync("prod", null, null, false, "   "));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
