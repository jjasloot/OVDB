# Region rail network completion — architecture v3

Show, per region, the passenger rail network with every ridden metre highlighted — green up to
the exact point where you got off — plus an exact percentage by route-kilometre. Like Trainlog's
country percent, but line-based instead of area-blob-based, computed from OVDB's own route
geometries, and defined by what actually carries passenger service.

The first two versions (Aug–Oct 2026) were validated in `tools/NetworkLab` on the Netherlands and
North Rhine-Westphalia; section 11 is that evidence, and its figures are from before v3.

### What changed in v3 (Dec 2026)

v2 asked "is this ride within 15 m of the line?". That finds every ridden metre, but it also turned
track green that was never ridden, which a high percentage does not show. Synthetic cases on the v2
code: a metro 8 m beside a ridden tram was 75 % covered, a separate line 6 or 12 m away 100 %, and
the first 100–250 m of every branch the train rode past. So:

1. **A ride is on one line at a time (5.2).** It covers the line whose track it runs along, not
   every line near it. Rail and urban rail compete with each other. The route is followed as a
   whole, so that a noisy recording doesn't hop between neighbours.
2. **What counts as one line is decided on more than names (4.5).** Equivalent parallel tracks,
   such as the four between Utrecht and Amsterdam, are one line; riding any of them covers it.
   Tracks are only kept apart when OpenStreetMap says they are different lines.
3. **Every stretch of track is assembled once (4.10).** A province is a selection of its country's
   network, and a country can be the sum of its parts, so totals add up and a correction holds
   everywhere.
4. **Holes in the denominator are listed (4.11)**, because they make the percentage better and so
   go unnoticed.

Not measured yet: the real percentages under v3. They need the real routes and Overpass data, and
will differ from section 11. Expect the totals to change too: v2 dropped the last 25–75 m of line
before a junction, and whole edges under about 1 km between two junctions.

## 1. Principles

1. **Coverage lives on samples, not edges.** The network is a lattice of 25 m samples along
   centerline geometry. A ride covers samples; coverage is the union of all rides per sample;
   the percentage is covered sample-length over total. Edges exist to carry geometry, a name
   and a station span — they are *containers*, never a binary covered/uncovered unit. There is
   no coverage threshold anywhere in the system.
2. **Service is truth; tags are fallback.** Whether a track is passenger network, and whether
   it is rail or urban rail, comes from OSM public-transport route relations. Way tags
   (`usage`, `railway:traffic_mode`) are the fallback for regions with poor relation coverage.
3. **Every rail-bound ride covers both networks.** The Rail/UrbanRail split organizes the
   denominator; geometry decides what a ride matches. A tram-typed ride over railway track
   (Köln line 7 to Benzelrath) covers it. Where a tram and a railway run side by side, the nearer
   one is the one that was ridden.
4. **The percentage never exceeds 100.** Only passenger-service track is in the denominator.
   Ridden non-passenger track (freight lines, museum lines without relations, depots) is shown
   and reported separately as *bonus km* — the station analogy: riding past counts, but it
   doesn't inflate a completion figure.
5. **Union across rides is mandatory.** Rides logged in legs, and arrive-then-depart pairs at a
   station, each cover part of a stretch; only their union is the truth.
6. **Curation is first-class.** OSM is never perfect; any way can be forced into Rail, into
   UrbanRail, or out of the network, keyed by stable OSM way id so it survives reassembly.
7. **Assembly may be slow, reading must be fast.** Assembly is a queued background job per
   region; matching is incremental per route; the read path is indexed joins plus bit
   operations on small bitmaps.

## 2. Concepts

| Term | Meaning |
|---|---|
| **Assembled region** | A region whose track was fetched and built: a country, or a Bundesland. |
| **Network** | The edges of one mode (`Rail` or `UrbanRail`) in a region, whether that region was assembled itself, lies in an assembled one, or is made up of several. |
| **Edge** | A stretch of deduplicated centerline between two break points (junction, passenger-flag change, override boundary, station, region border), capped at 10 km purely to bound bitmap size. Carries geometry, length, name, a from/to station label, its physical tracks, and `SampleCount`. |
| **Sample** | A point every 25 m along an edge (vertices included, gaps ≤ 25 m). The unit of coverage. |
| **Match** | A per-`(Route, Edge)` row holding a bitmap: one bit per sample where the route runs along the edge's track. |
| **Coverage** | Per sample: the OR of the bitmaps of all the user's instanced routes. |
| **Completion** | `Σ covered sample-length (passenger edges) / Σ passenger length`, exact. |
| **Bonus** | Covered sample-length on non-passenger edges. Reported next to, never inside, the percentage. |
| **Override** | A per-way curation record: Excluded, ForceRail, ForceUrbanRail or CountAsPassenger. |

## 3. Data model

The entities are in `OVDB_database/Models/`; what matters about each:

- **`RegionNetwork`** — one per assembled region and mode: run status, OSM timestamp, totals, and
  `Version`. The version is app-managed and raised only by a publish; 0 means never published.
- **`NetworkEdge`** — belongs to a `RegionNetwork`. `Geometry` is the line down the middle of its
  tracks, `Tracks` where the rails physically are (what rides are matched to), and
  `SimplifiedGeometry` a Douglas-Peucker version for display that keeps a subset of the original
  vertices, so completion intervals map onto it exactly (section 6). Further `SampleCount`,
  `IsPassenger`, `Name`, `Ref` (the line number), `Kind` (rail, light rail, subway, tram), the
  station span, and the OSM way ids that corrections are keyed by.
