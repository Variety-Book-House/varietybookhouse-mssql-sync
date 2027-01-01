# HTTP contract: `POST /api/sync/products`

The wire format below is the same in both sync modes (`"mode": "polling"`, the default, and `"mode": "triggers"`). Only the source of "what changed" and the place where the outcome is recorded differ; both are described next to the tables. Polling mode reuses `PayloadBuilder`, `SyncEngine` and `HttpSyncApi` unchanged: its pending products are fed to the engine as synthetic log entries (`LogId` = `Product_ID`, `Op` `I` or `U`) by `PollingChangeStore`, so every rule below holds in both modes.

The source of truth is the website route: `src/app/(main)/api/sync/products/route.ts` and `src/lib/sync/product-sync.ts` in `varietybookhouse-website`. This page describes what the service sends and how it treats each answer. If the route changes, update this page, `HttpSyncApi`, and `SyncEngine` together.

## Request

```
POST {api.baseUrl}/api/sync/products            (live)
POST {api.baseUrl}/api/sync/products?dryRun=1   (dry run: same matching, no writes)
Authorization: Bearer <api key>                  (website env var MSSQL_SYNC_API_KEY)
Content-Type: application/json
```

Body: `{ "items": [ ... ] }`, 1 to 200 items (the service sends `sync.batchSize`, default 100).

| Field | Type | Sent when | Source in MSSQL |
|---|---|---|---|
| `mssqlProductId` | int | always | `Product_Info.Product_ID` |
| `action` | `"created"` \| `"updated"` | always | triggers: `created` if any log row for the product is `Source='P', Op='I'`, else `updated`. polling: `created` if the product is not in the state file (never settled), `updated` if its hash differs from the settled one. `catchup` sends every product as `created` |
| `barcode` | string | always | `Product_Barcode`, trimmed. Empty, whitespace or `0` is never sent |
| `barcodeShared` | bool | always | true when another `Product_Info` row with the same barcode has a higher `Product_ID` |
| `stock` | int | always, unless `Qty` is not numeric | `Admin_Stock.Qty`, floored, clamped to >= 0 |
| `title` | string | `created` only | `Product_Title`, trimmed |
| `mrp` | number | `created` only | `Pro_MRP` (the website rounds it) |
| `author` | string | `created` only | `Author_Master.Author` via `Author_Id` |
| `publisher` | string | `created` only | `Publication_Master.Publication` via `Publication_Id` |
| `subject` | string | `created` only | `Subjaect_Master.Subjaect` via `Subjaect_Id` |

Rows that the nightly reconcile puts into the log look exactly like trigger rows, so the website sees no difference: a product with no stored hash is logged `(P, I)` and sent as `created`; a product whose hash differs is logged `(P, U)` and sent as `updated` (stock only). The reconcile adds no field, route or status; it only decides which products enter the log (see the README, "Nightly reconcile").

In polling mode the same applies without the log: a product the state has never settled is sent as `created`; one whose hash differs as `updated`; a product that disappeared from `Product_Info` is dropped from the state and not sent.

Text values `NA`, `N/A` (any case) and blank are left out. Deleted MSSQL products are never sent. The website changes **only stock** on products it already has, so `updated` items carry nothing else.

## Response (HTTP 200)

```json
{ "dryRun": false,
  "summary": { "updated": 1, "inserted": 0, "...": 0 },
  "results": [ { "mssqlProductId": 42, "status": "updated", "productId": "uuid" } ] }
```

`results` is in request order. An item that failed validation may have `mssqlProductId: null`; the service then matches it by position.

## How the service handles each answer

