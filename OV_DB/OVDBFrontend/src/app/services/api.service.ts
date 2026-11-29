import { Injectable, inject } from "@angular/core";
import { Observable } from "rxjs";
import { HttpClient, HttpParams } from "@angular/common/http";
import { environment } from "src/environments/environment";
import { Route, RouteList } from "../models/route.model";
import { RouteType } from "../models/routeType.model";
import { Map } from "src/app/models/map.model";
import { OSMDataLine } from "../models/osmDataLine.model";
import { OSMLineStop } from "../models/osmLineStop.model";
import { DateTime } from "luxon";
import { AdminMap } from "../models/adminMap.model";
import { AdminUser } from "../models/adminUser.model";
import { MultipleEdit } from "../models/multipleEdit.model";
import { RouteInstance } from "../models/routeInstance.model";
import { StationMap } from "../models/stationMap.model";
import {
  BackfillReadiness,
  OSMStop,
  RouteGeometry,
  StationBackfillItem,
  StationSuggestionsForRoute,
  StationView,
  StationVisitDates,
  StationVisitLevel,
  StationVisitState,
  TripCandidateGroup,
} from "../models/stationView.model";
import { StationAdminProperties } from "../models/stationAdminProperties.model";
import { MapDataDTO } from "../models/map-data.model";
import { RegionOperators } from "../models/region-operators.model";
import { RegionStat } from "../models/region.model";
import { PunctualityStats } from "../models/punctuality.model";
import { YearInReview } from "../models/year-in-review.model";
import { MissingStation } from "../models/missing-station.model";
import { Replay, StationReplay } from "../models/replay.model";
import { Achievements } from "../models/achievements.model";
import { Features } from "../models/features.model";
import { UserProfile, UpdateProfile, ChangePassword, TraewellingTagMapping, TrainlogOperatorMapping } from "../models/user-profile.model";
import { McpToken, CreateMcpToken, CreatedMcpToken, McpChange } from "../models/mcp-token.model";
import { RouteInstanceListResponseDTO } from "../models/routeInstanceList.model";
import { 
  TrawellingConnectionStatus, 
  TrawellingConnectResponse, 
  TrawellingStatusesResponse,
  TrawellingTripsResponse,
  TrawellingStats,
  RouteInstanceSearchResult,
  LinkToRouteInstanceRequest,
  LinkToRouteInstanceResponse,
  TrawellingIgnoreResponse
} from "../models/traewelling.model";
import { StationMergeRegion, StationMergePairsResponse } from "../models/stationMerge.model";

/** Structured filters for the routes list, on top of the free-text search. */
export interface RouteListFilters {
  typeId?: number | null;
  mapId?: number | null;
  operatorId?: number | null;
  year?: number | null;
  /** Routes list only: "operator", "type" or "trips" — routes without one. */
  missing?: string | null;
}

@Injectable({
  providedIn: "root",
})
export class ApiService {
  private httpClient = inject(HttpClient);


  getRoutesWithMissingSettings(): Observable<Route[]> {
    return this.httpClient.get<Route[]>(
      environment.backend + "api/routes/missingInfo"
    );
  }

  getTypes(guid?: string): Observable<RouteType[]> {
    if (!guid) {
      return this.httpClient.get<RouteType[]>(
        environment.backend + "api/routetypes"
      );
    }
    return this.httpClient.get<RouteType[]>(
      environment.backend + "api/mapfilter/types/" + guid
    );
  }

  addRouteType(routeType: RouteType): Observable<any> {
    return this.httpClient.post<RouteType>(
      environment.backend + "api/routeTypes",
      routeType
    );
  }
  updateRouteType(routeType: RouteType) {
    return this.httpClient.put<RouteType>(
      environment.backend + "api/routeTypes",
      routeType
    );
  }

  deleteRouteType(typeId: number) {
    return this.httpClient.delete(
      environment.backend + "api/routetypes/" + typeId
    );
  }

  /** Trips and km per map this year, for the home page. */
  getMapsSummary(): Observable<{ mapGuid: string; trips: number; distanceKm: number }[]> {
    return this.httpClient.get<{ mapGuid: string; trips: number; distanceKm: number }[]>(
      environment.backend + "api/stats/maps-summary"
    );
  }