- **`NetworkEdgeRegion`** — the regions an edge lies in: the assembled one, those around it and
  those inside it. A region's network is `edges where Regions contains it`.
- **`RouteNetworkEdge`** — per route and edge, a bitmap with one bit per sample (at most 51 bytes)
  and its popcount. Exists from 4 covered samples.
- **`NetworkWayOverride`** — a correction, one per OSM way and valid wherever that way is.
  `RegionId` is the assembled region it was made in, which is rebuilt when it is undone.

Plus one field on the existing `RouteType`:

```csharp
/// Routes of this type run on rails and can cover network edges. OVDB-native: the matcher
/// must not depend on TrainlogType, which is Trainlog's export vocabulary, nor on IsTrain,
/// which means "train" specifically for statistics (tram and metro types have it off).
public bool MatchesRailNetworks { get; set; }
```

Seeded once by migration (`IsTrain`, or `TrainlogType ∈ {train, tram, metro}`, or a name
containing trein/train/zug/rail/tram/metro/subway/u-bahn, case-insensitive) and editable as a
checkbox in the route-types UI. Routes with no type, or a type with the flag off (bus, ferry,
walk), never match — a rail-replacement bus drawn along the railway covers nothing.

Cascade deletes do all invalidation: reassembling a network deletes its edges and thereby their
match rows; deleting a route deletes its match rows. One migration adds the five tables and the
flag.

## 4. Assembly pipeline

Hosted service `RegionNetworkAssemblyService`, modelled on `UpdateRegionService`: a static
`ConcurrentQueue<int>` of region ids, a loop with per-item try/catch so one failure never kills
the queue, progress over a new `MapGenerationHub.NetworkUpdateMethod = "RefreshNetwork"`
(regionId, mode, 0–100). One job assembles both modes of a region.

### 4.1 Three Overpass fetches, each cached

All through `IOverpassService.QueryAsync` (mirror failover) with the `UpdateRegionService`
retry pattern (3 attempts, 30 s × attempt). Area id = `OsmRelationId + 3_600_000_000`. The raw
responses are cached on disk per region (a configured path on the NAS volume, e.g.
`Networks:CachePath`, kept indefinitely — tens of MB per region); reassembly after a curation
change re-runs topology from the cache, and only an explicit "refresh from OSM" refetches.

1. **Track** — every rail-bound way, no usage filter, service tracks excluded:
   ```
   way["railway"~"^(rail|narrow_gauge|preserved|light_rail|subway|tram)$"][!"service"](area);
   out body; >; out skel qt;
   ```
   `[!"service"]` drops yards, sidings, spurs and crossovers — the main noise source. Rack
   railways are `rail`/`narrow_gauge` + `rack=*` and need nothing special. Funicular, monorail
   and ferries are out of scope (each would be a new mode). NL ≈ 32 MB, NRW ≈ 36 MB.
2. **Stops** — split points for urban rail (the `Stations` table deliberately excludes subway
   and tram): `node["railway"="tram_stop"]`, `node["railway"="station"]["station"="subway"]`,
   `node["railway"="station"]["station"="light_rail"]`. < 1 MB.
3. **Route relations** — member lists only, no geometry:
   `relation["route"~"^(train|light_rail|subway|tram)$"](area); out body;`. NL 7 MB, NRW 12 MB.

Parse all three streaming with `JsonTextReader` (never a DOM of a 36 MB response), keeping only
node coordinates, way node-lists with `railway`/`usage`/`railway:traffic_mode`/`name`/`ref`, stop
coordinates, and a `Dictionary<long wayId, PtService>` (flags Train, Urban) from relation
members with track roles (empty, forward, backward, alternate, main — not platform/stop).

**Large regions:** a Germany-scale fetch is hundreds of MB. Assemble its Bundesländer instead; the
country is their sum (4.10).

### 4.2 Classification (per way, before any topology)

```
mode      = railway ∈ {rail, narrow_gauge, preserved} ? Rail : UrbanRail
pt        = ptServices[wayId]                         // None | Train | Urban | Train|Urban
if relations cover the region (served ways ≥ RelationCoverageFloor of rail ways —
                                 a tunable guess at 30 %; measured 85 % NL, 74 % NRW):
    passenger = pt != None
    if mode == Rail && pt == Urban: mode = UrbanRail  // railway track served only by Stadtbahn
else:                                                 // fallback: tag heuristic
    passenger = usage ∉ {freight, industrial, military, test} && railway:traffic_mode != freight
override  = overrides[wayId]
    Excluded       → drop the way
    ForceRail      → mode = Rail
    ForceUrbanRail → mode = UrbanRail
    CountAsPassenger → passenger = true               // a piece the relations are missing
```

Relations are the truth where they exist: untagged freight lines (WLE, Tecklenburger Nordbahn)
and draisines have no passenger relation and demote to non-passenger — out of the denominator,
still visible, still bonus when ridden. The failure mode is graceful: a line whose relation is
missing in OSM stops inflating the percentage rather than showing red forever. The
`ClassifiedByRelations` flag on the network records which branch ran.

### 4.3 Topology per mode

Over that mode's ways only (a node shared by a tram way and a rail way is not a junction in
either network):

- **Junctions:** count node usage across ways (a node used twice anywhere, including twice
  within one way for a balloon loop, is a meeting point); split each way at *interior* meeting
  nodes into primitive segments.
- **Break nodes:** degree ≠ 2, or the two incident segments differ in passenger flag or in
  override — a line continuing as freight-only, or into an excluded stretch, must not merge
  through.
- **Chain walk:** start at every break-node end and merge through degree-2 nodes into maximal
  edges; a second pass sweeps pure cycles. Carry way ids and a name-by-length tally; the
  edge's `Name` is the dominant name.

