using Microsoft.Data.Sqlite;

namespace LogicAppQuery;

/// <summary>
/// Caches resolved Azure resource group names keyed by (TenantId, SubscriptionId, AppName) in LogicAppQuery.db.
/// </summary>
internal sealed class ResourceGroupCache : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SemaphoreSlim _dbLock = new(1, 1);

    private ResourceGroupCache(SqliteConnection connection)
    {
        _connection = connection;
    }

    public static async Task<ResourceGroupCache> LoadAsync(string? directory = null)
    {
        var dir = directory ?? RunCache.GetDefaultDataDirectory();
        RunCache.EnsureDirectoryPermissions(dir);

        var dbPath = Path.Combine(dir, "LogicAppQuery.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();

        using (var command = connection.CreateCommand())
        {
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS ResourceGroups (
                    TenantId TEXT NOT NULL,
                    SubscriptionId TEXT NOT NULL,
                    AppName TEXT NOT NULL,
                    ResourceGroup TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    PRIMARY KEY (TenantId, SubscriptionId, AppName)
                );
            ";
            await command.ExecuteNonQueryAsync();
        }

        return new ResourceGroupCache(connection);
    }

    public async Task<string?> TryGetAsync(string? tenantId, string subscriptionId, string appName)
    {
        await _dbLock.WaitAsync();
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = @"
                SELECT ResourceGroup
                FROM ResourceGroups
                WHERE TenantId = $TenantId AND SubscriptionId = $SubscriptionId AND AppName = $AppName;
            ";
            AddKeyParameters(command, tenantId, subscriptionId, appName);

            var result = await command.ExecuteScalarAsync();
            return result is string rg && !string.IsNullOrWhiteSpace(rg) ? rg : null;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task SetAsync(string? tenantId, string subscriptionId, string appName, string resourceGroup)
    {
        if (string.IsNullOrWhiteSpace(resourceGroup))
            return;

        await _dbLock.WaitAsync();
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = @"
                INSERT OR REPLACE INTO ResourceGroups (TenantId, SubscriptionId, AppName, ResourceGroup, UpdatedAt)
                VALUES ($TenantId, $SubscriptionId, $AppName, $ResourceGroup, $UpdatedAt);
            ";
            AddKeyParameters(command, tenantId, subscriptionId, appName);
            command.Parameters.AddWithValue("$ResourceGroup", resourceGroup.Trim());
            command.Parameters.AddWithValue("$UpdatedAt", DateTimeOffset.UtcNow.ToString("o"));
            await command.ExecuteNonQueryAsync();
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task SetManyAsync(
        string? tenantId,
        string subscriptionId,
        IEnumerable<(string AppName, string ResourceGroup)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        await _dbLock.WaitAsync();
        try
        {
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
                INSERT OR REPLACE INTO ResourceGroups (TenantId, SubscriptionId, AppName, ResourceGroup, UpdatedAt)
                VALUES ($TenantId, $SubscriptionId, $AppName, $ResourceGroup, $UpdatedAt);
            ";

            var tenantParam = command.Parameters.Add("$TenantId", SqliteType.Text);
            var subParam = command.Parameters.Add("$SubscriptionId", SqliteType.Text);
            var appParam = command.Parameters.Add("$AppName", SqliteType.Text);
            var rgParam = command.Parameters.Add("$ResourceGroup", SqliteType.Text);
            var updatedAtParam = command.Parameters.Add("$UpdatedAt", SqliteType.Text);

            tenantParam.Value = NormalizeKey(tenantId);
            subParam.Value = NormalizeKey(subscriptionId);
            var updatedAt = DateTimeOffset.UtcNow.ToString("o");
            updatedAtParam.Value = updatedAt;

            command.Prepare();

            foreach (var (appName, resourceGroup) in entries)
            {
                if (string.IsNullOrWhiteSpace(appName) || string.IsNullOrWhiteSpace(resourceGroup))
                    continue;

                appParam.Value = NormalizeKey(appName);
                rgParam.Value = resourceGroup.Trim();
                await command.ExecuteNonQueryAsync();
            }

            transaction.Commit();
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task RemoveAsync(string? tenantId, string subscriptionId, string appName)
    {
        await _dbLock.WaitAsync();
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = @"
                DELETE FROM ResourceGroups
                WHERE TenantId = $TenantId AND SubscriptionId = $SubscriptionId AND AppName = $AppName;
            ";
            AddKeyParameters(command, tenantId, subscriptionId, appName);
            await command.ExecuteNonQueryAsync();
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private static void AddKeyParameters(SqliteCommand command, string? tenantId, string subscriptionId, string appName)
    {
        command.Parameters.AddWithValue("$TenantId", NormalizeKey(tenantId));
        command.Parameters.AddWithValue("$SubscriptionId", NormalizeKey(subscriptionId));
        command.Parameters.AddWithValue("$AppName", NormalizeKey(appName));
    }

    private static string NormalizeKey(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
