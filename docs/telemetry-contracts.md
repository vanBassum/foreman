# Telemetry, quota and DAG: shared contracts

Three sessions work on this at the same time. This note says who owns what, so their
branches merge without overlap. Coordinator: session 43323d44 (branch `foreman/43323d44`).

## Ownership

| Area | Owner |
| --- | --- |
| OTEL events and fields, collector allow-list, `TelemetryEvents` columns | telemetry (43323d44) |
| Daemon per-turn usage (compactions, cache 5m/1h split), `SessionTurns` columns | telemetry |
| Account key helper (daemon hash, API HMAC, server key table) | telemetry |
| `strato-stack/stacks/foreman/analysis.sql`, Grafana dashboards | telemetry |
| MCP analysis tools in `Mcp/AnalysisTools.cs` (usage_summary, turn_stats, tool_stats, telemetry_health) | telemetry |
| Quota polling, quota storage (`UsageSnapshots`), `quota_history` MCP tool in its own file | quota session |
| Session dependencies, scheduler changes, DAG MCP tools in their own file, the "two at once" MCP instruction | DAG session |

Do not edit `Mcp/ForemanTools.cs` beyond registering a new tools class; put new tools in a file of
your own. Analysis views over `UsageSnapshots` are written by telemetry after the quota branch is reviewed.

## Account key

Quota and telemetry are compared per Claude account, without sending who the account is.

- The daemon reads `claude auth status --json` locally and computes
  `accountHash = lowercase hex(SHA256("foreman-account-v1\n" + orgId + "\n" + lower(email)))`.
  Neither orgId nor email leaves the worker. When either is missing: no hash, send nothing.
- Telemetry sends it as resource attribute `foreman.account` (in `OTEL_RESOURCE_ATTRIBUTES`).
  The quota report sends the same `accountHash` field.
- The API never stores the hash as such: it stores
  `AccountKey = lowercase hex(HMAC-SHA256(serverKey, accountHash))[..32]`, with `serverKey` a random
  key the API keeps in its database. Use the shared helper `AccountKeys.FromHash(...)` (telemetry branch);
  do not write a second one.

## Quota storage (proposal; the quota session decides the details)

`UsageSnapshots`, one row per window per observation: `AccountKey`, `WorkerId`, `ObservedAt`
(source time), `ReceivedAt`, `Source` (`usage_command` / `rate_limit_event`), `Kind`, `Group`,
model display name, `Surface`, the raw percent or fraction as the source gave it, `ResetsAt` raw
text plus parsed, `Severity`, `IsActive`, `Problem`, Claude Code version, subscription type,
raw extra usage. Unknown or stale stays explicit (null plus `Problem`), never a guessed value.
Poll at most once per account per interval, whatever the number of workers, and never with a model request.

## Migrations

Telemetry's migration lands first. The quota and DAG branches merge `foreman/43323d44` before adding
their own migration. Whoever integrates later regenerates their migration and snapshot on top of what
is already merged. Nothing is merged into main or deployed without the owner's explicit approval.

## Price-agnostic measurement

Runner, collector and raw event storage hold no prices or costs. Prices live only in
`analysis.model_prices` and the analysis views.