### 4.4 Clip to the region polygon

`PreparedGeometryFactory.Prepare(region.Geometry)` once per job; `Contains` fast path,
`Intersection` for border edges, explode to pieces, drop slivers < 100 m.

### 4.5 Parallel tracks of one line

Parallel tracks of one line clutter the overview and count the km twice. `LineIdentity` decides
whether two tracks are one line:

| | Same line | Different lines | Neither |
|---|---|---|---|
| Kind | | one is subway, the other tram | |
| Both have `ref` | they share a number | they don't | |
| otherwise both have a name | equal | different | |
| otherwise | | | nothing says they differ |

The first row that decides, wins. **Neither** is treated as one line: most parallel track is
simply double or quadruple track, and nobody has to ride all four between Utrecht and Amsterdam.
Different lines are never merged, however close: an S-Bahn with its own number beside the main line
has to be ridden itself.

- Light rail mixes with both subway and tram, because a Stadtbahn is tagged as all three.
- A tunnel or bridge on one of the two says nothing: one track of a flyover dips under the other.
- In some places `ref` holds *track* numbers, which would split every double-track line. So per
  region and mode, `ref` is only used when neighbouring tracks mostly share theirs
  (`RefsIdentifyLines`).

Then, without synthesizing a centerline, per sample:

- Priority-order edges: longer wins, index breaks ties (a total order — no cycles for 3–4 tracks).
- A sample is a **shadow** when a higher-priority edge of the same line and passenger flag runs
  alongside it (≤ 20°, mod 180). For tracks known to be the **same** line the reach is 60 m, so it
  stays one line around a station or a flyover. For **neither** it is 25 m for rail and 35 m for
  urban rail (street-tram direction pairs sit further apart).
- Beyond its end another edge is a continuation, not a neighbour. v2 missed this and lost line
  before every junction.
- **Centerline averaging:** every visible sample moves to the mean of itself and its aligned
  lower-priority partners within 15 m, so a track pair renders as one line down the corridor
  middle and side-hops at transitions self-heal. The 15 m cap (tighter than hideDist) stops
  tram pairs on parallel streets from centerlining through the block between them.
- **Smoothing:** flip runs < 150 m to their surroundings; flip interior *visible* runs < 1 km
  that have shadow on both sides, while the partner stays within 70 m (corridor flicker — a partner weaving across hideDist as a
  shared right-of-way narrows and widens; a genuine divergence ends at a junction instead).
- Cut along the sample chain: visible runs (averaged) become edges, shadow runs disappear.
- **Tracks.** After all cuts, every original track, visible or not, is divided over the final edges
  of its line that it runs along (within 80 m) and stored as their `Tracks`. Matching uses these,
  never the averaged line: averaging moves a line by several metres, towards its neighbour too.

### 4.6 Station and stop splitting — display structure

Snap every rail station (DB `Stations` of the region) onto every surviving Rail edge within
75 m, and every OSM stop onto every UrbanRail edge within 75 m; split at the nearest point, no
split within 100 m of an edge end or another split. Record the station name on the resulting
edges' `FromStation`/`ToStation`.

In v1 this made rides end on edge boundaries so binary coverage could be right. In v2 coverage
is per sample and needs none of that; splitting remains because it gives every edge, and so
every uncovered run, a human label ("Utrecht Centraal – Bunnik" rather than "4.3 km unnamed"),
and because it stops edge names bleeding through stations (the "Goudse lijn" that continued
southeast past Utrecht CS).

### 4.7 Length cap — storage

Edges longer than 10 km are cut into equal parts with interpolated break points. This bounds
the per-edge bitmap at 401 bits; it has no coverage meaning (v1's 5 km chunking did, and is
gone).

### 4.8 Finishing

- `LengthKm`: haversine over the coordinates (extract `DistanceCalculationHelper`'s private
  formula into a shared helper; no ×1.0064 — that is a route-import calibration).
- **The match lattice — the stored count is the contract.** Assembly computes
  `SampleCount = floor(L / 25) + 1` (plus one when `L` is not a multiple of 25 m) from the
  projected length and stores it. From then on sample *i* sits at chainage `i · L / (n − 1)`
  and has fraction `i / (n − 1)`; nothing downstream depends on the projection or on 25 m being
  exact. This matters because the projection is anchored at the region centroid and
  `Region.Geometry` is rewritten on every region re-import — a count recomputed from a moved
  centroid could shift bit positions under stored bitmaps. (`NetworkLattice` in the app; the
  lab's per-segment `Sample()` inside dedup and splitting is a different, assembly-internal
  sampler and must not be reused for matching.)
- `SimplifiedGeometry`: Douglas-Peucker 0.0001° (~10 m), endpoints preserved by construction.
- `TotalKm`/`BonusKm`/`EdgeCount` on the network row.

### 4.9 Persistence and rematch

**Publish** both modes as one transaction: delete the old edges (cascade removes their matches),
insert the new ones in batches of 500 with a cleared change tracker, update the network rows
(`Version++`, `Status = Ready`), build the match index from the uncommitted edges, match every
eligible route of the region and insert the rows (§5.3), commit. Readers therefore switch from the
old version to the new one with its coverage complete; there is no window with new edges and no
coverage. The index is put in the index cache only after the commit.

The app's DbContext uses `EnableRetryOnFailure`, which rejects bare user transactions; the whole
publish runs through `Database.CreateExecutionStrategy().ExecuteAsync`, each attempt starting
from a cleared change tracker with fresh entities. (The acceptance harness uses the app's exact
options for this reason: without the retrying strategy it passed while the app failed.)

