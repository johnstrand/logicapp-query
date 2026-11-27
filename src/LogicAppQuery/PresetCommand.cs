using Spectre.Console;
using System.Text.Json;

namespace LogicAppQuery;

/// <summary>
/// Handles CLI subcommands for managing saved Azure connection presets.
/// </summary>
internal sealed class PresetCommand(PresetStore store, IAnsiConsole? ansiConsole = null, TextWriter? jsonOutput = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IAnsiConsole _console = ansiConsole ?? AnsiConsole.Console;
    private readonly TextWriter _jsonOutput = jsonOutput ?? Console.Out;

    public async Task<int> AddAsync(string name, string subscriptionId, string? tenantId, CancellationToken ct)
    {
        try
        {
            var preset = await store.AddAsync(name, subscriptionId, tenantId, ct);
            _console.MarkupLine($"[green]Preset[/] [cyan]{Escape(preset.Name)}[/] [green]added.[/]");
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            WriteError(ex.Message);
            return 1;
        }
    }

    public async Task<int> ListAsync(bool json, CancellationToken ct)
    {
        var presets = await store.ListAsync(ct);
        if (json)
        {
            await _jsonOutput.WriteLineAsync(JsonSerializer.Serialize(presets, JsonOptions));
            return 0;
        }

        if (presets.Count == 0)
        {
            _console.MarkupLine("[yellow]No presets saved.[/]");
            return 0;
        }

        var table = new Table()
            .AddColumn("Name")
            .AddColumn("Subscription")
            .AddColumn("Tenant");

        foreach (var preset in presets)
        {
            table.AddRow(
                Escape(preset.Name),
                Escape(preset.SubscriptionId),
                preset.TenantId is null ? "[dim](default)[/]" : Escape(preset.TenantId));
        }

        _console.Write(table);
        return 0;
    }

    public async Task<int> ViewAsync(string name, bool json, CancellationToken ct)
    {
        var preset = await store.GetAsync(name, ct);
        if (preset is null)
        {
            WriteError($"Preset '{name.Trim()}' not found.");
            return 1;
        }

        if (json)
        {
            await _jsonOutput.WriteLineAsync(JsonSerializer.Serialize(preset, JsonOptions));
            return 0;
        }

        var table = new Table()
            .AddColumn("Field")
            .AddColumn("Value");

        table.AddRow("Name", Escape(preset.Name));
        table.AddRow("Subscription", Escape(preset.SubscriptionId));
        table.AddRow("Tenant", preset.TenantId is null ? "[dim](default)[/]" : Escape(preset.TenantId));

        _console.Write(table);
        return 0;
    }

    public async Task<int> UpdateAsync(
        string name,
        string? subscriptionId,
        string? tenantId,
        bool clearTenant,
        string? rename,
        CancellationToken ct)
    {
        try
        {
            var updated = await store.UpdateAsync(name, subscriptionId, tenantId, clearTenant, rename, ct);
            _console.MarkupLine($"[green]Preset[/] [cyan]{Escape(updated.Name)}[/] [green]updated.[/]");
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            WriteError(ex.Message);
            return 1;
        }
    }

    public async Task<int> RemoveAsync(string name, CancellationToken ct)
    {
        var removed = await store.RemoveAsync(name, ct);
        if (!removed)
        {
            WriteError($"Preset '{name.Trim()}' not found.");
            return 1;
        }

        _console.MarkupLine($"[green]Preset[/] [cyan]{Escape(name.Trim())}[/] [green]removed.[/]");
        return 0;
    }

    private void WriteError(string message) =>
        _console.MarkupLine($"[red]Error:[/] {Escape(message)}");

    private static string Escape(string value) =>
        Markup.Escape(SearchCommand.StripAnsiEscapeSequences(value));
}
