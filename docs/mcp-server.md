# OVDB MCP server — design

Status: **steps 1 to 3 of the rollout (§12) are built, and the first half of step 4**, on branch
`mcp-server` (2026-11-30): tokens, `/mcp`, thirteen read tools, and four kinds of change that are
prepared, applied and can be undone: adding a trip (or importing a Träwelling check-in as one),
importing a route from OpenStreetMap with its first trip, marking a station visited, and
changing trips' properties. The other Träwelling actions are still design. Reviewed against the code and the C#
SDK (2.4.0); where building step 1 changed a detail, the text below says what was built.

An [MCP](https://modelcontextprotocol.io) server inside `OV_DB` so an AI assistant (Claude Code,
Claude Desktop, claude.ai) can answer questions about a user's travel, help plan trips against
what they have already ridden, and — carefully — add trips and tidy data. It reuses OVDB's own
services and the user's own data; it adds no new data source.

## 1. Principles

1. **Few, broad tools.** Every tool description sits in the model's context on every turn, and
   with dozens of narrow tools it picks the wrong one more often. v1 has seventeen.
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

- The official C# SDK: `ModelContextProtocol.AspNetCore` (2.4.0 at the time of writing), mapped
  in `Startup.Configure` with `MapMcp("/mcp")` inside `UseEndpoints`, ahead of the SPA fallback.
  Streamable HTTP with `SessionMode = HttpServerSessionMode.Stateless`, set explicitly (it is
  the SDK's default, and the forward-compatible mode for protocol revision `2026-07-28`): no
  server-held session, so it survives a container restart and needs nothing sticky behind the
  reverse proxy.
- Tools are classes in `OV_DB/Mcp/` with `[McpServerToolType]`/`[McpServerTool]`, resolved per
  request from DI, so they get a scoped `OVDBDatabaseContext` and the existing services. The
  user arrives as an injected `ClaimsPrincipal`.
- **Results are DTOs, never entities.** The SDK serialises with System.Text.Json while the app's
  controllers use Newtonsoft with loop handling; an entity or an NTS geometry in a tool result
  would cycle or run to megabytes.
- Server instructions (§7) are sent by the server, but revision `2026-07-28` drops the
  `initialize` handshake and clients differ in whether they show instructions to the model. So
  the rules that matter are **also** in the tool descriptions and, where it applies, in results.
- A switch, `Mcp:Enabled` (off by default), next to the existing `Features:` settings. Off means
  `/mcp` is not mapped and the profile page hides tokens.
- To check on first deploy: the Synology reverse proxy and `UseResponseCompression` must not
  buffer or compress streamed (`text/event-stream`) responses from `/mcp`.

## 3. Authentication and rate limits

**Personal access tokens**, per user, created and revoked on the profile page.

- New table `McpTokens`: `Id`, `UserId`, `Name` (e.g. "Claude Code laptop"), `TokenHash`
  (SHA-256; the token is shown once), `Prefix` (`ovdb_pat_` plus the first 8 characters of
  the random part, to recognise it in the list),
  `CanWrite`, `CreatedAt`, `LastUsedAt` (updated at most once every few minutes, not on every
  call), `RevokedAt`.
- Sent as `Authorization: Bearer ovdb_pat_…`. A separate authentication scheme (`"mcp"`) applies
  only to `/mcp`; it does not accept the app's JWTs, and the app's endpoints do not accept PATs.
- The handler resolves the token to a `ClaimsPrincipal` with the same user-id claim the app uses
  (`ClaimTypes.NameIdentifier`), so `User.GetUserId()` and every ownership filter work
  unchanged. It **never** carries the `admin` claim, even for an admin's token: nothing reached
  through MCP can take an admin path.
- Write scope is a claim plus a policy: write tools carry `[Authorize(Policy = "McpWrite")]`,
  enforced by the SDK's `AddAuthorizationFilters()`. No hand-written checks per tool.
- **Not** accepted as a query parameter: tokens in URLs end up in proxy and access logs.
- **Later (not v1):** OAuth 2.1 with dynamic client registration, which claude.ai custom
  connectors require. PATs cover Claude Code and Desktop, which can send a header.

### Rate limits

The worry is not abuse (a token is personal) but a looping agent: the same query fifty times, or
an Overpass call per stop. Three guards, each where the cost is — no per-tool-group machinery:

- **HTTP, per user** — a new `"mcp"` policy next to the existing `"auth"` one: 120
  requests/minute, sliding window, no queue. The rate limiter runs before authentication, so
  it keys on the tokens the authentication handler has seen sign in: such a token gets its
  user's budget, shared by all their tokens. Everything else — no token, a made-up or revoked
  one, a token's very first request — shares its address's budget, so guessing tokens cannot
  open a fresh budget per guess.
- **OSM, per user, inside `OsmLineService`** — 6 uncached Overpass-backed lookups a minute; cache
  hits (35 minutes) are free, and a lookup that found OpenStreetMap unreachable still counts.
  Because the limit lives in the service, the refusal comes back as a normal **tool error**
  ("OSM lookups are limited to 6 per minute; try again in 40 s"), which a model reads and
  respects — a transport-level 429 tends to make it retry blindly. Only callers that pass a
  user id are limited: the web importer is not.
- **Overpass concurrency.** Already there: `OverpassService` holds a global semaphore
  (`Overpass:MaxConcurrentRequests`, 2 — about what a public instance gives one client), which
  protects the web importer and will cover the OSM tools too. Nothing to add.

And **query timeouts**: `query_trips` and `station_history` run with a 15 s command timeout and
a 500-row cap, so one heavy filter cannot tie up the database.

## 4. Conventions every tool follows

- **Whose trips.** A user's trips are route instances whose route is on one of the user's maps
  (`Route.RouteMaps.Any(rm => rm.Map.UserId == userId)`), each counted **once**. That is the one
  rule, used everywhere. A trip can *additionally* be put on other maps of the same user
  directly (`RouteInstanceMap`), but only when its route is already on one of their maps: the
  save path enforces both halves (`UpdateInstance` refuses a route that is not on the user's
  maps, and keeps only the user's own map ids). Because a trip can so be on several maps,
  summing per map double-counts: aggregates are over distinct trips, and `maps` is a filter,
  never a sum.
  - `TrawellingService` also accepts "on my map directly" as ownership on its own; under the
    rule above that branch is redundant, and `TripQueryService` does not copy it.
  - One gap to close with the groundwork: `PUT api/routes/{id}` lets a user deselect every map,
    which takes the route — and its trips — off all their maps. It should refuse to remove the
    last one.
- **Distance** is the route's `OverrideDistance` when it is set and positive, otherwise
  `CalculatedDistance`, in km — the rule `StatsController` already uses. Every aggregate says so.
- **Times are clock-face times at the location**: what the station clock showed, exactly as
  stored (`StartTime`/`EndTime` are plain local times), written without an offset
  (`2025-05-03T14:02`) and labelled local. No conversion on the way out, so no timezone lookup
  per trip; hour and weekday groupings use the same values. Durations come from the stored
  `DurationHours`, which already accounts for a trip crossing a timezone. Dates are calendar
  days.
- **Every result echoes what it counted**: the filter as applied, the dedup rule, the units.
- **Ids, names and links.** Every entity carries its id, display name and an app link
  (`https://ovdb.infinityx.nl/...`), so the model can cite and the user can click.
- **Compact JSON**: empty fields dropped, no geometry unless asked for.
- **Limits, not paging.** Lists take a `limit` with a clamped maximum and return `total`; when
  truncated, the result says which filter would narrow it.
- **Errors say what to do next**: "'Hengelo' matches 3 stations: pass station_id", not a code.
- **No geometry in queries.** Read tools never load a route's `LineString` (megabytes on a long
  line, per row); only `render_map` and the matcher's index touch geometry.
- **Annotations**: read tools `readOnlyHint: true`; `prepare_*` are read-only too (they save
  only a pending change); `apply_change`/`undo_change` are `destructiveHint: true`.
- **Language**: names in the user's `PreferredLanguage` where both exist (`Name`/`NameNL`).
- **Tags are trip properties.** OVDB has one thing here, `RouteInstanceProperty` (a key with a
  text value or a yes/no). So there is one `properties` filter (key, optional value) and one
  `resolve` kind, `property` (`tag` is accepted as an alias) — no separate `tags`.
- **Names on the wire are snake_case**, parameters and result fields alike. The SDK publishes a
  tool parameter under its C# name, so the tool methods' parameters are snake_case in C# too.

## 5. Evidence: what OVDB can and cannot say about a station

This is the part to get right, because the obvious question — "have I been here?" — has
several honest answers.

| Source | What it says | Strength |
| --- | --- | --- |
| `StationVisit` with a first got-on/off date | The user got on or off here (first date, first trip) | Confirmed by the user |
| `StationVisit` with only a first stopped date | A train the user was on stopped here (first date, first trip) | Confirmed by the user |
| `StationVisit` with neither date | The user marked it visited; the level is not known yet | Confirmed, undated |
| `StationTripMatcher`, `VisitEvidence.RouteEndpoint` | The trip's route starts or ends here (by name, or endpoint within 300 m) | Strong: on the platform |
| `StationTripMatcher`, `VisitEvidence.Proximity` | The trip's line passes within 300 m | Weak: cannot tell stopping from passing through |
| `StationTripMatcher.MatchStopsAsync` on OSM stop members, `VisitEvidence.Stopover` | A **planned** line's train calls here, per OSM | About the plan, not about the past |

What OVDB does **not** have: per-trip calling patterns for past trips. Träwelling stopovers are
used once, at import, to suggest stations, and are not stored per trip. So for a past trip that
only passed a station, the server must say "passed, unknown whether it stopped" — unless the
station's `StationVisit` names that trip as the first stopped or first entry/exit trip.

Tools return these as separate fields, never merged into one flag: `visited` (`no`,
`got_on_off`, `stopped` or `visited_undated` — the user's own record) and, per trip, `evidence`
(`confirmed_got_on_off` / `confirmed_stopped` when the user's visit names that trip,
`route_endpoint`, `passed_nearby`).

The matcher's route index is built on first use (after a restart or a new route) and takes
longer than a tool call should hold a connection. A tool that needs it asks the existing
warm-up service to build it, waits up to 20 s, and otherwise answers "still building, ask again
in a minute" as a tool error.

## 6. Writes: prepare, apply, undo

New table `McpChanges`: `Id` (GUID), `UserId`, `TokenId`, `Kind`, `Request` (JSON), `Preview`
(JSON shown to the user), `Result` (JSON: the ids the change created and the few prior values
its undo needs), `Status` (`Prepared`, `Applied`, `Undone`, `Failed`), `CreatedAt`,
`ExpiresAt`, `AppliedAt`, `UndoneAt`. "Expired" is not stored: a prepared change past its
`ExpiresAt` reads as expired, so no job has to flip anything. `Status` is a concurrency token:
of two calls applying the same change at once, the second finds the status moved on and its
whole transaction rolls back.

- `prepare_*` validates exactly as the save would, builds the preview and the warnings, stores a
  `Prepared` row and returns `{ change_id, summary, diff, warnings, expires_at }`. Nothing else
  is written. A prepared change expires after 30 minutes.
- `apply_change(change_id)` re-validates (the data may have moved on), commits through the
  service in one transaction, records `Result`, and returns links to what changed. Applying an
  expired, applied or foreign change fails with a reason. (The app's database connection
  retries on failure, so the transaction runs inside EF's execution strategy and starts from a
  cleared change tracker each attempt.)
- `undo_change(change_id)`, for 7 days. **Undo is written per kind** — each kind has an
  obvious inverse (below) — not a generic snapshot-and-restore engine. Each
  undo first checks that what it would remove or reset is still as the change left it; if the
  user has edited it since, it refuses and says what changed. Changes that cannot be undone say
  so in their preview, before they are applied.
- The table doubles as an audit log of everything an assistant changed; the profile page lists
  it next to the tokens.

| Kind | Apply | Undo | Refuses when |
| --- | --- | --- | --- |
| Add trip | creates a trip; optionally marks station visits | deletes the trip; puts each visit it touched back (removed if it was new, first date and first trip restored if it had moved them) | the trip was edited since, or a station visit was later dated from this trip in the app (the delete would silently unlink it) |
| Import route | creates a route from OSM, on the chosen maps; optionally a trip | deletes the trip, then the route | any other trip uses the route, or the route was edited since |
| Träwelling action | `ignore`, `apply_times`, `reimport`, `dismiss` (importing is *add trip* with a status id) | `ignore`: lifts the ignore and puts the stored row back in the inbox; `apply_times`: the trip's previous times (and duration) back, and the conflict listed again; `reimport`: the trip linked again and the conflict listed again; `dismiss`: the conflict listed again | `apply_times`: the trip was edited since; `reimport`: the check-in was imported again (or ignored), or the trip deleted; `dismiss`: the check-in changed on Träwelling again, or its trip went; `ignore`: the ignore was lifted in the app, or the check-in imported |

**Confirmation is real where the client allows it.** The model is told to show the preview and
ask, but nothing in a plain tool call proves the user saw it: the client's own permission
prompt for `apply_change` shows a change id, not a diff. So `apply_change` asks the user itself
when it can: on protocol revision `2026-07-28` the SDK lets a stateless tool request user input
(an elicitation, through `InputRequiredException`; check `McpServer.IsMrtrSupported`). The
question carries the change's summary and warnings; only "yes" applies it. With a client that
cannot do this, `apply_change` proceeds as a normal call — the model-mediated confirmation,
the audit log and undo are the safety net there. Whether Claude Code and Claude Desktop answer
these requests today is to be tested in rollout step 4, not assumed.

**Asking in the app is the token's choice, off by default.** The second test (2026-11-30) found
that Claude's desktop app declares elicitation but declines every question it cannot show in
that kind of session, unseen: with the server always asking, nothing could be saved, and the
decline read as the user's "no". So a write token has `ConfirmInClient` (a checkbox under "allow
changes" when creating it, migration `AddMcpTokenConfirmInClient`); only then does the server
ask. Without it, the model's confirmation in the chat is the confirmation, as for a client
without elicitation, and the result says which happened. A decline is worded as "declined, or the
app could not show the question".

Built as described for such a token: `apply_change` throws `InputRequiredException` with one
elicitation (the summary, the details, every warning, "Save this to OVDB?", no fields) when
`McpServer.IsMrtrSupported` and the client declares elicitation; on the retried call only an
explicit accept applies, and decline or cancel returns `not_applied` with nothing saved. The
result says which it was ("confirmed by the user in the client" / "not asked by the server").
Verified end to end with the SDK's own client over stateless HTTP; **not yet tried with Claude
Code or Claude Desktop**.

Warnings `prepare_add_trip` must produce:
- a trip on the same route on the same day already exists;
- a trip in the same time window exists (a Träwelling import of the same journey, logged in
  legs or on a different route);
- a pending Träwelling inbox status overlaps — importing that is better than adding a manual trip;
- the trip's date is in the future, or its times are inconsistent with the date.

## 7. Server instructions

Short, and only what the model cannot guess. Each rule here is repeated where it applies — in
the description of the tool it governs — since not every client passes instructions on (§2).

> OVDB records public-transport trips. A **route** is a line geometry (from OSM) with a name,
> type and operator; a **trip** is one ride on a route on a date, optionally with times; a
> **map** is a user's collection of routes; a **region** is an OSM area (country, province…).
> Count trips once: a trip can appear on several maps. Distances are km, per route. Times are
> local clock times at the station. Resolve names with `resolve` before using ids. "Visited"
> has levels: got on/off, stopped, or only passed — report which. Every write is `prepare_*` →
> show the user the preview → `apply_change` only after they agree. Never invent geometry: if
> no OSM relation fits, say so.

## 8. Tools (v1)

### Overview and lookup

**`get_profile()`** — maps (id, name, default, completed, link, and each map's trips, km and
first and last date: a map is often one trip away or one theme), the user's route types (id,
name, colour, `is_train`), first and last trip date, trip, route and km totals, the property
keys in use (with whether each is text or yes/no), station visits by level, Träwelling
connection state and last sync. One call and the model knows the user's vocabulary.

**`resolve(kind, query?, near_lat?, near_lng?, limit?, offset?, only_visited?)`** — `kind` is
`station`, `operator`, `route`, `region`, `map` or `property`. Returns candidates with what tells
them apart: country flag and region path for stations and regions, all `Operator.Names` (an exact
name first), a route's ends, line number, operator (linked, else as typed on the route), type
and trip count, a property's yes/no counts and ten
most used values, and for a station the user's visit level plus `trips`: how many of their trips
start, end or pass within 300 m — so "not visited" does not read as "never been near" (only
when the matcher's index is already built; resolve does not wait for it). Without a query it
lists what there is, most used first; a station search takes a query, a position, or both. It
also tries the other spelling of a station word ("Köln Hbf" finds "Köln Hauptbahnhof"; Hbf,
Bf and CS against Hauptbahnhof, Bahnhof and Centraal), and puts a town's main station right
after an exact match ("Freiburg" gives the Hauptbahnhof first, not the ninth). A
route query of a line number and a colon (`52:`) asks for that line: its line number, or a name
starting with it ("52 Amsterdam Centraal Station - Zuid", the older naming) — not every name
with "52:" in it, which for `1:` was 534 routes.
Up to 100 per call, with `offset` for the next page.

### Analysis

**`query_trips(filter, group_by?, metrics?, sort?, order?, limit?, offset?, show_properties?)`** —
the workhorse.
- `filter`: `from`/`to` dates, `dates` (a list of days, at most 366), `maps`, `route_types`,
  `train_only`, `operators`, `regions` (with sub-regions; `regions_match` `any` or `all`),
  `stations` (at most 20; a trip's route starts, ends or passes there; evidence per §5;
  `stations_match` `all` gives the trips between two stations), `near` (a point and a radius up
  to 5 km, through the matcher's route index: viaducts, tunnels, borders), `min_km`, `routes`,
  `line_number`, `properties` (key, optional value), `source` (`traewelling`/`manual`).
- Without `group_by`: a list of trips (date, times, route, type, operator, km, hours, speed,
  delays, countries, link; the asked-for properties; a note when a trip's date and start time
  are on different days). Sorted by `newest`, `oldest`, `longest`, `shortest`, `km`, `hours`,
  `speed_kmh`, `arrival_delay_min` or `departure_delay_min`, either way (`order`); trips without
  the value come last.
- With `group_by` — `year`, `month`, `day`, `weekday`, `hour`, `route_type`, `operator`, `country`,
  `region`, `route`, `line_number`, `map`, `station` (the stations at a route's two ends) or
  `property:<key>` (a property's values): one row per group with `metrics` from `count`, `km`,
  `hours`, `avg_speed_kmh`, `avg_departure_delay_min`, `avg_arrival_delay_min`,
  `max_arrival_delay_min`, `late_arrival_min_total` (minutes late added up, early arrivals not
  subtracted), `distinct_routes`. Sorted by key or any metric, either way. A group of exactly one
  trip carries that trip's id and date.
- Both lists page with `offset`. `group_by` takes two keys joined by `+` (one group per pair:
  `property:Voertuig nummer+property:Voertuig type`), and `min_count` keeps only groups with at
  least that many trips while `total_groups` still counts them all.
- More filters: `crosses_border_of` (a region: trips partly in it and partly in another
  country), `exclude_operators`, and a property filter with `missing: true` (trips without it).
- `lacks` (`operator`, `times`, `route_type`, `line_number`, `country`): only the trips with that
  gap, decided as the groupings decide it (`operator` is the '(no operator)' group, `times` is
  what `trips_without_duration` counts). For finding what to fill in.

**`places_passed(places)`** — up to 50 places (name, lat, lng, radius) at once: per place the
user's trips whose route passes within the radius, with the first and last, through the
matcher's route index. Where none does, how close the user's routes come (within 25 km) and the
nearest station, so a coordinate slightly off the line is not mistaken for "never". Built after
the second test, where 20 landmarks took 27 calls and one wrong coordinate gave a false "never".
- **Groups can overlap, and the result says when they do.** A route lies in every region it
  crosses, so with `country` or `region` a cross-border trip appears in each of its groups: the
  trip counts do not add up to the total. Its km and hours, though, are only the part inside each
  (`RouteRegionShares`: the share of the route's length in each of its regions, measured when the
  regions are assigned, so the read tools still touch no geometry; times the route's km, so a
  corrected length carries through; hours in proportion to the km). A route not measured yet
  counts whole, and the result says how many trips that is. Likewise a route with two operators.
  Such a result carries `"groups_overlap": true`, the distinct total alongside, and one line
  saying why. `year`, `month`, `day`, `weekday`, `hour`, `route_type` and `route` never overlap;
  `map`, `station` and `property:<key>` can.
- Punctuality needs no tool of its own: the delay metrics, grouped by operator, year or route.
- How it runs: one narrow SQL query for the filtered trips (no geometry), aggregated in memory.
  A user has thousands of trips, not millions, and it keeps the grouping provider-neutral. The
  `stations` filter goes through the matcher's in-memory index, not SQL.

**`get_journey(date? | trip_ids?)`** — the trips of one day (or the given ones) in time order,
with transfer times between them and the stations where they connect. A journey is how people
remember travel ("my trip to Berlin last May"). OVDB does not store which way a route was
ridden, so a leg carries its route's two ends and `connects_at` names the end it shares with
the leg before it. Trips without times are listed last: their place in the day is not known.

**`station_history(station_ids? | region_id?, limit?)`** — `station_ids` is a list (at most 50):
the usual question is a handful of stations ("these five I'm considering"), and one call
beats five. Per station: the `StationVisit` (level, first dates, first trips), how many of the
user's trips reached it by each evidence level, and the latest one. With a single id, the trips
themselves are listed too. For a region: visited and unvisited stations with counts per visit
level, and the same counts for each of its sub-regions (a country's provinces or cantons, best
covered first); unvisited stations reuse the query behind `StatsController.GetMissingStations`.

**`get_achievements(map?)`** — the user's achievements and progress towards the next ones, from
the existing `AchievementService`. (Year-in-review is not a tool in v1: its logic sits inside
`StatsController`, and `query_trips` answers the same questions; see §10.)
- Names and descriptions exist only in the frontend's translations, so `en.json` and `nl.json`
  are embedded in the backend and read from there — not copied.
- `Features:Achievements` is honoured from the **account** (`User.IsAdmin`), not from the token:
  the token's principal never says "admin" (§3), and with the feature on "Admin" that would
  hide an administrator's own achievements from their own assistant. It opens nothing else.

### Planning

**`line_history(osm_relation_id, from_stop?, to_stop?, date?)`** — for a planned line (or the
section between two of its stops, given as the `osm_stop_id`s that `osm_line_stops` lists), its
stops in order. Each stop is matched to an OVDB station (`MatchEachStopAsync`) and carries: the
user's `StationVisit` for it, and the user's trips that reached it, counted by evidence (§5),
with the latest one. It does not merge these into "you have ridden this stretch": it lists the
facts, and the model says, for example, "Zutphen and Winterswijk you got on or off at;
Lichtenvoorde and Groenlo only show up as passed on the 2023 trip, so it may have run through
without stopping". A `summary` counts the stations once each: got on/off, stopped, no visit but a
trip reaches it, nothing known. At most 150 stops a call; a longer line is asked for in sections.
The per-station facts are the ones `station_history` reports (`StationFacts`, shared).

### OSM

The only tools that reach outside OVDB (`openWorldHint: true`). They go through `OsmLineService`
(§9), which holds what used to be `ImporterController`'s Overpass queries and relation parsing:
shared User-Agent, endpoint fallback, the `OsmCache`. Every result names its source
(© OpenStreetMap contributors, ODbL). An unreachable Overpass is a tool error ("try again in a
minute"), never an empty answer.

**`osm_find_lines(ref?, network?, operator?, station_id?, route_type?, date?, limit?)`** — route
relations with id, name, ref, from, to, operator, network, route type and colour. At least one
of `ref` (exact), `network` (part of the name) or `station_id` is required; `operator` and
`route_type` only narrow. `date` uses Overpass's attic data, as the importer already does.
- `station_id` means "lines calling here": relations with a stop position or platform within
  500 m of the OVDB station, listed trains first. This is a query the importer did not have.
- Without a station the order is the importer's: nearest the middle of the Netherlands first.
- No stop count per line: it would need every relation's member list. `osm_line_stops` on the
  one chosen answers it.

**`osm_line_stops(osm_relation_id, date?)`** — the relation's stops in order, each with its
`osm_stop_id`, its matched OVDB station id and the user's visit level there (absent for a stop
that is no OVDB station — OVDB only has railway stations). Input for `prepare_import_route`.

### Träwelling

**`traewelling_inbox(kind, limit?, date?)`** — `kind` is `unimported` or `conflicts` (`date` narrows
`unimported` to the check-ins departing that day, local), from
`TrawellingService`. It reads what OVDB has **stored** and never contacts Träwelling: the app's
own list sweeps the API when stale and refetches rows it cannot parse, and a tool must not act
on the user's Träwelling account as a side effect of a question. So the result carries
`last_sync_utc`, and a stored check-in that cannot be read is counted, not repaired. Each
check-in carries `from_station_id`/`to_station_id`: the OVDB station within 250 m of where
Träwelling places the stop, or within 600 m when the names agree (one query per degree square
the stops fall in). They save a `resolve` per station name. When `limit` cuts the list short,
the note says how many are left out. (`alerts`
was dropped: Träwelling's platform notices are a live call with the user's token and say
nothing about the user's travel. The inbox has no route suggestions to pass on.)

### Writes

All return a pending change (§6). Write scope required.

**`prepare_add_trip(route_id, date?, start_time?, end_time?, scheduled_start_time?,
scheduled_end_time?, properties?, extra_maps?, traewelling_status_id?)`** — a trip on an existing route (one that is on
the user's maps; `extra_maps` are the user's own). **Built.** Times are clock-face times at the
station: `HH:mm` on the trip's date (an arrival before the departure is the next day, and the
preview says so) or `YYYY-MM-DDTHH:mm`. Saved through `RouteInstanceService`, the same path as
`PUT api/routes/instances`. Undo deletes the trip, and reverts any station visits it marked.
- With `traewelling_status_id` it **imports a check-in** from the stored inbox onto that route,
  as the app's import does: the date and times come from the check-in unless given, the trip is
  linked to the status, and the inbox row goes. The row is kept in the change's result, so undo
  puts the check-in back in the inbox. (This is the `import` part of the Träwelling actions;
  the others are `prepare_traewelling_action`.)
- Warnings name the check-ins: one departing within 30 minutes of the ride is named as probably
  the same, with the advice to import it instead; others that day are counted in one line. When
  the ride is itself a check-in being imported, only another check-in overlapping it in time is
  named (a ride checked into twice): the leg before a change of trains is not a duplicate. A
  ride also warns about any timed trip of the day it overlaps, on any route; an import with
  `then_add_trip` gets the same checks. A preview with no station proposals says why.
- An import also warns when the check-in does not fit the route: its line name against the
  route's line number ("RE 5" and "RE5", "12" and "Bus 12", "IC" and "IC 3500" are the same;
  "ICE 240" and "IC 77" are not), and its km against the route's when they differ by more than
  20% and 3 km — the route's km is what the trip counts, so a route that runs further than the
  ride is the costly mistake. A check-in whose "line" has no number ("Intercity", "Sprinter":
  Träwelling's usual line for an NS train) gets no line warning; it names a kind of train. One
  that runs from the route's end to its start is named too, for users who keep a route per
  direction.

**Station visits, always confirmed.** The preview proposes the stations at the route's two
ends (`VisitEvidence.RouteEndpoint`) as *got on/off*, each with its effect: `new`, or
`earlier_first_date` when the station is already marked and this trip predates it. A station
already marked got on/off from an earlier date is not proposed (nothing to add), and stations
the line merely passes never are. A plain trip has no calling pattern, so nothing is proposed
as *stopped*; that comes with the Träwelling import, which has one. The model shows the
proposals and asks; `apply_change` then takes `station_visits` (`none`, the default, or `all`)
or `station_ids` (a selection, each of which must be among the proposals). The visits are
written through `StationVisitService.MarkFromTripAsync` with source `Assistant`, dated from the
trip; their prior state goes into the change's `Result`, and undo puts them back through the
same service (`UnmarkAsync` for a visit that was new, `SetDatesAsync` otherwise).

**`prepare_import_route(osm_relation_id, route_type_id, from_stop?, to_stop?, maps?, osm_date?,
then_add_trip?)`** — a new route from an OSM relation, usually the section between two of its
stops (the `osm_stop_id`s of `osm_line_stops`). **Built.** Created through `RouteImportService`,
the same path as `POST api/importer/addRoute`, including region assignment; unlike the web
importer, which puts the route on the default map and leaves the rest to the route editor, the
type and the maps are set in the same change, so the route never sits half-configured.
- `then_add_trip` (a date, optional times and properties) adds the first ride in the same
  change — the usual case. With `traewelling_status_id` it imports that check-in instead, as
  `prepare_add_trip` does: date and times from the check-in, the same fit warnings against the
  section, and the check-in leaves the inbox (undo puts it back). Only then are station visits proposed, since a visit is dated from a
  trip: the section's two ends as *got on/off*, the OSM stops between as *stopped* (a calling
  pattern exists here, unlike for a plain trip), each only where it adds to the user's record,
  and never a station the user dismissed in the app's own suggestions.
- Warns when the user already has a route between the same two ends, saying which way it runs:
  the same way, add the trip there; the other way, that is right only if the user keeps one
  route for both directions. A route of the same line with no ends set is named too, to be
  judged by its name — only one of the same operator (or, when OpenStreetMap names none, the same
  type), as line numbers recur in every town.
- The section is dashed in the line's own OpenStreetMap colour, unless that is too pale to see
  on the canvas (under 2:1 against white, like Amsterdam's yellow metro 54). Dashed lines are
  drawn last, each dash with a thin outline and the gaps left open, so on track the user already
  has the section stays on top and their route shows between the dashes.
- A check-in's note is shown in the preview, with the fact that it is not saved (neither does
  the app's own import keep it).
- The new route is linked to OVDB's operator of that name, as the app's "connect routes" does
  (by any of its names, within its region restrictions), so it counts under that operator at
  once; the preview says so. The app's own importer still sets only the name.
- The picture draws the user's routes that reach the section's stations, and for stops that are
  no OVDB station (tram, metro and bus stops) the ones passing within 100 m, or a city line would
  show nothing of the user's underneath.
- Refuses when OpenStreetMap has no track for the section. No straight lines between stops.
- The stored request holds the relation and the stops, not the track; `apply_change` reads the
  line again (cached for 35 minutes, longer than a change lives, and not counted against the lookup limit).
- Undo deletes the trip (if any, with the checks of *add trip*) and then the route. It refuses
  when the route has another trip by now, or was edited since.

**`prepare_traewelling_action(status_id, action)`** — what the app's Träwelling page does with a
check-in, other than importing it (that is `prepare_add_trip` with `traewelling_status_id`;
`action: import` says so). **Built.** Each action calls the app's own `TrawellingService` method,
on what OVDB stored; nothing contacts Träwelling.
- `ignore` — a check-in waiting in the inbox (`IgnoreStatusAsync`): it leaves the inbox and is not
  offered again. A conflict cannot be ignored; the error says which actions fit.
- `apply_times` — a trip whose check-in was edited on Träwelling after the import
  (`ApplyConflictTimesAsync`): the preview shows each time that moves as `old → new` (manual
  times on Träwelling win, as in the app), refuses when nothing would move, and warns when the
  check-in now starts or ends at another station — times leave the route as it is. Station
  names are compared loosely there: spacing, punctuation and a shortened form ("Weilheim(Oberbay)"
  / "Weilheim (Oberbayern)") do not count as a difference.
- `reimport` — the trip is unlinked and the check-in goes back to the inbox (`ReimportConflictAsync`).
  The trip is **not** deleted: the preview says to import the check-in again and have the user
  delete the old trip in the app, or the ride counts twice. (There is no delete-trip tool.)
- `dismiss` — the trip stays as it is (`DismissConflictAsync`): an edit is not flagged again, a
  deletion notice goes. A check-in deleted on Träwelling can only be dismissed here; deleting its
  trip is done in the app.
- Apply refuses when the stored check-in changed after the preview (another delivery since): the
  preview would no longer be what is applied.
- Undo per §6. The stored row is kept in the change's result (`InboxRowSnapshot`, now with its
  state), so every action can be put back, unlike the first plan that left `reimport` and
  `dismiss` without one.

**`prepare_mark_visit(station_id, level, trip_id? | date?)`** — marks a station visited without
adding a trip (a station the user's trips start or end at with no visit record, say), through
`StationVisitService` with source `Assistant`: dated from one of the user's trips, from a date,
or undated (the preview then names the earliest trip starting or ending there). It only adds, as
marking in the app does, and refuses up front when nothing would change. Undo puts the visit back
(removed if it was new) and refuses once it was changed in the app.

**`prepare_edit_trips(trip_ids, set_properties?, remove_properties?)`** — sets or removes
properties on up to 100 existing trips in one change, through `RouteInstanceService` with
everything else as it was. The preview lists per trip what changes; a new key is warned about,
with the user's existing spelling when only the case differs. Undo puts each trip's properties
back and refuses once one of them was edited in the app. (Saving recomputes a timed trip's
duration, as saving in the app does.)

**`apply_change(change_id, station_visits?, station_ids?)`** — asks the user to confirm where
the client supports it (§6). **`undo_change(change_id)`**, **`list_changes(limit?)`**. All
built. `list_changes` is read-only and open to a token without write access; the other three
are hidden from such a token and refused if called anyway.

`prepare_import_route` returns a rendered preview (below) ahead of its text: the section drawn
dashed over the user's existing routes — the `line` subject of `render_map`.
(`prepare_add_trip` has none: a trip on a route the user already has shows nothing new.) The
preview does not wait for the station-to-route index: when that is being rebuilt, the picture
comes without the user's own routes and says so. The model can see a wrong OSM section — a
branch line, the wrong direction's stops — before anything is saved, and so can the user.

### Images

**`render_map(subject, filter?, date?, trip_ids?, station_ids?, size?, theme?)`** — a PNG
returned as MCP image content, with a short text of what it shows (size, routes, stations
drawn and labelled, legend, notes). `subject` is one of:
- `trips`: the same `filter` as `query_trips`, routes coloured by their route type's `Colour`
  (a route's own override colour only when it has no type: the legend names types), each route
  once; at most 2,500 routes. With a `regions` filter the picture is cut to those regions'
  outlines (simplified to about 200 m). Walks, rides and other non-rail routes get their named
  ends drawn, since those are rarely railway stations;
- `journey`: a `date` or `trip_ids`, legs numbered in order; a leg over track an earlier leg
  used is drawn beside it, and a number with no free spot on its own leg goes next to it;
- `stations`: `station_ids` (at most 50), or every station of a `region_id` (up to 3,000),
  coloured by visit level (unvisited ones drawn too, since that is the question), with the
  user's own routes through them in one muted colour, cut to the area (other railway lines are
  not drawn). A station's dot is the user's record over all their travel, and the legend and
  notes say so;
- `line`: an OSM relation (`osm_relation_id`, optionally `from_stop`/`to_stop`) — the picture to
  go with `line_history`. The line as mapped is dashed, in its OSM colour, under the user's
  own routes that reach its stations (solid, muted, cut to the area): where they already have a
  route it shows solid, what would be new stays dashed. Stops are drawn by what is known there:
  got on/off, visited, "a route of theirs reaches it, no visit", not visited, and a plain dot
  for a stop that is no OVDB station. Up to 30 stops all are named; on a longer line the two
  ends always are, then the stations the ride would add.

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
  scale only the first two groups are labelled. A label's halo hides what is under it, so one
  that need not be there is left off rather than lie over lines in more than a fifth of its box
  or over more than two other stations: a long "Frankfurt (Main) Hauptbahnhof" once hid all of
  Prague in a year picture.
- **Journey:** stations carry their times ("Arnhem Centraal 09:51 / 10:01"), legs are numbered.
  The stations are the legs' ends; which end a leg was boarded at follows from the chain (you
  leave from where you arrived), so a single leg, or one that connects to nothing, gets names
  but no times. An end with no railway station within a kilometre (a tram terminus) takes the
  route's own from/to text.
- **Size follows the subject:** the canvas takes the subject's aspect ratio within the size
  budget (a long east–west journey gets 900×450, not a mostly empty 800×600).

Rendering is in-process with SixLabors.ImageSharp.Drawing, which `ImagesController` already uses
for the map badge (fonts via `FontLoader`): Web Mercator projection fitted to the bounds,
NetTopologySuite to simplify geometry to the pixel size, label collision boxes as in the
prototype.

Sizes: `medium` is about 480,000 pixels (800×600 or the subject's aspect ratio), `small` half
and `large` four times that. An image costs the model tokens in proportion to its area
(800×600 ≈ 650), which is why the default is modest. The last sixteen images are kept for five
minutes, keyed by user, request and a data version (trip and station-visit counts and newest
ids), so asking again is free and a new trip shows up at once.

The code is split in three (`OV_DB/Mcp/Rendering/`): `DiagramDataService` decides what a subject
consists of and is the only MCP code that reads route geometry (streamed, simplified to about
50 m as it arrives, 60 s timeout); `DiagramRenderer` only draws what it is handed; `MapTools`
is the tool.

### MCP prompts

Offered in the client's prompt picker (in Claude Code a slash command, `/mcp__ovdb__<name>`),
each a short request that names the tools that answer it best, so the common questions take the
short way. **Built** (`OV_DB/Mcp/Prompts/OvdbPrompts.cs`): only text, nothing read or written.
- `year_in_review(year?)` — totals against the year before (in one call; hours only when both
  years are about as complete), per month, type, country and operator, records, the most-ridden
  lines (by line number: per route splits each line into directions and old copies),
  achievements (latest tier only, said so), and a picture. A year not yet over is compared with
  the same part of the year before, never with a whole year. Lines are ranked by line number and
  operator, since "2" is another line in every town. A question about one kind of transport ("on
  the rails") narrows every call to it.
- `new_stations_near(place, mode?)` — the lines around a station or town: *where*, not *when*.
  It was "plan a day out", reframed: OVDB has no timetables, so the prompt forbids times,
  frequencies and connections and points to the operator's planner. It takes a town's main
  station even when `resolve` lists it lower, asking only when two towns fit. For trains it ranks
  lines by how many of their stations the user has no visit at: one relation per line, stopping
  services first, at most five lines (the OSM lookup limit), a station shared by lines counted
  once, and when nothing near is new, the stations where the user only stopped. For trams, buses
  and the like the text is another one: their stops have no visit record, so it asks which lines
  the user has not ridden and ranks those by stops. It searches the whole network, not only the
  lines at the main station (Amsterdam Centraal has 6 of the 16 GVB tram lines), keeping only
  the network's lines that serve the town ('Twente' is a region), checks what was ridden by
  place — not by operator: Arriva's 4, 6 and 7 in Maastricht and Heerlen are not Enschede's —
  and when every line was ridden says which one longest ago.
- `triage_traewelling_inbox(date?)` — one table of proposals first (import onto which route,
  import a new route, ignore; per conflict apply times, re-import or dismiss), then each change
  prepared, previewed and applied one at a time on the user's yes. The route is found with
  `resolve` ('<from> => <to>', then the more distinctive stop alone, then '<line>: '), keeping
  only routes with those two ends in that order and about the check-in's km — matching by
  stations also finds long routes that merely pass both — and preferring the line number, then
  the operator, then the latest trip. A new line is looked up in OpenStreetMap only when its turn
  comes (by ref, operator and type: a station search at a hub lists only part of its bus lines),
  and imported with the check-in in `then_add_trip`, so route and trip are one change.
- `find_incomplete_data` — counts each gap with `lacks` (operator, type, country) grouped by
  route type (walks and bike rides apart: they have no operator by nature), shows per year where
  times and line numbers are missing, names the routes with a gap (`lacks`, grouped by route,
  each with its link), lists trips missing a property (a related property, such as a locomotive
  next to a vehicle type, filtered out), and near-duplicate property keys. "Mainly the trains"
  narrows every call. It fixes properties with
  `prepare_edit_trips`, proposing a value only when every comparable trip agrees (a vehicle type
  differs per ride), and links to the app for the rest.
A prompt with no write tools behind it (a read-only token) only reports. A test checks that every
tool a prompt names exists.

**Tested 2026-11-30** by a separate session following each prompt's text with the real tools on
the restored copy (six runs). The texts above are the result: the first versions truncated the
year review (`limit 10` dropped November, December and a country), counted walks as missing an
operator, let the model guess a vehicle type from a 44/7/1 split, missed part of a 23-item inbox
(the tool's default limit is 20), and matched check-ins to routes that only pass both stations.
Four server-side changes followed from that test and are built: station ids in
`traewelling_inbox` rows; the line and km warnings on a check-in import; `traewelling_status_id`
in `then_add_trip`; and the `lacks` filter.

**Tested again 2026-11-30** with the requests reworded (2024, Deventer, Freiburg by tram, one
inbox day, "mainly the trains"). The four changes held. It found: step 2 of
`find_incomplete_data` grouped by operator and type into 414 groups, so the 17 real gaps fell
past the first 50 and the prompt concluded there were none; the tram run counted every tram
stop as a "new station"; the line warning fired on 7 of 9 train imports for "Intercity"; the
year picture lost Prague under a label; and the triage's OSM step failed at hubs and at stops
without a station. All fixed as described above, plus a direction warning, a note when the inbox
is cut short, and a link on each `group_by 'route'` group.

**Tested a third time 2026-11-30**, only the changed texts (trams in Amsterdam and Strasbourg,
"mainly the buses", the whole inbox with three new-route previews). The fixes held. Found and
fixed since: the tram text searched only around the main station; `resolve` gave no operator, so
the operator tie-break could not be followed; `52:` matched every name containing it, and missed
an older route named "52 Amsterdam Centraal Station - Zuid" with no ends set; the import pointed
to opposite-direction routes as "add the trip there"; the import picture drew nothing under a
city line; a route with no ends gave "the route's ends are  – ."; and the gaps prompt now counts
a missing property by year (bus vehicle types were simply not recorded before 2020) and says
which types "buses" covered.

**Tested a ninth time 2026-12-02** (a regression sweep over the lines of earlier runs, 2022 rail
abroad against at home, København by train, Praha by tram, the inbox since 29 November, "only
buses abroad"). Round eight's changes held on every earlier case. Found and fixed since: a train
search missed S-Bahns mapped as light_rail (Berlin, Copenhagen; `route_type` 'train' now also finds
light_rail, and the prompt counts only such a line's stops that are OVDB stations); `stops` still
counted a station's stop positions per track (TER 11: 43 for 16; members with the same name now
count once, so the search also reads the member nodes' names); a dense city line's picture left
the stations where the user got on or off unlabelled (up to six are now always named); a circle
closed on its first node lost its last stop, and a stop mapped once per direction was listed twice
in a row; `resolve` did not fold ø, æ, å and ß ("Kobenhavn", "Strasse"), did not know "HB" for
Hauptbahnhof, and ranked a match inside a word ("Abercynon") above a later whole word
("Paris-Bercy"); `traewelling_inbox` without `kind` gave only the SDK's error (it now defaults to
'unimported'). Prompt texts: hours are compared only when most trips have times; night lines are
left out unless asked; the gaps prompt says how to filter by a place ("abroad"). The renumbered-line
check was dropped: no tool gives a stop's position, so it could not be followed; the prompt now only
says a missing number may have been renumbered.

**Tested an eighth time 2026-12-01** (twice: 2024 time per operator, Lyon and Hannover by train,
Arnhem by bus, 18–28 November in the inbox, "just the trams since 2020"; and Gent, Bern and
Rotterdam by a second run). The inbox range, OVDB names in stop lists and on a train import,
`radius_km` and `lacks ['operator_link']` held. Found and fixed since: a bus search missed
trolleybuses, Arnhem's whole city network (`route_type` 'bus' now also finds trolleybus, 'tram'
also light_rail); `stops` counted only stop positions (6 for a bus line with 42 platforms; now
whichever of stops and platforms it has more of); `osm_line_stops` listed a station's platforms
again after the line's end, unmatched ("Lyon Part-Dieu" ten times: a stop listed again is now
left out, in `line_history` and the line picture too); `resolve` treated a hyphen or comma as a
difference ("Lyon Perrache", '<from> => <to>' with "Amsterdam, Zuid"), and ranked Genthin above
Gent-Sint-Pieters for "Gent"; an unmarked station where a trip of the user's ends read as new
(`trips_starting_or_ending_here`); the line header kept OpenStreetMap's names for the ends; a
leader line could run through another label, and a name level with a neighbour's square still
read as that one's (labels now keep off leaders, leaders off labels, and nearness is measured
from where the name is read); a city line's picture named early tram stops before the stations
the user used (stops where more of their routes pass now come first); an import from a check-in
that names only "Sprinter" now says the line number is OpenStreetMap's. Prompt texts: hours are
compared per operator or country only where that group's share without times agrees (NS looked
+23 % on 14 % fewer km), ranked by the measure asked; a far end is retried by its most
distinctive word; the express on the same ends is skipped; renumbered city lines are checked by
place; and the gaps prompt says which unlinked operators OVDB has, keeps the year split over long
periods, and says what a tram type holds.

**Tested a seventh time 2026-12-01** (2025 hours per country by train, Antwerpen and Bern by
train, Den Haag by tram, last week's check-ins, "what I rode with NS"). Hours per country add up
(565.24 of 565.25 h), the operator link and the operator tie-break work. Found and fixed since:
`same_ends_as` paired an express with its stopping service (IC-09/L-28 Antwerpen–Leuven: 7 stops
against 13), so it now also needs as many stops, and each line carries `stops`; the section's
end label sat beside the stop before it (a spot nearer another stop is now refused; a name that
must show goes further out with a leader); operators typed on a route but not linked to OVDB's
were invisible (`lacks ['operator_link']`); the free shortcut around Groningen reached 77 km away
(`radius_km` on `resolve` near); stop names led with a city quarter ("Rotes Quartier, Bern":
`osm_line_stops` and `line_history` now give the OVDB name, with `osm_name` aside, and a train
line is imported under its OVDB station names); and the inbox took one day or all (now `from`
and `to`, in the prompt too).

**Tested a sixth time 2026-12-01** (2024 country by country, Groningen by train, Rotterdam by
metro, Saturday's check-ins, "the trips abroad"). Km per country checked out on every
cross-border route of 2024 and adds up to the total. Found and fixed since: the `query_trips`
description still said a cross-border trip counts its whole distance in each country; hours per
country were not split (now in proportion to the km, adding up to the total too); museum and
island halts ('special' stations) kept the free shortcut around Groningen from firing; four
Sprinter series with the same ends cost four stop lookups (`osm_find_lines` now marks
`same_ends_as`); stop labels sat beside a neighbour's square (a spot nearer another stop is now
a last resort); and an imported route was not linked to its OVDB operator.

**Tested a fifth time 2026-11-30** (2023 by train, Düsseldorf Hbf by tram, Utrecht CS by train,
the whole inbox, "since last summer, buses and trams"). The year review, the tram run and the
period rule went well. Found and fixed since: the section to import vanished under the user's
own route on shared track; `osm_find_lines` with operator "NS" missed OpenStreetMap's
"Nederlandse Spoorwegen" (it now searches every name OVDB has for the operator, and passes the
`service` tag); `osm_line_stops` took the tram stop next to a station, and both platforms of a
stop, for the station (consecutive stops at one station are now one call, and a tram, bus or
ferry stop needs to be within 120 m of a station whose name it does not share); five lookups
were spent around Utrecht where a free `resolve` near the station already showed every station
visited; a "Sprinter" check-in had no way to find its line; an "Intercity" check-in landed on a
Sprinter route; and km per country invited "4,075 km in France" for trips that only ended there.

**Tested a fourth time 2026-11-30** (this year so far, Enschede by bus, Köln Hbf by train, one
inbox day, "just the last two years"). The Köln run, the triage and the gaps report went well.
Found and fixed since: the year so far was compared with a whole year; the bus check by
operator took other towns' lines for ridden; a regional network search drowned the town's own
lines; "Köln Hbf" found nothing; the same-line warning named other cities' bus 54; a yellow
section vanished from its picture; and the gaps prompt had no rule for a period.

Not built: an `offset` for `traewelling_inbox`; route ids on '+' groups; per-tier achievement
dates; a compact `get_profile`; keeping `resolve`'s "rebuilding the station index" hint when a
page hint is also given; merging a line's per-platform duplicate stops in `osm_line_stops`; a
faster station search in `osm_find_lines` (21–36 s at Köln and Enschede).

## 9. Groundwork in the existing code

So the rules stay in one place. Only the last two groups change existing behaviour's home, and
they are needed only when their tools are built (§12) — the read-only slice needs none of it.

New code, touching nothing that exists:
- **`TripQueryService`**: the filter and aggregation behind `query_trips`. The stats endpoints
  can move onto it later; v1 does not touch them.
- **`DiagramDataService` and `DiagramRenderer`** (`OV_DB/Mcp/Rendering/`): what a subject
  consists of, and projection, simplification and drawing — the latter built from what
  `ImagesController` does for the badge.

Needed for the OSM tools (built):
- **`OsmLineService`** (`OV_DB/Services/`): `ImporterController`'s find, network, stops and
  read-section logic, called by the controller and the OSM tools; holds the per-user OSM limit
  (§3). A relation is now parsed once and the parsed form cached (stops and the stitched track),
  where the controller parsed the cached raw response on every request. `addRoute` stays in the
  controller until `prepare_import_route` needs it (step 4).
- **`IStationTripMatcher.MatchEachStopAsync`**: the stop match kept per stop (which station each
  stop is, or none). `MatchStopsAsync` is now that list with the gaps and repeats taken out.

Needed for the write tools (built):
- **`RouteInstanceService`** (`OV_DB/Services/`): the body of `RoutesController.UpdateInstance`
  (ownership, the user's own maps, properties, duration, Träwelling status linking and the
  inbox row's removal) and of `DeleteInstance`, called by the controller and by `apply_change`
  / `undo_change`. Fetching station suggestions for an imported check-in stays in the
  controller: it is a response to the web client, not part of the save.
- `ValidateAsync` on that service: what `SaveAsync` would refuse, without writing.
- `PUT api/routes/{id}` refuses to remove a route's last map (§4). The route editor already
  stopped a save with no map selected, so this is the server-side backstop.
- `IStationTripMatcher.FindStationsForRouteAsync`: the stations a trip on a route would explain,
  for a trip that does not exist yet. `FindStationsForTripAsync` is now built on it.
- `StationVisitSource.Assistant`, for visits the user confirmed in a conversation.
- **`RouteImportService`** (`OV_DB/Services/`): the body of `ImporterController`'s `addRoute` and
  of `RoutesController.DeleteRoute`, called by those controllers and by the *import route*
  change. With options the web importer does not pass: the route's type and maps.
- Each kind of change is an `IChangeKind` (`OV_DB/Mcp/Changes/`): how its stored request is
  applied and how that is undone. `apply_change` and `undo_change` only find the kind and run it
  in a transaction.

**Database portability.** The order relative to the Postgres migration
(`docs/postgres-migration-plan.md`) hardly matters: that plan replaces all migrations with one
baseline generated from the model, so tables added before it are simply part of the baseline.
Two rules keep it that way:
- No raw SQL and no provider-specific `EF.Functions` (the codebase has none today). JSON columns
  (`McpChanges.Request`/`Preview`/`Result`) are plain strings, not `json`/`jsonb`.
- All name matching (`resolve`, the name filters in `query_trips`) goes through one helper. On
  Postgres, text comparison is case-sensitive; the plan still has to choose between an ICU
  collation and `ILike`, and later adds `pg_trgm`/`unaccent`. With one helper, `resolve` follows
  that choice in one place — and gets "Munchen" → "München" for free once `unaccent` lands.

## 10. Not in v1

- **Network tools** (`network_completion`, `network_missing`, km of new track for a planned
  line): they belong on the read path of the unmerged `network-completion` branch
  (`docs/region-network-completion.md` there). Until that lands, nothing measures track km —
  no stopgap buffer-and-intersect that the branch would replace.
- **Bulk route edits** (`prepare_edit_routes`): `PUT api/routes/editmultiple` only changes type,
  maps and a single trip's date today; fixing incomplete data needs operator and line number
  added first, and its undo (many routes, many fields) is the hardest. After v1 has been used.
- **Year-in-review as a tool**: needs its logic moved out of `StatsController` first.
- Deletes (beyond undo), managing maps and route types, editing a trip's date, times or route
  through MCP (only its properties), Telegram.
- OAuth 2.1 (§3).
- Raw OData or SQL passthrough: `query_trips` covers the questions without exposing the schema.
- Transitous.

## 11. Testing (OV_DB.Tests)

- Token handler: hash match, revoked, read-only token on a write tool, wrong scheme on `/mcp`
  and PAT on `/api`; an admin's token carries no `admin` claim.
- `query_trips`: a trip on two maps counted once; override distance; times come out exactly as
  stored; a cross-border trip appears in both countries with `groups_overlap` set and the
  distinct total beside it; no query selects a `LineString`.
- Evidence: a station reached only by proximity is never reported as stopped; a `StationVisit`
  naming the trip upgrades it.
- Changes: apply re-validates; expired and foreign changes fail; undo refuses after a later edit;
  undo of an imported route refuses once another trip uses it; undo of an added trip refuses
  when a station visit was since dated from it. `apply_change` with a client that supports user
  input applies only on "yes"; without, it applies directly.
- `prepare_add_trip` warnings: same route same day, overlapping time window, pending inbox status.
- Station visits on add: `none` writes nothing, a list writes only those, undo restores a visit
  whose first date the trip had moved earlier.
- `station_history` with several ids returns one row per id, unknown ids reported, not dropped.
- Rate limits: the seventh uncached OSM lookup in a minute is a tool error with a wait time; a
  cache hit is not counted; a third concurrent Overpass request waits.
- Route PUT refuses to remove the last of the user's maps.
- `render_map`: bounds fit the subject, an empty subject says so instead of drawing a blank map,
  output stays within the size cap, no two labels overlap, an `EntryExit` station in view is
  always labelled.
- An end-to-end test over the SDK's in-memory transport: list tools, call `get_profile`.

## 12. Rollout

Usable early, risky last: nothing existing is touched until step 4.

1. **A read-only slice.** Tokens (table, scheme, profile page), `Mcp:Enabled`, the HTTP rate
   limit, `/mcp`, server instructions, and four tools: `get_profile`, `resolve`, `query_trips`,
   `station_history`. All new code. Use it from Claude Code against the dev database.
   **Built** (`OV_DB/Mcp/`, `McpTokensController`, the profile page's token card, migration
   `AddMcpTokens`), with tests, and exercised over HTTP against MariaDB with a small seeded
   dataset. Not done yet: the evaluation questions below against a real travel history. Creating
   a token with write access is refused until step 4.
2. **The rest of the reads:** `get_journey`, `get_achievements`, `traewelling_inbox`,
   `render_map`. **Built**, with tests, and exercised over HTTP against the seeded MariaDB.
   The only change to existing code: `TrawellingService` gained `GetStoredInboxAsync`.
3. **OSM:** `OsmLineService` (controller switched over, behaviour unchanged), `osm_find_lines`,
   `osm_line_stops`, `line_history`, and `render_map`'s `line` subject. **Built**, with tests
   (Overpass is faked in them), and tried against the real Overpass with one line and the seeded
   database. Not moved yet: the importer's `addRoute`, which step 4 needs.
4. **Writes:** `RouteInstanceService` and the last-map guard, `McpChanges`, the change
   kinds with their undo and rendered previews, the change log on the profile page. Test here
   whether Claude Code and Claude Desktop answer the confirmation request (§6).
   **Built so far** (migration `AddMcpChanges`): the groundwork, write tokens (a checkbox when
   creating one), the *add trip*, *import route*, *mark visit* and *edit trips* kinds (`prepare_add_trip`,
   `prepare_import_route` with its picture, `prepare_mark_visit`, `prepare_edit_trips`,
   `apply_change`, `undo_change`, `list_changes`), the
   confirmation request, and the change log on the profile page; with tests, and tried over
   HTTP against the seeded MariaDB — the import with a real line from the real Overpass.
   **Träwelling actions** (`prepare_traewelling_action`: `ignore`, `apply_times`, `reimport`,
   `dismiss`) built 2026-11-30, with tests, and tried on the restored copy: a waiting check-in
   ignored and undone; on conflicts flagged again from the copy's dismissed ones, new times applied
   to a trip and undone (every field back, duration included), a re-import and a dismissal, each
   undone. Not tried with a live Träwelling connection (the copy has none), which none of them needs.
   **Still to test:** the confirmation request in Claude Desktop.
5. MCP prompts (**built** 2026-11-30, see §8); production.
6. Later: bulk route edits, OAuth for claude.ai, then the network tools once
   `network-completion` is merged.

**First test with real data (2026-11-30).** A fresh Claude Code session, with a read-only token
against a restored copy of production, answered about 40 real questions from the tool
descriptions alone. Most worked (a year's trips away, the Pieterpad with its trains, trips by
month and weekday, line planning). What it lacked was mostly sorting, grouping and filtering:
smallest-first sorting, ranking single trips, tags as groups, several dates at once, trips
through a point or between two stations, per-map and per-province overviews, paging in
`resolve`. It also found misleading bits: diagram colours not following the legend, an error
that blamed the wrong thing, hours rounded to 0.1, "not visited" without saying a route passes.
All of those are now built or fixed, as described above. Not taken up: station altitude or
extreme points (no data), bus stops as places (a bigger change), and gaps in the station list.

**After every step, the same questions.** A fixed list of about fifteen real ones, asked through
Claude Code and judged by hand — "how many km by tram in 2025, per operator?", "which stations
in Gelderland have I only passed?", "what did I do on 3 May?", "have I been to Winterswijk, and
how?", "which countries did I travel in last year?" (the overlap case). Wrong tool, wrong
arguments or a wrong reading of the result means a tool description or result shape needs work;
that is how the descriptions get tuned, not by guessing.