A publish holds `NetworkWriteLock`, which the match queue also takes per work item, so a route
rematch can never interleave with a publish (it would either reference deleted edges or commit
just before the publish read the route and be lost).

**Status vs readability.** `Status` describes the latest run (`Queued` when enqueued, `Assembling`,
`Ready`, `Failed` with `Error`). Readers never look at it: a network is readable once published
(`Version > 0`) and keeps serving its last published version while a run is going and after a run
failed. The queue is in memory, so
at startup any `Queued`/`Assembling` row is marked `Failed` ("interrupted by a restart") instead
of showing as running forever.

Progress over SignalR: fetch 0→20, topology+dedup+split 20→80, publish 80→99, and
**100 only after the commit** — 100 means "reload now". The same holds for the rematch
progress (`RefreshNetworkMatches`).

**Overpass answers.** A response counts only when it is complete JSON with `elements` and no
`remark` containing "error": Overpass reports a query timeout or out-of-memory with HTTP 200 and
a cut-off element list, which would otherwise be cached and republished on every curation. The
track query allows Overpass 900 s; `OverpassService` routes queries whose `[timeout:N]` exceeds
180 s through a separate `OSM-LongQuery` HttpClient (1020 s) instead of the shared 240 s one.
Data more than 7 days old is refused as well: a mirror that had silently stopped updating in July
2026 kept answering normally, and a network is kept for months.
Track data without any track, or with ways whose nodes are missing, fails the run and is thrown away:
a server that doesn't know the area answers with nothing and no error, and publishing that would
replace a good network by an empty one.

### 4.10 Regions within regions

An edge is cut where it crosses the border of a region inside the assembled one (`RegionSplitter`),
and `NetworkEdgeRegion` records where each piece lies. Stretches under about 100 m stay with their
surroundings, so a line weaving along a border is not shredded. Pieces are then wholly in or out,
and figures per province add up to the country's.

- A country can be assembled whole (the Netherlands) or part by part (Germany). In the second case
  its network is the sum of the parts done so far, and the page says how many that is.
- Track belongs to one assembled region only. A region inside an assembled one can't be assembled
  itself (the API answers 409 with the name of the outer one), and assembling a region absorbs the
  networks and corrections of regions inside it.
- An edge crossing between two separately assembled regions ends at the border in both.

### 4.11 Possible gaps

Passenger track is what route relations run over. A hole in a relation removes a stretch from the
total, and the percentage only improves. `NetworkGaps` lists places where a passenger line stops
dead and reaches another passenger line within 5 km over track that does not count, shortest first.
Admins see the list on the page and can answer with CountAsPassenger; better still is fixing the
relation in OSM. Some entries are right as they are: a freight link from a terminus to another line.

## 5. Matching

Service `NetworkMatchService` plus a hosted queue `NetworkMatchQueueService` with two work items:
`RouteChanged(routeId)` and `NetworkChanged(regionId)`.

### 5.1 Constants

| Constant | Value | Why |
|---|---|---|
| `ToleranceM` | **15 m** | A route this near its track covers it outright. Most are drawn on OSM geometry and lie exactly on it. |
| `StrayToleranceM` | 40 m, for up to ~500 m | GPS recordings wander. A stray stretch counts only between stretches that are within 15 m, and only on the line the route is following. |
| `MaxAngleDeg` | 35° | A route runs along a track, not across it. |
| `SwitchCost` | 50 | `LineFollower`: how much evidence it takes to change lines away from a junction. 10 and 25 hopped more and found no more (8.1). |
| `AtEndM` | 50 m | `LineFollower`: this near both edges' ends, changing from one to the other is free. |
| `SampleSpacingM` | 25 m | The lattice. Shared by assembly (`SampleCount`) and matching. |
| `MinStoredSamples` | 4 | Rows exist from ~100 m of coverage; crossings store nothing. An edge with fewer samples (a sub-50 m connector) stores a row when every sample is covered, or completion could never reach 100%. |

No coverage threshold.

### 5.2 Matching one route

Everything runs in a **local equirectangular frame** (lat₀ = centroid of the assembled region;
x·cos lat₀·111320, y·111320) so planar distances are metres. The index holds the rail and urban
edges of an assembled region together, so that they can compete.

```
if !route.RouteType.MatchesRailNetworks: nothing to do
// Which line is it on? (LineFollower)
for each point of the route, every 25 m: the edges with a track within 40 m running the same way
choose one edge per point so that the whole route costs least (Viterbi):
    cost of a point  = (distance / sigma)^2 / 2, at most 50
                       sigma = 1.5 x the route's median distance to track, 0.5-8 m:
                       a route drawn on the tracks simply gets the nearest at every point
    cost of a change = 50, or nothing where both edges end nearby
// What did it cover there?
for each chosen edge, for each sample on its lattice (4.8):
    d = distance from the edge's nearest track there to the part of the route on that edge
    covered if d <= 15 m, stray if d <= 40 m
stray runs of at most 20 samples beside covered ones become covered, and so does one missed sample
store the row if at least 4 samples are covered (all of them on an edge shorter than that)
```

Known limit: a poor recording (10 m off on average) of a line with another a few metres beside it
can still follow the wrong one. Routes drawn on OSM geometry don't have this problem.

### 5.3 Work items

`RouteChanged`: match the route against every assembled region it lies in (CPU only, on
cached indexes), then delete its rows and insert the new ones in one transaction. Enqueued:

- after every route creation (`RoutesController` KML, GPX and GeoJSON imports, the
  `ImporterController` wizard, and MCP imports once their transaction has committed);