  getMaps(): Observable<Map[]> {
    return this.httpClient.get<Map[]>(environment.backend + "api/maps/");
  }

  addMap(map: Map): Observable<Map> {
    return this.httpClient.post<Map>(
      environment.backend + "api/maps",
      map
    );
  }
  updateMap(map: Map) {
    return this.httpClient.put<Map>(
      environment.backend + "api/maps",
      map
    );
  }

  deleteMap(mapId: number) {
    return this.httpClient.delete(environment.backend + "api/maps/" + mapId);
  }
  /** Trip properties used on a map with their most common values, for the map filter. */
  getMapProperties(guid: string): Observable<{ key: string; isBool: boolean; values: string[] }[]> {
    return this.httpClient.get<{ key: string; isBool: boolean; values: string[] }[]>(environment.backend + "api/mapfilter/properties/" + guid);
  }

  /** Operators of the routes on a map, for the map filter. */
  getMapOperators(guid: string): Observable<{ id: number; name: string }[]> {
    return this.httpClient.get<{ id: number; name: string }[]>(environment.backend + "api/mapfilter/operators/" + guid);
  }

  getYears(guid: string): Observable<number[]> {
    return this.httpClient.get<number[]>(
      environment.backend + "api/mapfilter/years/" + guid
    );
  }

  getRoute(routeId: number): Observable<Route> {
    return this.httpClient.get<Route>(
      environment.backend + "api/routes/" + routeId
    );
  }
  assignRegionsToRoute(routeId: number) {
    return this.httpClient.patch(
      environment.backend + "api/routes/" + routeId + "/assignRegions",
      {}
    );
  }
  deleteRoute(routeId: number) {
    return this.httpClient.delete(
      environment.backend + "api/routes/" + routeId
    );
  }
  getRouteInstances(routeId: number, from?: string, to?: string) {
    let url = environment.backend + "api/routes/instances/" + routeId;
    if (!!from && !!to) {
      url += `?from=${from}&to=${to}`;
    }
    return this.httpClient.get<Route>(url);
  }
  getRouteInstancesForMap(mapGuid: string, routeId: number, from?: string, to?: string) {
    let url =
      environment.backend + "api/routes/instances/" + mapGuid + "/" + routeId;
    if (!!from && !!to) {
      url += `?from=${from}&to=${to}`;
    }
    return this.httpClient.get<Route>(url);
  }
  updateRouteInstance(instance: RouteInstance) {
    return this.httpClient.put(
      environment.backend + "api/routes/instances",
      instance
    );
  }

  deleteRouteInstance(routeInstanceId: number): Observable<any> {
    return this.httpClient.delete(
      environment.backend + "api/routes/instances/" + routeInstanceId,
      {}
    );
  }
  getAllRoutes(
    start?: number,
    count?: number,
    column?: string,
    order?: boolean,
    filter?: string,
    filters?: RouteListFilters
  ): Observable<RouteList> {
    let params = new HttpParams();
    for (const [key, value] of Object.entries(filters ?? {})) {
      if (value !== null && value !== undefined) {
        params = params.set(key, String(value));
      }
    }
    if (start !== undefined && count !== undefined) {
      params = params
        .set("start", start.toString())
        .set("count", count.toString());
    }
    if (column !== undefined) {
      params = params.set("sortColumn", column.toString());
      if (order !== undefined) {
        params = params.set("descending", order.toString());
      }
    }
    if (filter !== undefined) {
      params = params.set("filter", filter);
    }
    return this.httpClient.get<RouteList>(environment.backend + "api/routes", {
      params,
    });
  }

  getAllRouteInstances(
    start?: number,
    count?: number,
    column?: string,
    order?: boolean,
    filter?: string,
    filters?: RouteListFilters
  ): Observable<RouteInstanceListResponseDTO> {
    let params = new HttpParams();
    for (const [key, value] of Object.entries(filters ?? {})) {
      if (value !== null && value !== undefined) {
        params = params.set(key, String(value));
      }
    }
    if (start !== undefined && count !== undefined) {
      params = params
        .set("start", start.toString())
        .set("count", count.toString());
    }
    if (column !== undefined) {
      params = params.set("sortColumn", column.toString());
      if (order !== undefined) {
        params = params.set("descending", order.toString());
      }
    }
    if (filter !== undefined) {
      params = params.set("filter", filter);
    }
    return this.httpClient.get<RouteInstanceListResponseDTO>(environment.backend + "api/routes/instances/list", {
      params,
    });
  }