| Answer | Meaning | What happens to the item's log rows |
|---|---|---|
| `updated` | stock written on the matched product | deleted |
| `inserted` | new inactive product created | deleted |
| `skipped_unmatched` | no website product has this barcode (and not `created`) | deleted |
| `skipped_ambiguous` | barcode shared in MSSQL, or on several website rows | deleted |
| `skipped_insert_disabled` | new product, but `MSSQL_SYNC_ALLOW_INSERT` is not `true` | deleted |
| `skipped_no_change` | matched, but no stock was sent | deleted |
| `invalid` | item failed validation | moved to `dbo.VBH_Change_Dead`, `LastError = 'invalid: <reason>'` |
| `error` | database error on the website for this item | `Attempts + 1`; at `sync.maxAttempts` (3) moved to `VBH_Change_Dead` |
| unknown status / no result for the item | contract drift | handled like `error` |
| HTTP 400, 413, 422 | body rejected: a bug in this service | that chunk's rows moved to `VBH_Change_Dead` (`request rejected: ...`); other chunks continue |
| HTTP 401, 403 | wrong API key | cycle stops, rows untouched, attempts not counted, error logged, backoff |
| HTTP 404, 405 | wrong `api.baseUrl`, or the route is not deployed | as 401 |
| HTTP 503 | `MSSQL_SYNC_API_KEY` not set on the website | as 401 |
| HTTP 5xx (other), 408, 429, timeout, network error, unreadable 200 | website or network trouble | cycle stops, rows untouched, attempts not counted, backoff (5 s doubling to 5 min) |

### What "settled" means in polling mode

The log rows of triggers mode do not exist; the state file (see the README, "Polling mode") plays their part. The answer of the website is recorded there exactly when triggers mode would delete, retry or move the log rows:

| Answer | Log rows in triggers mode | State in polling mode |
|---|---|---|
| `updated`, `inserted`, `skipped_*` | deleted (and the hash recorded for the reconcile) | hash stored as settled; attempts cleared; any old dead letter removed |
| `invalid` | moved to `VBH_Change_Dead` (hash recorded) | dead-letter entry `invalid: <reason>` **and** hash stored as settled: not sent again until the product changes |
| `error`, unknown status, no result for the item | `Attempts + 1`; at `sync.maxAttempts` moved to `VBH_Change_Dead` (hash not recorded) | attempts + 1 (kept in the state); at `sync.maxAttempts` a dead-letter entry `error after N attempts: ...`, hash not stored |
| HTTP 400, 413, 422 | chunk's rows moved to `VBH_Change_Dead` | chunk's products get a dead-letter entry `request rejected: ...`, hash not stored |
| HTTP 401, 403, 404, 405, 503 | cycle stops, rows untouched | round stops, nothing changes for unanswered products; the loop backs off (and forgets the stored probe so the next round is a full pass) |
| HTTP 5xx, 408, 429, timeout, network error, unreadable 200 | cycle stops, rows untouched | as above |
| product gone from `Product_Info`, or barcode empty / `0` | log rows deleted, nothing sent | removed from the state (or settled without sending when it vanished between the pass and the payload read), nothing sent |

A dead-lettered product whose hash has not changed is not sent again for 24 hours; it is sent at once if it changes, and again after 24 hours otherwise (the counterpart of the nightly reconcile retrying products that ended in `error`). The hash that is stored is the one read by the full pass before the payload rows were loaded, so the state is never newer than what was sent. HTTP-level failures never count attempts.

Other rules (triggers mode; polling mode has no log rows):

- After a chunk is processed, the products whose answer settled them (`updated`, `inserted`, any `skipped_*`, and `invalid`) get their current hash written to `dbo.VBH_Sync_Hash`, which is what the reconcile compares against. Products dead-lettered after repeated `error` answers, rejected chunks (400/413/422) and dry runs record nothing. A failure to record never fails the cycle.
- Log rows are deleted or moved only after the response for their chunk is processed, and only by `LogId`. Rows that the triggers log while a request is in flight stay for the next cycle.
- Products with no `Product_Info` row (deleted) and products with an empty or `0` barcode are not sent. Their log rows are deleted straight away.
- A dry run (`--dry-run`) sends `?dryRun=1` and changes nothing in MSSQL.
- `check` sends a dry-run probe: one `updated` item with barcode `__vbh_ping__` and expects `skipped_unmatched`.
