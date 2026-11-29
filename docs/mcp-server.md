# OVDB MCP server — design

Status: design, nothing built yet (2026-11-29).

An [MCP](https://modelcontextprotocol.io) server inside `OV_DB` so an AI assistant (Claude Code,
Claude Desktop, claude.ai) can answer questions about a user's travel, help plan trips against
what they have already ridden, and — carefully — add trips and tidy data. It reuses OVDB's own
services and the user's own data; it adds no new data source.

## 1. Principles

1. **Few, broad tools.** Every tool description sits in the model's context on every turn, and
   with dozens of narrow tools it picks the wrong one more often. v1 has about fifteen.
2. **Aggregate on the server.** A model summing thousands of rows wastes tokens and makes
   mistakes. `query_trips` takes a `group_by` and returns the totals.
3. **Facts with their evidence, never inferred claims.** OVDB does not model "a ride from A to
   B": routes, stopping patterns and legs differ. Tools report per station and per trip, with how
   each fact is known (§5), and the model words its answer to match.
4. **Writes are two-step and undoable.** `prepare_*` returns a diff and warnings and saves
   nothing; `apply_change` commits it; `undo_change` reverts it (§6).
5. **One place for business rules.** Tool handlers call the same services as the controllers.
   Where the logic still lives in a controller, it moves into a service first (§9) — never copied.
6. **OSM is the only geometry source.** No straight-line or router fallback: when no OSM relation
   fits, the tool says so and saves nothing. Timetable data stays with Träwelling (which takes it
   from Transitous); the MCP server does not call Transitous itself.
7. **Read-only by default.** A token's scope is read unless the user grants write.

## 2. Transport and hosting

- The official C# SDK: `ModelContextProtocol.AspNetCore`, mapped in `Startup.Configure` with
  `MapMcp("/mcp")`. Streamable HTTP, **stateless** (no server-held session), so it survives a
  container restart and needs nothing sticky behind the reverse proxy.
- Tools are classes in `OV_DB/Mcp/` with `[McpServerToolType]`/`[McpServerTool]`, resolved per
  request from DI, so they get a scoped `OVDBDatabaseContext` and the existing services.
- Server instructions are sent at `initialize` (§7).
- Everything under `/mcp` is excluded from the SPA fallback and from Swagger.

## 3. Authentication and rate limits

**Personal access tokens**, per user, created and revoked on the profile page.

- New table `McpTokens`: `Id`, `UserId`, `Name` (e.g. "Claude Code laptop"), `TokenHash`
  (SHA-256; the token is shown once), `Prefix` (first 8 chars, to recognise it in the list),
  `CanWrite`, `CreatedAt`, `LastUsedAt`, `RevokedAt`.
- Sent as `Authorization: Bearer ovdb_pat_…`. A separate authentication scheme (`"mcp"`) applies
  only to `/mcp`; it does not accept the app's JWTs, and the app's endpoints do not accept PATs.
- The handler resolves the token to a `ClaimsPrincipal` with the same user-id claim the app uses,
  so `User.GetUserId()` and every ownership filter work unchanged. Write tools check `CanWrite`.
- **Not** accepted as a query parameter: tokens in URLs end up in proxy and access logs.
- **Later (not v1):** OAuth 2.1 with dynamic client registration, which claude.ai custom
  connectors require. PATs cover Claude Code and Desktop, which can send a header.

### Rate limits

The worry is not abuse (a token is personal) but a looping agent: the same query fifty times, or
an Overpass call per stop. Two layers, because stateless MCP is one `POST /mcp` per tool call and
the app's rate limiter (the `"auth"` policy in `Startup`) only sees HTTP requests, not tools.

1. **HTTP, per token** — a new `"mcp"` policy, partitioned by token id: 120 requests/minute,
   sliding window, no queue. The outer guard.
2. **Per tool group, per token** — a call filter in the MCP pipeline with a
   `PartitionedRateLimiter` keyed by (token, group). A refusal is returned as a **tool error**
   (`isError`, "OSM lookups are limited to 6 per minute; try again in 40 s"), not an HTTP 429:
   models read and respect the message, while a transport error tends to make them retry blindly.

| Group | Tools | Limit per token |
| --- | --- | --- |
| Read | overview, lookup, analysis, `traewelling_inbox` | the HTTP limit only |
| OSM | `osm_*`, `line_history` and `prepare_import_route` when not cached | 6/minute; cache hits are free |
| Images | `render_map` and the image in a preview | 20/minute |
| Writes | `prepare_*`, `apply_change`, `undo_change` | 30/minute |