  getRoutes(
    filter: string,
    guid: string,
    language: string,
    includeLineColours: boolean,
    limitToSelectedAreas: boolean,
    identifier?: string
  ): Observable<MapDataDTO> {
    let url = "";

    url = environment.backend + "odata/" + guid;
    let params = new HttpParams();
    if (filter) {
      params = params.append("$filter", filter);
    }
    if (language) {
      params = params.append("language", language);
    }
    params = params.append("limitToSelectedArea", limitToSelectedAreas);
    params = params.append("includeLineColours", includeLineColours);
    if (identifier) {
      params = params.append("requestIdentifier", identifier);
    }
    return this.httpClient.get<MapDataDTO>(url, { params });
  }

  getSingleRoute(
    routeId: number,
    guid: string,
    language: string
  ): Observable<string> {
    const url = environment.backend + `odata/single/${routeId}/${guid}`;
    return this.httpClient.get<string>(url);
  }

  updateRoute(route: Route): Observable<any> {
    return this.httpClient.put(
      environment.backend + "api/routes/" + route.routeId,
      route
    );
  }

  postFiles(fileToUpload: FileList): Observable<any> {
    const formData: FormData = new FormData();
    for (let i = 0; i < fileToUpload.length; i++) {
      formData.append(
        i.toString(),
        fileToUpload.item(i)!,
        fileToUpload.item(i)!.name
      );
    }
    return this.httpClient.post(
      environment.backend + "api/routes/kmlfile",
      formData
    );
  }

  getGuidFromMapName(name: string): Observable<string> {
    return this.httpClient.get<string>(
      environment.backend + "api/user/link/" + name
    );
  }

  getGuidFromStationMapName(name: string): Observable<string> {
    return this.httpClient.get<string>(
      environment.backend + "api/user/station-link/" + name
    );
  }

  getExport(routeId: number) {
    return this.httpClient.get(
      environment.backend + "api/routes/" + routeId + "/export",
      { responseType: "blob" }
    );
  }
  getCompleteExport(map?: string, year?: number) {
    let params = new HttpParams();
    if (map != null) {
      params = params.append("map", map);
    }
    if (year != null) {
      params = params.append("year", year);
    }
    return this.httpClient.get(environment.backend + "api/routes/export", {
      params,
      responseType: "blob",
    });
  }

  getExportForSet(selectedRoutes: number[]) {
    let params = new HttpParams();
    params = params.append("routeIds", selectedRoutes.join(','));
    return this.httpClient.get(environment.backend + "api/routes/exportSet", {
      params,
      responseType: "blob",
    });
  }

  exportToTrainlog(routeIds: number[]) {
    return this.httpClient.post(
      environment.backend + "api/export/Trainlog",
      { routeIds: routeIds },
      { responseType: "blob" }
    );
  }

  exportInstancesToTrainlog(routeInstanceIds: number[]) {
    return this.httpClient.post(
      environment.backend + "api/export/Trainlog",
      { routeInstanceIds: routeInstanceIds },
      { responseType: "blob" }
    );
  }

  updateRouteTypeOrder(newOrder: number[]): Observable<any> {
    return this.httpClient.post<RouteType>(
      environment.backend + "api/routeTypes/order",
      newOrder
    );
  }
  updateMapOrder(newOrder: number[]) {
    return this.httpClient.post<Map>(
      environment.backend + "api/maps/order",
      newOrder
    );
  }

