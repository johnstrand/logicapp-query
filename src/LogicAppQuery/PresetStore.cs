using System.Text.Json;
using System.Text.Json.Serialization;

namespace LogicAppQuery;

internal record ConnectionPreset(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("subscriptionId")] string SubscriptionId,
    [property: JsonPropertyName("tenantId")] string? TenantId = null
);

/// <summary>
/// Persists named Azure connection presets in a JSON file in the application data directory.
/// </summary>
internal sealed class PresetStore(string? directory = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _directory = directory ?? RunCache.GetDefaultDataDirectory();
    private readonly string _filePath = Path.Combine(directory ?? RunCache.GetDefaultDataDirectory(), "presets.json");

    public async Task<IReadOnlyList<ConnectionPreset>> ListAsync(CancellationToken ct = default)
    {
        var presets = await LoadAllAsync(ct);
        presets.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return presets;
    }

    public async Task<ConnectionPreset?> GetAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var trimmed = name.Trim();
        var presets = await LoadAllAsync(ct);
        return presets.FirstOrDefault(p => p.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<ConnectionPreset> AddAsync(
        string name,
        string subscriptionId,
        string? tenantId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Preset name cannot be empty.", nameof(name));
        if (string.IsNullOrWhiteSpace(subscriptionId))
            throw new ArgumentException("Subscription ID cannot be empty.", nameof(subscriptionId));

        var trimmedName = name.Trim();
        var trimmedSub = subscriptionId.Trim();
        var normalizedTenant = string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim();

        var presets = await LoadAllAsync(ct);
        if (presets.Any(p => p.Name.Equals(trimmedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Preset '{trimmedName}' already exists.");
        }

        var preset = new ConnectionPreset(trimmedName, trimmedSub, normalizedTenant);
        presets.Add(preset);
        await SaveAllAsync(presets, ct);
        return preset;
    }

    public async Task<ConnectionPreset> UpdateAsync(
        string name,
        string? subscriptionId,
        string? tenantId,
        bool clearTenant,
        string? newName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Preset name cannot be empty.", nameof(name));
        if (!string.IsNullOrWhiteSpace(tenantId) && clearTenant)
            throw new ArgumentException("Cannot specify both --tenant and --clear-tenant.");
        if (subscriptionId is null && tenantId is null && !clearTenant && newName is null)
            throw new ArgumentException("Specify at least one field to update (--subscription, --tenant, --clear-tenant, or --rename).");

        var trimmedName = name.Trim();
        var presets = await LoadAllAsync(ct);
        var index = presets.FindIndex(p => p.Name.Equals(trimmedName, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            throw new KeyNotFoundException($"Preset '{trimmedName}' not found.");

        var existing = presets[index];

        string updatedName = existing.Name;
        if (newName is not null)
        {
            if (string.IsNullOrWhiteSpace(newName))
                throw new ArgumentException("New preset name cannot be empty.", nameof(newName));

            updatedName = newName.Trim();
            for (int i = 0; i < presets.Count; i++)
            {
                if (i != index && presets[i].Name.Equals(updatedName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Preset '{updatedName}' already exists.");
                }
            }
        }

        string updatedSub = existing.SubscriptionId;
        if (subscriptionId is not null)
        {
            if (string.IsNullOrWhiteSpace(subscriptionId))
                throw new ArgumentException("Subscription ID cannot be empty.", nameof(subscriptionId));

            updatedSub = subscriptionId.Trim();
        }

        var updatedTenant = clearTenant
            ? null
            : tenantId is not null
                ? (string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim())
                : existing.TenantId;

        var updated = new ConnectionPreset(updatedName, updatedSub, updatedTenant);
        presets[index] = updated;
        await SaveAllAsync(presets, ct);
        return updated;
    }

    public async Task<bool> RemoveAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var trimmed = name.Trim();
        var presets = await LoadAllAsync(ct);
        var removed = presets.RemoveAll(p => p.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
            return false;

        await SaveAllAsync(presets, ct);
        return true;
    }

    private async Task<List<ConnectionPreset>> LoadAllAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath))
            return [];

        await using var stream = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<List<ConnectionPreset>>(stream, JsonOptions, ct) ?? [];
    }

    private async Task SaveAllAsync(List<ConnectionPreset> presets, CancellationToken ct)
    {
        RunCache.EnsureDirectoryPermissions(_directory);

        var tempPath = Path.Combine(_directory, $"presets.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, presets, JsonOptions, ct);
            }

            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                    // Ignore if Unix file modes are not supported
                }
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            throw;
        }
    }
}