Plus, shared by everything:
- **Overpass concurrency.** `OverpassService` has endpoint fallback and cooldowns but no cap on
  parallel requests; public instances give about two slots per client. A global
  `SemaphoreSlim(2)` in `OverpassService` protects the web importer as much as the MCP server.
- **Query timeouts.** `query_trips` and `station_history` run with a 15 s command timeout and a
  500-row cap, so one heavy filter cannot tie up the database.

## 4. Conventions every tool follows

- **Whose trips.** A user's trips are route instances whose route is on one of the user's maps
  (`Route.RouteMaps.Any(rm => rm.Map.UserId == userId)`), each counted **once**. A trip can be on
  several maps — through its route (`RouteMap`) and directly (`RouteInstanceMap`) — so summing
  per map double-counts. Aggregates are over distinct trips; `maps` is a filter, never a sum.
- **Distance** is the route's `OverrideDistance` when it is set and positive, otherwise
  `CalculatedDistance`, in km — the rule `StatsController` already uses. Every aggregate says so.
- **Times** are station-local with their UTC offset (`2025-05-03T14:02+02:00`), via
  `TimezoneService`. Dates are calendar days.
- **Every result echoes what it counted**: the filter as applied, the dedup rule, the units.
- **Ids, names and links.** Every entity carries its id, display name and an app link
  (`https://ovdb.infinityx.nl/...`), so the model can cite and the user can click.
- **Compact JSON**: empty fields dropped, no geometry unless asked for.
- **Limits, not paging.** Lists take a `limit` with a clamped maximum and return `total`; when
  truncated, the result says which filter would narrow it.
- **Errors say what to do next**: "'Hengelo' matches 3 stations: pass station_id", not a code.
- **Annotations**: read tools `readOnlyHint: true`; `prepare_*` are read-only too (they save
  only a pending change); `apply_change`/`undo_change` are `destructiveHint: true`.
- **Language**: names in the user's `PreferredLanguage` where both exist (`Name`/`NameNL`).

## 5. Evidence: what OVDB can and cannot say about a station

This is the part to get right, because the obvious question — "have I been here?" — has
several honest answers.

| Source | What it says | Strength |
| --- | --- | --- |
| `StationVisit` with level `EntryExit` | The user got on or off here (first date, first trip) | Confirmed by the user |
| `StationVisit` with level `Stopped` | A train the user was on stopped here (first date, first trip) | Confirmed by the user |
| `StationTripMatcher`, `VisitEvidence.RouteEndpoint` | The trip's route starts or ends here (by name, or endpoint within 300 m) | Strong: on the platform |
| `StationTripMatcher`, `VisitEvidence.Proximity` | The trip's line passes within 300 m | Weak: cannot tell stopping from passing through |
| `StationTripMatcher.MatchStopsAsync` on OSM stop members, `VisitEvidence.Stopover` | A **planned** line's train calls here, per OSM | About the plan, not about the past |

What OVDB does **not** have: per-trip calling patterns for past trips. Träwelling stopovers are
used once, at import, to suggest stations, and are not stored per trip. So for a past trip that
only passed a station, the server must say "passed, unknown whether it stopped" — unless the
station's `StationVisit` names that trip as the first stopped or first entry/exit trip.

Tools return these as separate fields (`visit`, `trips[].evidence`), never merged into one
"visited" flag.

## 6. Writes: prepare, apply, undo

New table `McpChanges`: `Id` (GUID), `UserId`, `TokenId`, `Kind`, `Request` (JSON), `Preview`
(JSON shown to the user), `Before` (JSON snapshot of every row the change touches), `Status`
(`Prepared`, `Applied`, `Undone`, `Expired`, `Failed`), `CreatedAt`, `ExpiresAt`, `AppliedAt`,
`UndoneAt`.

- `prepare_*` validates exactly as the save would, builds the preview and the warnings, stores a
  `Prepared` row and returns `{ change_id, summary, diff, warnings, expires_at }`. Nothing else
  is written. A prepared change expires after 15 minutes.
- `apply_change(change_id)` re-validates (the data may have moved on), snapshots `Before`,
  commits through the service in one transaction, and returns links to what changed. Applying an
  expired, applied or foreign change fails with a reason.
- `undo_change(change_id)` restores `Before`, for 7 days, **only if the touched rows still hold
  the values the change wrote**; if the user has edited them since, it refuses and says which.
  Changes that cannot be undone say so in their preview, before they are applied.
- The table doubles as an audit log of everything an assistant changed; the profile page lists
  it next to the tokens.