  importerGetLines(
    reference: string,
    network: string,
    type: string,
    dateTime: DateTime
  ): Observable<OSMDataLine[]> {
    let url = environment.backend + "api/importer/find?reference=" + reference;
    if (network) {
      url += "&network=" + network;
    }
    if (type) {
      url += "&routeType=" + type;
    }
    if (dateTime) {
      url += "&dateTime=" + dateTime.toUTC().toISO();
    }
    return this.httpClient.get<OSMDataLine[]>(url);
  }
  importerGetNetwork(
    network: string,
    dateTime: DateTime
  ): Observable<OSMDataLine[]> {
    let url = environment.backend + "api/importer/network?network=" + network;
    if (dateTime) {
      url += "&dateTime=" + dateTime.toUTC().toISO();
    }
    return this.httpClient.get<OSMDataLine[]>(url);
  }

  importerGetLine(
    id: any,
    from: number | null = null,
    to: number | null = null,
    dateTime: DateTime | null = null
  ) {
    let url = environment.backend + "api/importer/" + id;
    if (!!from && !!to) {
      url += "?from=" + from + "&to=" + to;
    }
    if (dateTime) {
      if (!!from && !!to) {
        url += "&dateTime=" + dateTime.toUTC().toISO();
      } else {
        url += "?dateTime=" + dateTime.toUTC().toISO();
      }
    }
    return this.httpClient.get<OSMDataLine>(url);
  }
  importerGetStops(
    id: any,
    dateTime: DateTime | null = null
  ): Observable<OSMLineStop[]> {
    let url = environment.backend + "api/importer/" + id + "/stops";
    if (dateTime) {
      url += "?dateTime=" + dateTime.toUTC().toISO();
    }
    return this.httpClient.get<OSMLineStop[]>(url);
  }

  importerAddRoute(data: OSMDataLine) {
    const url = environment.backend + "api/importer/addRoute";

    return this.httpClient.post<Route>(url, data);
  }

  administratorGetMaps(): Observable<AdminMap[]> {
    const url = environment.backend + "api/admin/maps";

    return this.httpClient.get<AdminMap[]>(url);
  }

  administratorGetUsers(): Observable<AdminUser[]> {
    const url = environment.backend + "api/admin/users";

    return this.httpClient.get<AdminUser[]>(url);
  }

  updateMultiple(model: MultipleEdit) {
    const url = environment.backend + "api/routes/editmultiple";

    return this.httpClient.put<MultipleEdit>(url, model);
  }
  getStatsForGraph(map: string, year?: number): Observable<any> {
    let url = environment.backend + "api/stats/time/" + map;
    if (year) {
      url += `?year=${year}`;
    }
    return this.httpClient.get(url);
  }

  getStats(map: string, year: number) {
    let url = environment.backend + "api/stats/" + map;
    if (year) {
      url += `?year=${year}`;
    }
    return this.httpClient.get(url);
  }

  getStatsReach(map: string, year: number) {
    let url = environment.backend + "api/stats/reach/" + map;
    if (year) {
      url += `?year=${year}`;
    }
    return this.httpClient.get(url);
  }

  getPunctualityStats(map: string, year?: number | null): Observable<PunctualityStats> {
    let url = environment.backend + "api/stats/punctuality/" + map;
    if (year) {
      url += `?year=${year}`;
    }
    return this.httpClient.get<PunctualityStats>(url);
  }

  getFeatures(): Observable<Features> {
    return this.httpClient.get<Features>(environment.backend + "api/features");
  }

  getAchievements(map: string): Observable<Achievements> {
    return this.httpClient.get<Achievements>(
      environment.backend + "api/stats/achievements/" + map
    );
  }

  getReplay(map: string, year?: number | null): Observable<Replay> {
    let url = environment.backend + "api/stats/replay/" + map;
    if (year) {
      url += `?year=${year}`;
    }
    return this.httpClient.get<Replay>(url);
  }

  /** Every station plus the user's visit dates, for the station replay. Not map-scoped. */
  getStationReplay(): Observable<StationReplay> {
    return this.httpClient.get<StationReplay>(
      environment.backend + "api/stats/station-replay"
    );
  }

  getMissingStations(regionId: number): Observable<MissingStation[]> {
    return this.httpClient.get<MissingStation[]>(
      environment.backend + "api/stats/region/" + regionId + "/missing-stations"
    );
  }

  getYearInReview(map: string, year?: number | null): Observable<YearInReview> {
    let url = environment.backend + "api/stats/year-in-review/" + map;
    if (year) {
      url += `?year=${year}`;
    }
    return this.httpClient.get<YearInReview>(url);
  }

