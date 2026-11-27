namespace LogicAppQuery;

internal readonly record struct ResolvedConnection(
    string SubscriptionId,
    string? TenantId,
    string? PresetName);

/// <summary>
/// Resolves Azure subscription and tenant settings from either a named preset or explicit options.
/// </summary>
internal static class ConnectionResolver
{
    public static async Task<ResolvedConnection> ResolveAsync(
        string? presetName,
        string? subscriptionId,
        string? tenantId,
        PresetStore presetStore,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(presetName))
        {
            if (!string.IsNullOrWhiteSpace(subscriptionId) || !string.IsNullOrWhiteSpace(tenantId))
            {
                throw new ArgumentException("--preset cannot be combined with --subscription or --tenant.");
            }

            var trimmedPreset = presetName.Trim();
            var preset = await presetStore.GetAsync(trimmedPreset, ct)
                ?? throw new KeyNotFoundException($"Preset '{trimmedPreset}' not found.");

            return new ResolvedConnection(preset.SubscriptionId, preset.TenantId, preset.Name);
        }

        if (string.IsNullOrWhiteSpace(subscriptionId))
        {
            throw new ArgumentException("Either --preset or --subscription is required.");
        }

        var normalizedTenant = string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim();
        return new ResolvedConnection(subscriptionId.Trim(), normalizedTenant, null);
    }
}