Warnings `prepare_add_trip` must produce:
- a trip on the same route on the same day already exists;
- a trip in the same time window exists (a Träwelling import of the same journey, logged in
  legs or on a different route);
- a pending Träwelling inbox status overlaps — importing that is better than adding a manual trip;
- the trip's date is in the future, or its times are inconsistent with the date.

## 7. Server instructions (sent at initialize)

Short, and only what the model cannot guess:

> OVDB records public-transport trips. A **route** is a line geometry (from OSM) with a name,
> type and operator; a **trip** is one ride on a route on a date, optionally with times; a
> **map** is a user's collection of routes; a **region** is an OSM area (country, province…).
> Count trips once: a trip can appear on several maps. Distances are km, per route. Resolve
> names with `resolve` before using ids. "Visited" has levels: got on/off, stopped, or only
> passed — report which. Every write is `prepare_*` → show the user the preview → `apply_change`
> only after they agree. Never invent geometry: if no OSM relation fits, say so.

## 8. Tools (v1)

### Overview and lookup

**`get_profile()`** — maps (id, guid, name, default, completed), the user's route types (name,
colour, `IsTrain`), first and last trip date, trip count and km, tags and property keys in use,
Träwelling connection state and last sync. One call and the model knows the user's vocabulary.

**`resolve(query, kind, near_lat?, near_lng?, limit?)`** — `kind` is `station`, `operator`,
`route`, `region`, `map` or `tag`. Returns candidates with what tells them apart: country flag
and region path for stations and regions, all `Operator.Names`, a route's from/to/line number
and type, whether the user has visited a station.

### Analysis

**`query_trips(filter, group_by?, metrics?, sort?, limit?)`** — the workhorse.
- `filter`: `from`/`to` dates, `maps`, `route_types`, `operators`, `regions` (with sub-regions),
  `stations` (a trip's route starts, ends or passes there; evidence per §5), `routes`,
  `line_number`, `tags`, `properties` (key, optional value), `source` (`traewelling`/`manual`).
- Without `group_by`: a list of trips (date, times, route, type, operator, km, delays, link).
- With `group_by` — `year`, `month`, `weekday`, `hour`, `route_type`, `operator`, `country`,
  `region`, `route`, `line_number`: one row per group with `metrics` from `count`, `km`,
  `hours`, `avg_speed_kmh`, `avg_departure_delay_min`, `avg_arrival_delay_min`, `distinct_routes`.

**`get_journey(date? | trip_ids?)`** — the trips of one day (or the given ones) in time order,
with transfer times between them and the stations where they connect. A journey is how people
remember travel ("my trip to Berlin last May").

**`station_history(station_ids? | region_id?, limit?)`** — `station_ids` is a list (at most 50):
the usual question is a handful of stations ("these five I'm considering"), and one call
beats five. Per station: the `StationVisit` (level, first dates, first trips), how many of the
user's trips reached it by each evidence level, and the latest one. With a single id, the trips
themselves are listed too. For a region: visited and unvisited stations with counts per visit
level; unvisited stations reuse the query behind `StatsController.GetMissingStations`.

**`get_summary(map?, year?)`** — the existing year-in-review, achievements and punctuality
results, from the code behind `StatsController`, trimmed to what reads well as text.

### Planning

**`line_history(osm_relation_id, from_stop?, to_stop?)`** — for a planned line (or a section of
it), its stops in order. Each stop is matched to an OVDB station (`MatchStopsAsync`) and carries:
the user's `StationVisit` for it, and the user's trips that reached it with their evidence (§5).
It does not merge these into "you have ridden this stretch": it lists the facts, and the model
says, for example, "Zutphen and Winterswijk you got on or off at; Lichtenvoorde and Groenlo only
show up as passed on the 2023 trip, so it may have run through without stopping".

### OSM

Both reuse `ImporterController`'s Overpass queries through `OverpassService` (shared User-Agent,
endpoint fallback, the `OsmCache`), moved into a service (§9).

**`osm_find_lines(ref?, network?, operator?, station_id?, route_type?, date?)`** — route
relations with id, name, ref, from, to, operator, network, colour and stop count. `date` uses
Overpass's attic data, as the importer already does.

**`osm_line_stops(osm_relation_id, date?)`** — the relation's stops in order, each with its
matched OVDB station id and whether the user has visited it. Input for `prepare_import_route`.

### Träwelling

**`traewelling_inbox(kind, limit?)`** — `kind` is `unimported`, `conflicts` or `alerts`; the
results of the existing `TrawellingService` methods, with the suggested route where the inbox
already has one.