  getAutocompleteForTags() {
    const url = environment.backend + "api/routes/instances/tags/autocomplete";

    return this.httpClient.get<string[]>(url);
  }

  /** A station map through its sharing link: the owner's visits, read-only, no login needed. */
  getSharedStationMap(name: string) {
    return this.httpClient.get<StationView>(environment.backend + "api/stationmaps/shared/" + encodeURIComponent(name));
  }

  getStationMap(guid: string) {
    const url = environment.backend + "api/stationmaps/map/" + guid;
    return this.httpClient.get<StationView>(url);
  }
  getStationsAdminMap(
    regions: number[] = []
  ): Observable<StationAdminProperties[]> {
    let url = environment.backend + "api/station/map/";
    if (regions.length > 0) {
      url += "?regions=" + regions.join(",");
    }
    return this.httpClient.get<StationAdminProperties[]>(url);
  }

  /**
   * Marks a station visited at the given level, or removes the visit when visited is false.
   * The web map sends no date: marking from a map says nothing about when, so the visit stays
   * undated and joins the backfill queue.
   */
  updateStation(
    id: number,
    visited: boolean,
    level: StationVisitLevel = StationVisitLevel.Stopped,
    date: string | null = null
  ): Observable<StationVisitState> {
    const url = environment.backend + "api/station/" + id;
    return this.httpClient.put<StationVisitState>(url, { visited, level, date });
  }

  /**
   * Sets both dates on an existing visit. Separate from updateStation because the two are different
   * acts: marking only ever adds information, while an edit has to be able to move a date later or
   * clear it. Sending a routeInstanceId makes the server take that trip's date, so the two cannot
   * disagree.
   */
  updateStationVisitDates(
    id: number,
    dates: StationVisitDates
  ): Observable<StationVisitState> {
    const url = environment.backend + "api/station/" + id + "/dates";
    return this.httpClient.put<StationVisitState>(url, dates);
  }

  /** Trips that might explain being at this station. Proposals only; nothing is recorded. */
  getStationVisitCandidates(id: number): Observable<TripCandidateGroup[]> {
    const url = environment.backend + "api/station/" + id + "/candidates";
    return this.httpClient.get<TripCandidateGroup[]>(url);
  }
  /**
   * The next station to date. A stationId asks for that station specifically - what undo needs,
   * since by then the queue has grown by one and the old position points somewhere else.
   */
  getBackfillItem(skip = 0, stationId: number | null = null): Observable<StationBackfillItem> {
    const url =
      environment.backend +
      "api/stationbackfill?skip=" +
      skip +
      (stationId === null ? "" : "&stationId=" + stationId);
    return this.httpClient.get<StationBackfillItem>(url);
  }

  /**
   * Asks whether the dating queue is ready to work, and starts getting it ready if not. A false
   * answer means the route index is being built; the page waits for the hub rather than firing
   * the first station request into a build it would sit through unexplained.
   */
  prepareBackfill(): Observable<BackfillReadiness> {
    const url = environment.backend + "api/stationbackfill/prepare";
    return this.httpClient.post<BackfillReadiness>(url, {});
  }

  /** Retires a station from the dating queue. Says nothing about whether it was visited. */
  skipBackfillStation(stationId: number): Observable<void> {
    const url = environment.backend + "api/stationbackfill/" + stationId + "/skip";
    return this.httpClient.post<void>(url, {});
  }

  /** Puts a set-aside station back in the dating queue — the undo for "can't remember". */
  unskipBackfillStation(stationId: number): Observable<void> {
    const url = environment.backend + "api/stationbackfill/" + stationId + "/skip";
    return this.httpClient.delete<void>(url);
  }

  getBackfillRouteGeometry(routeId: number): Observable<RouteGeometry> {
    const url = environment.backend + "api/stationbackfill/route/" + routeId;
    return this.httpClient.get<RouteGeometry>(url);
  }