- when the type changes (route update — only when `RouteTypeId` actually changed; renames and
  map edits don't touch match rows, which are per route — edit-multiple, type deletion);
- when a type's `MatchesRailNetworks` flag is flipped (every route of that type);
- whenever regions are reassigned and the assignment changed: the per-route assign-regions
  endpoint, `AdminController`'s batch, and the background refresh (`RefreshRoutesService`). A route newly placed in a region with a published
  network must get matched; an unchanged one is not requeued.

Route deletion needs no hook: the match rows cascade. Route geometry is immutable after creation
in OVDB (a redrawn route is a new route); if that ever changes, that path must enqueue too.

`NetworkChanged` (admin rematch): one transaction that deletes the region's rows and rewrites
them. The shared body (`WriteMatchesAsync`, also used inside a publish) iterates routes in
`route.Regions ∋ region` with `MatchesRailNetworks`, in pages of 200 (13k routes ≈ 380 MB of
geometry if materialized at once), inserts per page, and reports progress.

## 6. Read path

`NetworkCompletionController` (`/api/networks`), all `[Authorize]`:

- **`GET /api/networks/regions`** — every region with a network, per mode: `totalKm`, `bonusKm`,
  `edgeCount`, `assembledAt`, `classifiedByRelations`, plus `assembledIn` (the assembled regions it
  comes from) and `partsDone`/`partsTotal`. Drives the picker; it is
  deliberately user-independent (the covered km come from the completion call for the
  selected network, not from scanning every match row to fill a dropdown).
- **`GET /api/networks/region/{regionId}/{mode}/geometry`** — static: `{ version, totalKm, edges:
  [{ id, name, fromStation, toStation, lengthKm, isPassenger, geometry }] }` with simplified
  GeoJSON; the ETag combines the versions of the
  networks involved, `Cache-Control: private, no-cache`. A 304 repeats the ETag, and
  `If-None-Match` is parsed per RFC 9110 (lists, weak tags, `*`). NL rail ≈ 1–2 MB raw, ~300 KB gzipped.
- **`GET /api/networks/region/{regionId}/{mode}/completion?from=&to=`** — the per-user part. `from`/`to` are
  calendar days (`yyyy-MM-dd`, both inclusive), compared as `Date >= from && Date < to + 1 day`:
  trip dates are days, and a timestamp sent from a UTC+ browser would drop the last day.

  ```csharp
  var rows = await db.RouteNetworkEdges
      .Where(m => m.Edge.Network.Mode == mode && m.Edge.Regions.Any(r => r.RegionId == regionId))
      .Where(m => m.Route.RouteMaps.Any(rm => rm.Map.UserId == userId))
      .Where(m => m.Route.RouteInstances.Any(ri =>
          (from == null || ri.Date >= from) && (to == null || ri.Date < toExclusive)))
      .Select(m => new { m.NetworkEdgeId, m.CoveredSamples, m.Edge.SampleCount, m.Edge.LengthKm, m.Edge.IsPassenger })
      .ToListAsync();
  // per edge: union = OR of bitmaps; coveredKm += LengthKm * popcount(union) / SampleCount
  // intervals = run-length encode union into [start, end] fractions of the FULL geometry's
  //             length (a run a..b spans fraction (a − ½)/(n − 1) .. (b + ½)/(n − 1), so a
  //             fully covered edge is exactly [0, 1]), then re-expressed as fractions of the
  //             SIMPLIFIED geometry's length via the kept vertices (SimplifiedChainage), 3 decimals
  // → { version, percent, coveredKm, totalKm, bonusKm,
  //     edges: [{ id, intervals: [[0.000, 0.412], [0.655, 1.000]] }] }   // only edges with coverage
  ```

  **Consistent reads.** The read endpoints run two or three queries; a publish landing between
  them replaces every edge. Each endpoint re-reads the network's version afterwards and starts
  over (at most three times) when it changed, and the completion carries its `version` so the
  client can tell when the geometry it holds is from another version and refetch both.

  Indexed joins plus ORing a few thousand ≤ 51-byte bitmaps: tens of milliseconds. No cache
  table unless proven necessary. Nothing bit-shaped reaches the browser: the client cuts the
  simplified polyline by length fraction, and because the fractions were mapped through the
  vertices the simplifier kept, the cut lands exactly where the ride ended even on edges whose
  simplified length differs from the full one by several percent (measured worst case 94 %).

- **`GET /api/networks/region/{regionId}/{mode}/missing`** — uncovered runs ≥ 500 m, grouped by edge
  name and station span and, within that, by connectivity (only edges sharing an endpoint
  join), summed km, descending: the "what should I ride next" list. The connectivity step
  matters because track numbers ("Spoor 6") and unnamed track repeat across a region; without
  it they pool into one entry of scattered slivers.
- **`GET /api/networks/region/{regionId}/{mode}/gaps`** (admin) — the possible gaps of 4.11.
- **Curation (admin):** `GET /api/networks/region/{regionId}/overrides`;
  `POST …/overrides` with `{ osmWayIds, kind }` upserts one override per way (Excluded /
  ForceRail / ForceUrbanRail / CountAsPassenger), all with one shared timestamp so the UI shows one curated stretch
  as one entry; `POST …/overrides/remove` with `{ osmWayIds }` undoes such a group, and
  `DELETE …/overrides/{osmWayId}` removes one way. Every mutation enqueues a reassembly of the
  region from the cached fetch, so the map changes without an Overpass call. Requests for a
  region that is still waiting in the queue merge into that run (a refetch wins), so a burst of
  curation costs one reassembly. The POST rejects an unknown kind, non-positive way ids and more
  than 2,000 ways.
  `GET /api/networks/edges/{edgeId}/ways` (admin) returns the assembled region and the OSM way ids an edge
  was built from — what the map's override action sends.
- **Admin:** `POST /api/networks/region/{regionId}/assemble` (`refresh=true` refetches OSM),
  `POST …/rematch`; `GET …/status` (any user, but the failure text only for admins).

**Percent semantics:** `coveredKm / totalKm` over passenger edges only, exact to the sample,
one decimal, never rounded to 100.0 unless every passenger sample is covered. Bonus km shown
beside it ("+ 152 km outside the passenger network").

## 7. Frontend

New stats page `stats/network-completion` beside `region-stats` and `station-completion`:

- **Pickers:** region (published networks, grouped by country), mode tabs. (A date/year filter
  is supported by the API but not yet in the UI.)
- **Map:** Leaflet with the existing base layers. From the geometry payload draw every edge thin
  (passenger: red; non-passenger: faint dashed). From the completion payload, cut each listed
  edge's simplified polyline at its interval fractions (walk cumulative length) and draw the
  covered pieces thick on top — passenger green, non-passenger teal dashed. Green ends exactly
  where the ride ended. Geometry cached client-side by `(region, mode, version)`; a filter
  change refetches only the small completion payload.
- **Header:** percent (one decimal), covered / total km, bonus km, "classified by route
  relations" or "by tags" as a small caveat badge.
- **Missing list** under the map from the `missing` endpoint, each entry zooming the map to it
  (for admins it also selects the run's longest edge for curation: the keyboard path).
- **Curation (admin):** clicking an edge selects it; the actions are Exclude, Force Rail, Force
  UrbanRail and, on track that does not count, Count as passenger track; applying enqueues reassembly. A per-region overrides list to review and undo.
- **Live updates:** the page opens the SignalR connection itself, and reloads on
  `RefreshNetwork` 100 (a publish of the selected region; the region list is reloaded and the
  selection kept valid) and on `RefreshNetworkMatches` 100 for the selected network (an admin
  rematch). The map is fitted only when a different network is shown, so a reload after
  curation keeps the view.
- **Admin:** "assemble network" / "refresh from OSM" per region, progress via `RefreshNetwork`;
  when a run ends failed, the region card shows the error (the old version stays online).
- **Route types:** a "runs on rails" checkbox sets `MatchesRailNetworks`. The PUT takes it as
  optional, so a client that omits it leaves the stored value alone; flipping it rematches every
  route of that type.
- i18n keys in `en.json` and `nl.json`.

## 8. Testing (OV_DB.Tests)

Topology (pure functions over synthetic ways): chain → one edge; T → three; X → four; way-end
touching an interior → split; balloon loop → neck is a junction; passenger-flag and override
boundaries are break nodes; clipping drops slivers; 10 km cap preserves total length.

Classification: served way → passenger; unserved → not; rail way with only urban relations →
UrbanRail; override wins; fallback heuristic when relations are sparse.

Dedup: two parallel tracks 6 m apart → one averaged edge with both tracks; distinct named
lines 20 m apart → two edges; a 300 m visible gap between shadows is flipped; a 2 km one is
not.

Lattice: `SampleCount` from the chainage formula equals the matcher's bit count for edges whose
length is and is not a multiple of 25 m; interval fractions round-trip to the right chainage.

Matching: parallel at 5 m → all bits; at 40 m → none; perpendicular crossing → < 4 bits,
no row; ride on one of several tracks → line covered; two routes covering halves → union
complete; type without `MatchesRailNetworks` → nothing.

Read path: intervals from a bitmap `11110000111` → `[[0,0.4],[0.8,1]]`-style pairs; coveredKm
exact; only instanced, owned, date-filtered routes count; shared edge counted once.

From track to coverage (`NetworkCoverageTests`), including what must **not** turn green: a numbered
line 6, 12 or 18 m beside a ridden one, a metro beside a tram, a tram beside a railway, a branch
beyond its first metres. Four equivalent tracks are one line whichever is ridden; junctions cost no
length; GPS noise up to 12 m; provinces add up to the country; taking a ride away uncovers its track.

### 8.1 Real track (21 Dec 2026)

Overpass wasn't reachable, so the track came from the Overture Maps release of 16 Dec 2026, which is
OSM data without `ref` and route relations. Journeys were random walks through the connected track,
so the right answer is known. "Found": the part of the journeys that turned green. "Wrong": green
that wasn't ridden, as a share of the distance travelled. The worst figure of the areas and modes:

| Route | Found, first v3 | Found, now | Wrong, first v3 | Wrong, now |
|---|---|---|---|---|
| Drawn on the track | 98.9 % | 99.95 % | 1.4 % | 1.3 % |
| Simplified to 10 m | 98.9 % | 99.95 % | 3.4 % | 2.3 % |
| Recorded, 5 m off, a point every 80 m | 98.9 % | 99.95 % | 7.7 % | 3.4 % |
| Recorded, 10 m off, a point every 80 m | 98.6 % | 99.3 % | 12.4 % | 7.3 % |
| Recorded, 5 m off, a point every 15 m | not measured | 99.95 % | not measured | 4.3 % |

What is wrongly green on exact routes is mostly 100-250 m at a junction, where both branches still
share a path. The metro beside the railway in Amsterdam is the worst place for recordings. Riding
every passenger track gives 99.99 %, so 100 % is within rounding of reachable.

Not covered by this: `ref` (whether line numbers can be trusted is a vote among neighbouring tracks,
which can go wrong in a small area with few double-track lines) and the real routes and percentages.

The same can be done with real data, and is the best check after the first assembly: compare the
completion with and without a period (`from`/`to`) and see whether what disappears is what was
ridden then.

## 9. Sizing

Measured on v2:

NL rail: 2,762 passenger route-km after dedup → ~1,700 edges post-split, ~110k samples.
Assembly ~45 s in the lab (dedup dominates), of which the one-time fetch is excluded; NRW ~100 s.
Matching 2,735 eligible routes against NL in ~7 s, 902 against NRW in ~13 s. Match rows: tens
of thousands per network at ≤ 51 bytes each. Geometry payload ~300 KB gzipped; completion
payload a few KB.

## 10. Rollout

Steps 1–4 describe v2. v3 has been tested on synthetic data and a real database, not yet on real
regions; that is the next step, by comparing with section 11 and explaining each difference.

1. Migration: four tables, `RouteType.MatchesRailNetworks` with its seed. Entities, assembly
   service, three cached fetches, classification, topology, dedup, splitting. Assemble
   **Netherlands** and eyeball the network against the lab's output before matching exists.
   **Done (branch `network-completion`, 2026-10-05).** Acceptance harness:
   `tools/NetworkLab> dotnet run -- port-check <regionId>` runs the app's real
   `RegionNetworkAssemblyService` against the dev database from the lab's cached fetches and
   prints the persisted rows; passenger/bonus km must equal the lab's to 0.1 km. The harness
   uses the app's exact DbContext options (including the retrying execution strategy), runs
   the publish, then a standalone rematch, and prints coverage after each: both must agree.
2. Matching service and queue hooks; rematch NL; compare numbers with the lab (99.6 % rail,
   93.7 % urban at 20 m — expect ~equal at 15 m). **Done** — identical to the lab (§11.1).
3. Read API, stats page with partial rendering, missing list. **Done**: `Network` tab in
   Stats, `NetworkCompletionController` read endpoints, admin assemble/refresh buttons.
4. Curation UI and overrides. **Done**: override endpoints, and an admin-only Curation card
   on the Network tab — click a stretch, then Exclude / Force rail / Force urban rail; the region
   reassembles from the cached fetch and the tab reloads itself when SignalR reports 100 %.
5. Provinces and neighbouring countries on demand; per-sub-region fetch when a large country is
   wanted; a Swiss region to confirm rack railways.

Not in v1: periodic automatic reassembly, a completion cache table, funicular/monorail/ferry
modes.

## 11. Evidence: the NetworkLab validation (Aug–Sep 2026)

`tools/NetworkLab` is a standalone console app (reads the dev database, caches each Overpass
fetch once, exports GeoJSON for `viewer.html`). It ran the full pipeline on the Netherlands
(region 1) and North Rhine-Westphalia (region 5) with the user's real routes. Final numbers:

| Network | Passenger route-km | Covered @20 m | Bonus ridden |
|---|---|---|---|
| NL Rail | 2,762 | **99.6 %** (missing list empty) | 152 km |
| NL UrbanRail | 487 | 93.7 % (94.0 % fractional) | 23 km |
| NRW Rail | 3,558 | **97.8 %** | 402 km |
| NRW UrbanRail | 764 | 74.8 % (75.9 % fractional) | 14 km |

What each design decision was learned from:

- **Union across rides (principle 5).** The VSM museum line, logged as three legs, and the
  STAR station at Stadskanaal, where one route arrived and another departed, both read ~0.53
  covered under per-route fractions although every metre was ridden. Per-sample union fixed
  both at even 10 m. Bitmaps on match rows follow from this.
- **Route relations (principle 2).** Switching the passenger flag from tags to relations took
  NRW rail from 83.1 % to 97.8 %: ~680 km of unserved track (WLE, Tecklenburger Nordbahn,
  Extertalbahn, Almetalbahn, Wiehltalbahn, draisines) left the denominator and the user's rides
  over them became bonus. The Rotterdam Beverwaard tram depot — 131 edges / 13.8 km of bare
  `railway=tram` with no tag or landuse to filter on, all falsely "covered" because depot
  spacing is inside the tolerance — fixed itself: depot tracks carry no relations. Caveat that
  motivates the override: museum lines are inconsistently mapped (Krefelder Schluff has a
  relation, the VSM does not).
- **Symmetric eligibility (principle 3).** Köln Stadtbahn line 7 to Benzelrath runs on
  `railway=rail` (ex-KFBE); with tram-typed rides restricted to UrbanRail it could never turn
  green. Relations then moved that track to UrbanRail anyway, but the symmetric rule stays —
  it is what makes the system robust to the next such case.
- **Tolerance (5.1).** Rail coverage barely moved between 10 and 30 m (wizard geometry is
  track-accurate); non-passenger bonus km grew 88 → 107.5 km (NL) and 207 → 261 km (NRW) with
  tolerance — parallel freight tracks, i.e. false positives. After twin probes made real
  coverage tolerance-flat, 15 m became free.
- **Dedup (4.5).** Per-sample shadowing brought NL rail from 5,324 track-km to 2,762 route-km
  (ProRail: ~3,000; the shortfall is 4-track sections collapsing to one line, as wanted) and
  halved matching time. v1 kept one physical track and lost hidden-side rides beyond the
  tolerance (NL urban 90.7 % @10 m vs 92.2 % @30 m); averaging + twin probes made it flat
  (92.1–92.4 %). The user spotted single/double flicker SE of Utrecht; the "interior visible
  run with shadow on both sides" rule removed it (gray zone → 0 edges) and 44 km of
  double-counted corridor fragments.
- **Mid-edge termini (principles 1, 4.6).** Measured cost of binary edges on in-progress
  regions: NRW rail had 36 km ridden-but-uncounted across 51 partial edges (~0.85 pp), NRW
  urban 13.8 km; Köln's Nord-Süd-Stadtbahn sat at 0.73 and appeared in the missing list though
  mostly ridden. Station splitting recovered ~11 km, fractional credit ~22 km more. That
  experience — three patches to make binary edges honest — is why v2 drops the binary edge.
- **Modes.** Four modes (Rail/LightRail/Metro/Tram) became two: the distinction is hopeless in
  OSM tagging and in user perception (Ruhrgebiet Stadtbahn is all three), and it fragmented
  coverage. Urban edges split at OSM stops, not DB stations (which exclude tram/metro).
- **Rejected alternatives.** Buffered-polygon coverage (Trainlog's model: area-weighted,
  first-touch marks a blob), hex-grid coverage, and station-pair graphs lost to the geometric
  network at the outset; junction-projection conflation and buffer/skeleton centerlines lost
  to per-sample shadowing for double track.

Pre-existing data quirk seen along the way: the stored Netherlands region polygon (and the
Overpass area) includes the Caribbean — an Aruba tourist trolley landed in the NL urban network.

### 11.1 v2 conformance run (2026-10-05)

The lab was switched to the v2 dialect — uniform chainage lattice for matching, the 4-sample
storage floor, interval export, partial rendering in the viewer — and rerun on both regions
from the cached fetches. This is the reference output the port must reproduce:

| Network | Route-km | @15 m (default) | @20 m | vs. §11 @20 m |
|---|---|---|---|---|
| NL Rail | 2,762.1 | **99.6 %** (2,749.9 km) | 99.6 % | identical |
| NL UrbanRail | 486.9 | **93.9 %** (457.0 km) | 93.9 % | −0.1 pp |
| NRW Rail | 3,558.3 | **97.9 %** (3,482.1 km) | 97.9 % | identical |
| NRW UrbanRail | 764.1 | **75.3 %** (575.4 km) | 75.5 % | −0.4 pp |

Percentages are the exact (fractional) figure. Lattice equivalence holds: the per-segment and
chainage samplers agree to ≤ 0.1 pp on rail; the urban drift comes from the storage floor —
4 samples (~100 m) is stricter than the lab's earlier 5 %-of-edge floor on the short
stop-split urban edges, and is the intended behaviour. NL matched 2,735 eligible routes in
8 s, NRW 902 in 8 s.

**Simplified-geometry gate: failed, and fixed differently than the doc assumed.** Overall
simplified/full length is 99.6–99.9 %, but the worst edges ≥ 500 m sit at 94–98 %: a curvy
half of an edge loses more length than a straight half, so a fraction of *full* length lands
visibly off when applied to the *simplified* polyline. Instead of tightening the simplifier,
intervals are **re-expressed in the simplified geometry's own chainage**, mapped through the
vertices Douglas-Peucker keeps (it preserves original vertex coordinates exactly, so the
piecewise-linear mapping between the two chainages is lossless). The completion endpoint does
this before emitting intervals; the "within ~1 %" constraint on `SimplifiedGeometry` is gone.

**Port acceptance (same day):** the app's `RegionNetworkAssemblyService`, fed from the lab's
cached fetches via `port-check`, persisted NL Rail 2,762.1 / 361.7 km and UrbanRail
486.9 / 56.2 km (passenger / non-passenger) — identical to the lab, and with the lab's cap
raised to 10 km identical edge counts too (1,437 / 1,309) — with 745 + 842 edges carrying
hidden twins, 755 + 873 station labels and a maximum edge of 9.99 km. Dedup, twin attachment,
splitting and the cap all survived the move.

**Matching acceptance (slice 2):** the app's `NetworkMatchService` rematched NL in 35 s and
the completion math over all instanced routes gave Rail 2,749.9 / 2,762.1 km = 99.6 % and
UrbanRail 457.6 / 486.9 km = 94.0 % — the lab's 15 m figures to 0.1 km. Bonus km reads
~12 km higher in the app (162 vs 150) only because the lab's bonus column is still the old
binary ≥ 75 % figure while the app credits partially ridden freight chunks fractionally.
Two seed findings: the first seed flagged "Trainbus" (`TrainlogType=bus`, a rail-replacement
type named after trains) and "Funicular train" (exported as `helicopter`) as rail-bound; the
migration now treats `TrainlogType` as authoritative where set, so the name heuristic only
decides for types without one.

## Appendix A — decisions

- Percentage over 100 % was considered and rejected; bonus km instead.
- Two modes, not four. Trains, trams and metros all cover both.
- `TrainlogType` is not an OVDB concept and does not drive matching; `MatchesRailNetworks` does.
- Partial rendering is a core requirement, not a follow-up.
- Museum lines without route relations are bonus, not passenger network; fix per case with an
  override or in OSM.
- Every stretch of track is assembled once; sub-regions are selections (4.10).
- Parallel tracks are one line unless tagged as different lines (4.5).

## Appendix B — alternatives considered for v3

- **Matching on OSM way ids** instead of geometry: exact for routes drawn from OSM, but those ids are
  not stored on existing routes, ways are split and replaced over time, and GPS recordings have none.
- **Full map matching (HMM)** through the track graph. 5.2 is the light version: the same idea, but
  over nearby lines instead of a routable graph, so a gap in the track data can't break it.
- **Completion per pair of stations**: easy to explain, but gives nothing for a stretch ridden
  halfway. Stations stay labels.
- **Official network data** (ProRail, DB InfraGO): no common format across countries and no relation
  to the drawn routes. Useful as a check on the totals.