### Writes

All return a pending change (§6). Write scope required.

**`prepare_add_trip(route_id, date, start_time?, end_time?, tags?, properties?, extra_maps?)`** —
a trip on an existing route. Goes through the same save path as `PUT api/routes/instances`.
Undo deletes the trip, and reverts any station visits it marked.

**Station visits, always confirmed.** The web app answers a saved trip with station suggestions
(`stationSuggestions`, never stored); the preview carries the same proposals: the route's
endpoints as *got on/off*, stations matched from a calling pattern as *stopped*, each with
whether it is new or would only move a first date earlier. Stations the line merely passes are
never proposed. The model shows them and asks; `apply_change(change_id, station_visits)` then
takes `none` (the default), `all`, or a list of station ids. The visits are written through
`StationVisitService.MarkFromTripAsync`, dated from the trip, and their prior state goes into
`Before`, so undo restores them.

**`prepare_import_route(osm_relation_id, from_stop, to_stop, route_type, maps?, date?)`** — a new
route from an OSM section, through the same path as `POST api/importer/addRoute`, including
region assignment. `addRoute` puts the route on the user's default map; `maps` and
`route_type` are set in the same change, so the route never sits half-configured. Can be combined with a trip in one change (`then_add_trip`), the usual case.
Undo deletes the route only if no other trip has been added to it since.

**`prepare_edit_routes(route_ids, changes)`** — bulk edits across many routes; the preview lists
each route's before and after. Undo restores every route's previous values. `PUT
api/routes/editmultiple` supports route type, maps and the date of a single-trip route today;
v1 adds operator and line number to the shared service (§9), since those are what "fix
incomplete data" mostly needs.

**`prepare_traewelling_action(status_id, action, route_id?)`** — `import` (onto a route),
`ignore`, `apply_times`, `reimport`, `dismiss`. Undo: `ignore` and `apply_times` can be undone;
`import` can be undone by deleting the trip — the status is then no longer imported, and the
next sweep (or a resync, for an old status) puts it back in the inbox; the preview states which.

**`apply_change(change_id, station_visits?)`**, **`undo_change(change_id)`**,
**`list_changes(limit?)`**.

`prepare_add_trip` and `prepare_import_route` include a rendered preview (below): the new
route or trip drawn over the user's existing routes. The model can see a wrong OSM section — a
branch line, the wrong direction's stops — before anything is saved, and so can the user.

### Images

**`render_map(subject, size?, theme?)`** — a PNG returned as MCP image content, plus a link to
the same view in the app. `subject` is one of:
- `trips`: the same `filter` as `query_trips`, routes coloured by their route type's `Colour`;
- `journey`: a date or trip ids, legs numbered in order;
- `line`: an OSM relation (section) from `line_history`, the planned line dashed, its stops
  coloured by evidence (got on/off, stopped, passed only, never) with a legend;
- `stations`: station ids, coloured by visit level (unvisited ones drawn too, since that is
  the question).

**A diagram, not a map.** No background at all: the lines, the user's visited stations, a scale
bar and a legend on a plain canvas. Orientation comes from station names, and the user's own
stations are the names that mean something to them. No tiles, no place-name dataset, no region
geometry: nothing external that can be slow, down, or need terms checked. (A prototype on
public OSM data, 2026-11-29, compared this with `Region.Geometry` outlines and with raster
tiles. Outlines failed at every scale — OSM admin boundaries include territorial waters, so
coasts sit far out at sea, and at city scale the view is one blank province. Tiles helped only
at city scale. The bare diagram read well at country, province, city and journey scale.)

- **Which stations are drawn:** visited stations (`StationVisit`) on or near the drawn lines.
  At country scale only the labelled ones get a dot; closer in, every visited station does.
- **Which get a label**, greedily by rank, as long as the label does not collide with one
  already placed (four candidate positions around the dot): got on/off (`EntryExit`, bold,
  open dot) first, then stations where several drawn routes meet, then the rest. At country
  scale only the first two groups are labelled.
- **Journey:** stations carry their times ("Arnhem Centraal 09:51 / 10:01"), legs are numbered.
- **Size follows the subject:** the canvas takes the subject's aspect ratio within the size
  budget (a long east–west journey gets 900×450, not a mostly empty 800×600).

Rendering is in-process with SixLabors.ImageSharp.Drawing, which `ImagesController` already uses
for the map badge (fonts via `FontLoader`): Web Mercator projection fitted to the bounds,
NetTopologySuite to simplify geometry to the pixel size, label collision boxes as in the
prototype.