  /**
   * Stations an imported OSM relation calls at that are not marked visited. Sent the stops the
   * import already parsed, so it costs no extra OSM request — and it is called once, at import.
   */
  getSuggestionsFromStops(
    stops: OSMStop[],
    routeId?: number
  ): Observable<StationSuggestionsForRoute> {
    let url = environment.backend + "api/stationsuggestions/from-stops";
    if (routeId !== undefined) {
      url += "?routeId=" + routeId;
    }
    return this.httpClient.post<StationSuggestionsForRoute>(url, stops);
  }

  /**
   * Marks one suggested station, dated from the trip that suggested it. A null trip means the
   * import had no trip yet (OSM), so the visit is recorded undated rather than claiming a date.
   */
  markSuggestedStation(
    stationId: number,
    routeInstanceId: number | null,
    level: StationVisitLevel
  ): Observable<void> {
    const url = environment.backend + "api/stationsuggestions/mark";
    return this.httpClient.post<void>(url, { stationId, routeInstanceId, level });
  }

  /** Stops a station being suggested again, without claiming it was or was not visited. */
  dismissStationSuggestion(stationId: number): Observable<void> {
    const url = environment.backend + "api/stationsuggestions/" + stationId + "/dismiss";
    return this.httpClient.post<void>(url, {});
  }

  updateStationAdmin(id: any, special: any, hidden: boolean) {
    const url = environment.backend + "api/station/admin/" + id;
    return this.httpClient.put(url, { special, hidden });
  }
  deleteStationAdmin(id: number) {
    const url = environment.backend + "api/station/admin/" + id;
    return this.httpClient.delete(url);
  }
  updateStationsInRegion(regionId: number) {
    const url = environment.backend + "api/StationImporter/region/" + regionId;
    return this.httpClient.post(url, {});
  }

  importStation(osmId: string) {
    const url = environment.backend + "api/StationImporter/" + osmId;
    return this.httpClient.post(url, {});
  }

  listStationMaps() {
    const url = environment.backend + "api/stationmaps";
    return this.httpClient.get<StationMap[]>(url);
  }

  updateStationMapOrder(newOrder: number[]) {
    return this.httpClient.post<void>(
      environment.backend + "api/stationmaps/order",
      newOrder
    );
  }

  addStationMap(stationMap: StationMap): Observable<StationMap> {
    return this.httpClient.post<StationMap>(
      environment.backend + "api/stationmaps",
      stationMap
    );
  }
  updateStationMap(stationMap: StationMap) {
    return this.httpClient.put<StationMap>(
      environment.backend + "api/stationmaps",
      stationMap
    );
  }

  deleteStationMap(stationMapId: number) {
    return this.httpClient.delete(
      environment.backend + "api/stationmaps/" + stationMapId
    );
  }
  getTripReport(selectedMap: string, selectedYear: number | null, english: boolean) {
    let params = new HttpParams().append("guid", selectedMap).append("english", english);
    if (selectedYear) {
      params = params.append("year", selectedYear);
    }
    return this.httpClient.get(environment.backend + "api/tripreport", { params, responseType: "blob" });
  }

  getOperatorsGroupedByRegion(): Observable<RegionOperators[]> {
    return this.httpClient.get<RegionOperators[]>(
      environment.backend + "api/operators/groupedByRegion"
    );
  }

  getRegionStats(): Observable<RegionStat[]> {
    return this.httpClient.get<RegionStat[]>(
      environment.backend + "api/stats/region"
    )
  }

  // User Profile methods
  getUserProfile(): Observable<UserProfile> {
    return this.httpClient.get<UserProfile>(
      environment.backend + "api/user/profile"
    );
  }

  updateUserProfile(profile: UpdateProfile): Observable<any> {
    return this.httpClient.put(
      environment.backend + "api/user/profile",
      profile
    );
  }

  updateTagMappings(mappings: TraewellingTagMapping[]): Observable<any> {
    return this.httpClient.put(
      environment.backend + "api/user/tag-mappings",
      mappings
    );
  }

  updateOperatorMappings(mappings: TrainlogOperatorMapping[]): Observable<any> {
    return this.httpClient.put(
      environment.backend + "api/user/operator-mappings",
      mappings
    );
  }

  getDistinctOperators(): Observable<string[]> {
    return this.httpClient.get<string[]>(
      environment.backend + "api/routes/operators/autocomplete"
    );
  }

