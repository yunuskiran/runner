# Schedule operations, bulk retry and plugin payload forms

## Intent

The engine is strong; day-to-day operation is not. The user approved all of the following, plus the already planned
[durable flow steps](2026-12-21-flow-durable-steps-design.md). Order: schedules, bulk retry, forms, flows.

## 1. Schedule operations

- A schedule has an optional name, can be edited, paused, resumed and run now. Edits use a revision (stale edit = 409).
- Resuming continues from the next future occurrence. Occurrences missed while paused are not replayed.
- "Run now" adds one job and does not move the calendar.
- Every occurrence is recorded in `ScheduleRuns` (due time, job, missed flag). The dashboard shows recent runs and the
  next five occurrences.
- **Deadline alert:** optional `deadlineSeconds` (60 s – 24 h). An occurrence must have *succeeded* by due time + deadline,
  otherwise one `schedule_missed` alert goes to the existing alert outbox. This includes occurrences that never became a
  job (full queue, paused package, Skip policy).
- The check runs in the leased scheduler. The run row changes in the same transaction as the alert insert, so two
  schedulers cannot alert twice. If every node is down nothing can alert; an external health check is still needed.
- Schema: **core version 13** (`ScheduleRuns`, new `Schedules` columns, `Alerts.ScheduleId`). Version numbers are a shared
  ledger: 2–7 and 13 are core, 8–12 are modules.

## 2. Job search and bulk retry

- `GET /api/jobs` filters by state, type, queue, error code and creation time.
- `POST /api/jobs/bulk-retry` takes the same filter (state `DeadLetter` or `Cancelled`) and retries at most 1000 jobs per
  call, oldest first, within free capacity, with the single-retry rules. It returns `processed` and `remaining`.
- DbQueue topic deliveries are left out: they must take their session back first, which the queue's own requeue does.

## 3. Plugin payload forms

- `runner.manifest.json` may contain `payloadSchema`, a flat JSON Schema subset: `string`, `integer`, `number`, `boolean`,
  with `title`, `description`, `default`, `enum`, `format` (`date`, `date-time`), length and range limits, and `required`.
- Unsupported keywords are refused at install, so nothing in a schema is silently unenforced.
- The server validates payloads when a version is pinned: jobs, schedules and workflows. Packages without a schema behave
  as before.
- The dashboard draws the form; the JSON editor stays available.

## Approaches

- **Deadline tracking:** a run table (chosen) keeps overlapping occurrences apart and gives history. One "last success"
  column on the schedule is smaller but cannot tell two open occurrences apart. An external monitor needs new
  infrastructure.
- **Bulk retry:** a server-side filter (chosen) covers failures beyond the visible page. Client-side loops over IDs hit
  the page size and the rate limits.
- **Forms:** schema in the manifest (chosen) needs no plugin code to run at install. Reflection over a payload type would
  tie the SDK to one serializer.

## Constraints

No new NuGet packages, no in-memory coordination, no payloads in audit records, SQL for all three providers.