Sizes: about 480,000 pixels by default (800×600 or the subject's aspect ratio), at most four
times that. An image costs the model tokens in proportion to its area (800×600 ≈ 650), which is
why the default is modest. Images are cached briefly by (user, subject, size, data version), so
asking again is free.

### MCP prompts

Offered in the client's prompt picker, each a short template that names the tools to use:
"Year in review", "Plan a day out with new stations from …", "Triage my Träwelling inbox",
"Find and fix incomplete data" (routes without type, operator or region; trips without times).

## 9. Groundwork in the existing code

Before the tools, so the rules stay in one place:

- **`RouteInstanceService`**: the body of `RoutesController.UpdateInstance` (validation,
  ownership, maps, properties, Träwelling status linking, station suggestions), called by both
  the controller and `prepare_add_trip`/`apply_change`.
- **`OsmLineService`**: `ImporterController`'s find, network, stops, read-section and addRoute
  logic, called by the controller and the OSM tools.
- **`RouteBulkEditService`**: `RoutesController.UpdateMultipleRoutes`, extended with operator and line
  number.
- **`TripQueryService`**: the filter and aggregation behind `query_trips`. The stats endpoints
  can move onto it later; v1 does not touch them.
- A `ValidateOnly` mode (or a dry-run result type) on the save paths, so `prepare_*` runs the
  exact validation without writing.
- **`MapRenderService`**: projection, simplification and drawing, built from what
  `ImagesController` does for the badge.

**Database portability.** The order relative to the Postgres migration
(`docs/postgres-migration-plan.md`) hardly matters: that plan replaces all migrations with one
baseline generated from the model, so tables added before it are simply part of the baseline.
Two rules keep it that way:
- No raw SQL and no provider-specific `EF.Functions` (the codebase has none today). JSON columns
  (`McpChanges.Request`/`Preview`/`Before`) are plain strings, not `json`/`jsonb`.
- All name matching (`resolve`, the name filters in `query_trips`) goes through one helper. On
  Postgres, text comparison is case-sensitive; the plan still has to choose between an ICU
  collation and `ILike`, and later adds `pg_trgm`/`unaccent`. With one helper, `resolve` follows
  that choice in one place — and gets "Munchen" → "München" for free once `unaccent` lands.

## 10. Not in v1

- **Network tools** (`network_completion`, `network_missing`, km of new track for a planned
  line): they belong on the read path of the unmerged `network-completion` branch
  (`docs/region-network-completion.md` there). Until that lands, nothing measures track km —
  no stopgap buffer-and-intersect that the branch would replace.
- Deletes (beyond undo), managing maps and route types, station visit marking on its own (only
  as part of adding a trip, confirmed), Telegram.
- OAuth 2.1 (§3).
- Raw OData or SQL passthrough: `query_trips` covers the questions without exposing the schema.
- Transitous.

## 11. Testing (OV_DB.Tests)

- Token handler: hash match, revoked, read-only token on a write tool, wrong scheme on `/mcp`
  and PAT on `/api`.
- `query_trips`: a trip on two maps counted once; override distance; grouping by year across a
  timezone boundary.
- Evidence: a station reached only by proximity is never reported as stopped; a `StationVisit`
  naming the trip upgrades it.
- Changes: apply re-validates; expired and foreign changes fail; undo refuses after a later edit;
  undo of an imported route refuses once another trip uses it.
- `prepare_add_trip` warnings: same route same day, overlapping time window, pending inbox status.
- Station visits on add: `none` writes nothing, a list writes only those, undo restores a visit
  whose first date the trip had moved earlier.
- `station_history` with several ids returns one row per id, unknown ids reported, not dropped.
- Rate limits: the seventh uncached OSM call in a minute is a tool error with a wait time; a
  cache hit is not counted.
- `render_map`: bounds fit the subject, an empty subject says so instead of drawing a blank map,
  output stays within the size cap, no two labels overlap, an `EntryExit` station in view is
  always labelled.
- An end-to-end test over the SDK's in-memory transport: list tools, call `get_profile`.

## 12. Rollout

1. Groundwork services (§9), with the controllers switched over and behaviour unchanged.
2. Tokens, rate limits, the `/mcp` endpoint, read tools, server instructions. Try it from Claude
   Code against the dev database.
3. `render_map`.
4. `McpChanges` and the write tools, with their rendered previews; profile page for tokens and
   the change log.
5. MCP prompts; production.
6. Later: OAuth for claude.ai, then the network tools once `network-completion` is merged.