  changePassword(changePassword: ChangePassword): Observable<any> {
    return this.httpClient.post(
      environment.backend + "api/user/change-password",
      changePassword
    );
  }

  // MCP access tokens (profile page)
  getMcpTokens(): Observable<McpToken[]> {
    return this.httpClient.get<McpToken[]>(
      environment.backend + "api/mcptokens"
    );
  }

  /** The response carries the token itself; the server never sends it again. */
  createMcpToken(token: CreateMcpToken): Observable<CreatedMcpToken> {
    return this.httpClient.post<CreatedMcpToken>(
      environment.backend + "api/mcptokens",
      token
    );
  }

  revokeMcpToken(id: number): Observable<void> {
    return this.httpClient.delete<void>(
      environment.backend + "api/mcptokens/" + id
    );
  }

  /** What assistants prepared, saved and undid through the MCP server, newest first. */
  getMcpChanges(): Observable<McpChange[]> {
    return this.httpClient.get<McpChange[]>(
      environment.backend + "api/mcptokens/changes"
    );
  }

  // Träwelling API methods
  getTrawellingConnectUrl(liveSync: boolean = false): Observable<TrawellingConnectResponse> {
    let params = new HttpParams();
    if (liveSync) {
      params = params.set('liveSync', 'true');
    }
    return this.httpClient.get<TrawellingConnectResponse>(
      environment.backend + "api/traewelling/connect",
      // The response sets the cookie that ties the OAuth callback to this browser.
      { params, withCredentials: true }
    );
  }

  getTrawellingStatus(): Observable<TrawellingConnectionStatus> {
    return this.httpClient.get<TrawellingConnectionStatus>(
      environment.backend + "api/traewelling/status"
    );
  }

  getTrawellingUnimported(page: number = 1): Observable<TrawellingTripsResponse> {
    const params = new HttpParams().set('page', page.toString());
    return this.httpClient.get<TrawellingTripsResponse>(
      environment.backend + "api/traewelling/unimported",
      { params }
    );
  }

  ignoreTrawellingStatus(statusId: string): Observable<TrawellingIgnoreResponse> {
    return this.httpClient.post<TrawellingIgnoreResponse>(
      environment.backend + "api/traewelling/ignore",
      { statusId }
    );
  }

  disconnectTraewelling(): Observable<any> {
    return this.httpClient.delete(
      environment.backend + "api/traewelling/disconnect"
    );
  }

  getTrawellingStats(): Observable<TrawellingStats> {
    return this.httpClient.get<TrawellingStats>(
      environment.backend + "api/traewelling/stats"
    );
  }

  linkToRouteInstance(request: LinkToRouteInstanceRequest): Observable<LinkToRouteInstanceResponse> {
    return this.httpClient.post<LinkToRouteInstanceResponse>(
      environment.backend + "api/traewelling/link",
      request
    );
  }

  backfillScheduledTimes(): Observable<{ found: number; updated: number; failed: number }> {
    return this.httpClient.post<{ found: number; updated: number; failed: number }>(
      environment.backend + "api/traewelling/backfill-scheduled",
      {}
    );
  }

  getStationMergeCountries(): Observable<StationMergeRegion[]> {
    return this.httpClient.get<StationMergeRegion[]>(
      environment.backend + "api/stationMerge/regions"
    );
  }

  getStationMergePairs(regionId: number, page = 0, pageSize = 10): Observable<StationMergePairsResponse> {
    const params = new HttpParams()
      .set("page", page.toString())
      .set("pageSize", pageSize.toString());
    return this.httpClient.get<StationMergePairsResponse>(
      environment.backend + "api/stationMerge/pairs/" + regionId,
      { params }
    );
  }

  mergeStations(keepStationId: number, deleteStationId: number): Observable<any> {
    return this.httpClient.post(
      environment.backend + "api/stationMerge/merge",
      { keepStationId, deleteStationId }
    );
  }

  skipStationPair(station1Id: number, station2Id: number): Observable<any> {
    return this.httpClient.post(
      environment.backend + "api/stationMerge/skip",
      { station1Id, station2Id }
    );
  }
}
