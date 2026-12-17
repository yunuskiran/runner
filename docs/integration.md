# Scheduled data integration

The integration module (`Runner.Integration`) loads data the way Oracle Data Integrator mappings do:

- database → database
- endpoint → database
- database → endpoint

It runs on cron or interval schedules. It is an optional module with its own tables (schema version 9), job handler (`runner.integration`), payload validator and API.

## Defining an integration in the dashboard

Open **Integrations** in the dashboard sidebar.

1. Pick a template: *Database → database, incremental upsert* or *Endpoint → database, paginated*.
2. Edit the source, target and mappings.
3. Press **Validate & preview SQL** to see the exact statement each target batch runs.
4. Register the version. This needs the Admin role. Versions are immutable.
5. **Select** the version, then **Run now** or add a cron or interval schedule. This needs the Operator role.

The list shows each integration's watermark, its last run's read and written counts, and whether a run is in progress. **Reset watermark** (Admin) starts the next run from a given value, or from the definition's initial value.

| Endpoint | Purpose |
|---|---|
| `GET /api/integrations` | List integrations |
| `GET /api/integrations/{name}/{version}` | Get one version |
| `POST /api/integrations/validate` | Validate a definition (returns `previewSql`) |
| `POST /api/integrations` | Register a version |
| `POST /api/integrations/{name}/{version}/enabled` | Enable or disable a version |
| `POST /api/integrations/{name}/watermark` | Reset the watermark |

A run is an ordinary job: `{"type":"runner.integration","payload":{"integration":"orders.copy","version":1}}`.

## Definition

```json
{
  "source": {"type": "database", "connection": "erp",
             "query": "SELECT id, name, total, updated_at FROM orders WHERE updated_at > @watermark ORDER BY updated_at"},
  "target": {"type": "database", "connection": "reporting", "table": "dbo.OrderCopy", "mode": "upsert", "keys": ["OrderId"]},
  "mappings": [
    {"target": "OrderId", "source": "id", "type": "Int64"},
    {"target": "Name", "source": "name", "transform": "trim"},
    {"target": "Total", "source": "total", "type": "Decimal"},
    {"target": "SourceSystem", "value": "erp"}
  ],
  "batchSize": 500,
  "watermark": {"column": "updated_at", "type": "DateTime", "initial": "2020-01-01T00:00:00Z"}
}
```

### Sources

- **Database source:** a named `Operations:Connections` entry (PostgreSQL or SQL Server) with a static query. Rows are streamed. Use `@watermark` in the query for incremental loads.
- **HTTP source:** a named `Flows:Http` connection with:
  - a relative `path`
  - `queryString` (where `{{watermark}}` is replaced and URL-encoded)
  - `itemsPath` (where the row array sits in the response)
  - optional page-number `pagination`, which runs until an empty page. If page `maxPages` + 1 still has rows, the run fails with `source_page_limit_reached` and the watermark does not move, because a source that is not sorted by the watermark would otherwise lose the unread rows; raise `maxPages` or narrow the query

### Targets

- **Database target:** a table, either `insert` or `upsert` on key columns:
  - PostgreSQL uses `ON CONFLICT`.
  - SQL Server uses `MERGE WITH (HOLDLOCK)`.

  Each batch is one multi-row parameterized statement in its own transaction. Batches are sized to stay under provider parameter limits. Rows that repeat a key within a batch keep the last version. If the target's collation still treats two keys of a batch as one (for example `A1` and `a1` in a case-insensitive column), that batch is written one row per statement in the same transaction, so the later row wins.
- **HTTP target:** a JSON array of mapped rows is POSTed per batch.

### Mappings

Each mapping sets a target column from either:

- `source`, a column name or dotted JSON path, or
- `value`, a constant.

It can also apply `trim`, `upper` or `lower` and convert to `String`, `Int32`, `Int64`, `Decimal`, `Double`, `Boolean`, `DateTime` or `Guid`.

## Guarantees and limits

- **One run at a time.** Each integration name has a database run lease, shared by all versions, so a slow run and the next cron tick never load the same range together. The running attempt renews the 60 s lease every 20 s. A new attempt that finds the lease held waits up to 75 s (at most half the job timeout) for it to be released or to expire, so a retry after a worker crash takes over instead of failing; after that it fails with `integration_already_running`.
- **Watermark commits last.** The watermark is the highest value of `watermark.column` that was read. It is saved only after every batch has committed, fenced by the run token, and never moves backwards.
- **Failed runs reload.** A failed run restarts from the previous watermark, so loads are **at least once**:
  - Upsert targets converge on the same rows.
  - `insert` targets and HTTP targets can receive duplicates, so make HTTP receivers idempotent.
- **Equal timestamps can be missed.** The watermark uses a strict `>` comparison. A row that arrives later with a timestamp *equal to* the stored watermark is not picked up. Use a monotonic column (a sequence, or a `rowversion` exposed as `Int64`) where that matters.
- **SQL safety.**
  - Identifiers (table and column names) are validated against `[A-Za-z_][A-Za-z0-9_]*` and quoted per provider.
  - Values are always parameters.
  - Source queries are static text registered by an Admin.
  - Connection strings stay in configuration, and the audit log records only the name, version and definition hash.
- **Least privilege.** The target login needs INSERT and UPDATE on the target table. Integrations run with host privileges; they are not a sandbox.

## Upgrading

`--upgrade-platform` applies version 9 after core version 7 and flows version 8. It is repeatable. Run it once with a DDL-capable identity before restarting the hosts.
