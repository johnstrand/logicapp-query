# Logic App Query

A command-line interface (CLI) tool designed to search Azure Logic App Standard workflow runs. It scans through trigger outputs, action inputs, and action outputs to find a given search term.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- An active Azure Subscription
- [Azure CLI](https://docs.microsoft.com/en-us/cli/azure/install-azure-cli) (recommended for authentication)

## Authentication

The tool authenticates against Azure automatically. It attempts to acquire credentials in the following order:
1. **Azure CLI** (via `az login`) - This is the preferred method for local execution.
2. **Azure PowerShell**
3. **DefaultAzureCredential** (Useful for CI/CD, Managed Identities, and environment variables).

If your subscription belongs to a non-default Azure tenant, you can explicitly specify the tenant ID using the `--tenant` or `-t` flag.

## Usage

To run the tool, you can use the `dotnet run` command or build the executable and run it directly.

```bash
dotnet run -- --subscription <SUBSCRIPTION_ID> --app <LOGIC_APP_NAME> --workflow <WORKFLOW_NAME> --search <SEARCH_TERM>
```

Press **Esc** or **Ctrl+C** to cancel a search, including in-progress requests and throttling waits. Esc requires an interactive terminal; keyboard polling is disabled when standard input is redirected. Cancellation prints `Cancelled.` and exits with code 1.

### Options

| Option | Short | Required | Description |
|--------|-------|----------|-------------|
| `--preset` | `-p` | No* | Name of a saved connection preset (mutually exclusive with `--subscription` and `--tenant`). |
| `--subscription` | `-s` | No* | The Azure subscription ID containing the Logic App (*either `--preset` or `--subscription` is required). |
| `--app` | `-a` | **Yes** | The name of the Logic App Standard site. |
| `--workflow` | `-w` | **Yes** | The name of the specific workflow to search within. |
| `--search` | `-q` | **Yes** | The search term to find in the trigger and action inputs/outputs. |
| `--resource-group` | `-g` | No | Resource group name (skips ARM discovery when specified). |
| `--start` | | No | Filter: include runs starting on or after this time (ISO 8601, e.g. `2024-01-01`). |
| `--end` | | No | Filter: include runs starting on or before this time. A date-only value such as `2024-12-31` uses `23:59:59.9999` on that date; explicit ISO 8601 timestamps are unchanged. |
| `--tenant` | `-t` | No | Azure tenant ID (required when the subscription belongs to a non-default tenant). |
| `--no-cache` | | No | Fetch directly from Azure without reading or writing the local cache. |

### Example

Search for the term `"error-code-500"` in a workflow named `ProcessOrder` within the Logic App `my-logic-app` in the last 7 days:

```bash
dotnet run -- -s "00000000-0000-0000-0000-000000000000" -a "my-logic-app" -w "ProcessOrder" -q "error-code-500" --start "2024-10-01T00:00:00Z"
```

Or using a saved connection preset:

```bash
dotnet run -- --preset prod -a "my-logic-app" -w "ProcessOrder" -q "error-code-500"
```

## Connection Presets

Save subscription and optional tenant IDs as named presets so you don't have to pass `--subscription` and `--tenant` on every command:

```bash
# Add a preset
dotnet run -- preset add prod --subscription "00000000-0000-0000-0000-000000000000" --tenant "11111111-1111-1111-1111-111111111111"

# List or view presets (add --json for machine-readable output)
dotnet run -- preset list
dotnet run -- preset view prod

# Update a preset (supports --subscription, --tenant, --clear-tenant, --rename)
dotnet run -- preset update prod --rename production --clear-tenant

# Remove a preset
dotnet run -- preset remove production
```

Presets are stored in `presets.json` in your local application data folder (`%LOCALAPPDATA%\LogicAppQuery` on Windows or `~/.local/share/LogicAppQuery` on Linux/macOS), separate from `LogicAppQuery.db`. `--preset` (`-p`) cannot be combined with `--subscription` (`-s`) or `--tenant` (`-t`).

## Resource Discovery

List Logic App Standard sites in a subscription (optionally filtered by resource group) or list workflows within a Logic App:

```bash
# List all Logic App Standard sites in a subscription (warms the resource group cache)
dotnet run -- discover apps --preset prod

# Filter by resource group and output JSON
dotnet run -- discover apps --preset prod --resource-group my-rg --json

# List all workflows in a Logic App Standard site
dotnet run -- discover workflows --preset prod --app my-logic-app
```

Both `discover` subcommands support `--preset` / `-p`, `--subscription` / `-s`, `--tenant` / `-t`, `--resource-group` / `-g`, `--no-cache`, and `--json`.

## Content downloads

Content is read from Azure management/storage links and signed runtime links on the discovered Logic App's exact `<app>.azurewebsites.net` hostname. Runtime and storage requests do not receive ARM bearer tokens.

HTTP 429 (Too Many Requests) responses pause and retry the same request instead of aborting the search or marking the payload unreadable. This applies to resource discovery, run/action listings, and content downloads. Retries honor `Retry-After` (seconds or HTTP date); without that header, delays increase from 1 second to a maximum of 60 seconds. Throttling retries continue until the request succeeds or returns another status; press Esc or Ctrl+C to cancel the wait. Retry messages omit signed URLs and credentials.

## Caching

To optimize performance and reduce the number of requests made to the Azure ARM API, `LogicAppQuery` employs local caching for workflow runs.

When a workflow run has reached a **terminal state** (e.g., `Succeeded`, `Failed`, `Cancelled`, `Skipped`, `TimedOut`, `Aborted`), its content is cached locally. On subsequent searches for the same Logic App and Workflow, the tool will retrieve the payload from the cache instead of fetching it from Azure again, significantly speeding up the search process.

Search progress and the final summary show run counts as `xxx fetched, xxx from cache`. Unreadable runs are counted separately rather than as successfully fetched.

Add `--no-cache` to bypass both the run cache and the resource group cache for a search or discovery command. Existing cache entries are left unchanged, and no cache database is opened or created.

Resolved resource groups are also cached by `(TenantId, SubscriptionId, AppName)` in the `ResourceGroups` table of `LogicAppQuery.db` (and warmed by `discover apps`). If a cached resource group returns HTTP 404 (for example, if the Logic App moved), the cached entry is invalidated and re-discovered automatically.

Caches are stored in a centralized SQLite database (`LogicAppQuery.db`) located in your local application data folder (`%LOCALAPPDATA%\LogicAppQuery` on Windows or `~/.local/share/LogicAppQuery` on Linux/macOS). Legacy JSON cache files from previous versions are automatically migrated to this database upon their first access.
