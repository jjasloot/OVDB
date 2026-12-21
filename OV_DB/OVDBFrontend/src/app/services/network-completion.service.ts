import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from 'src/environments/environment';
import {
  EdgeWays,
  MissingRun,
  NetworkCompletion,
  NetworkGap,
  NetworkGeometry,
  NetworkMode,
  NetworkOverrideKind,
  NetworkStatusRow,
  NetworkWayOverride,
  RegionNetworks,
} from '../models/network-completion.model';

/** Region rail network completion: see docs/region-network-completion.md. */
@Injectable({ providedIn: 'root' })
export class NetworkCompletionService {
  private httpClient = inject(HttpClient);
  private base = environment.backend + 'api/networks/';

  regions(): Observable<RegionNetworks[]> {
    return this.httpClient.get<RegionNetworks[]>(this.base + 'regions');
  }

  /** User-independent; the browser revalidates it by ETag, so repeat loads are cheap. */
  geometry(regionId: number, mode: NetworkMode): Observable<NetworkGeometry> {
    return this.httpClient.get<NetworkGeometry>(this.network(regionId, mode) + '/geometry');
  }

  completion(regionId: number, mode: NetworkMode, from?: Date | null, to?: Date | null): Observable<NetworkCompletion> {
    return this.httpClient.get<NetworkCompletion>(this.network(regionId, mode) + '/completion', { params: this.range(from, to) });
  }

  missing(regionId: number, mode: NetworkMode, from?: Date | null, to?: Date | null): Observable<MissingRun[]> {
    return this.httpClient.get<MissingRun[]>(this.network(regionId, mode) + '/missing', { params: this.range(from, to) });
  }

  /** Admin: short stretches of non-passenger track between passenger lines, to be reviewed. */
  gaps(regionId: number, mode: NetworkMode): Observable<NetworkGap[]> {
    return this.httpClient.get<NetworkGap[]>(this.network(regionId, mode) + '/gaps');
  }

  status(regionId: number): Observable<NetworkStatusRow[]> {
    return this.httpClient.get<NetworkStatusRow[]>(this.base + 'region/' + regionId + '/status');
  }

  assemble(regionId: number, refresh = false): Observable<void> {
    return this.httpClient.post<void>(this.base + 'region/' + regionId + '/assemble', {}, { params: { refresh } });
  }

  rematch(regionId: number): Observable<void> {
    return this.httpClient.post<void>(this.base + 'region/' + regionId + '/rematch', {});
  }

  /** The OSM way ids an edge was built from — overrides are keyed by these — and the assembled region it belongs to. */
  edgeWays(edgeId: number): Observable<EdgeWays> {
    return this.httpClient.get<EdgeWays>(this.base + 'edges/' + edgeId + '/ways');
  }

  overrides(regionId: number): Observable<NetworkWayOverride[]> {
    return this.httpClient.get<NetworkWayOverride[]>(this.base + 'region/' + regionId + '/overrides');
  }

  /** Upserts the override for each way and queues a reassembly from the cached fetch. */
  addOverrides(regionId: number, osmWayIds: number[], kind: NetworkOverrideKind): Observable<NetworkWayOverride[]> {
    return this.httpClient.post<NetworkWayOverride[]>(this.base + 'region/' + regionId + '/overrides', { osmWayIds, kind });
  }

  /** Removes the overrides of several ways (one curated stretch) with a single reassembly. */
  removeOverrides(regionId: number, osmWayIds: number[]): Observable<void> {
    return this.httpClient.post<void>(this.base + 'region/' + regionId + '/overrides/remove', { osmWayIds });
  }

  private network(regionId: number, mode: NetworkMode): string {
    return `${this.base}region/${regionId}/${mode}`;
  }

  /**
   * Trip dates are calendar days, so the range is sent as days (yyyy-MM-dd, both inclusive).
   * toISOString() would shift a Dutch midnight to the previous day in UTC and drop that day's trips.
   */
  private range(from?: Date | null, to?: Date | null): HttpParams {
    let params = new HttpParams();
    if (from) params = params.set('from', this.day(from));
    if (to) params = params.set('to', this.day(to));
    return params;
  }

  private day(date: Date): string {
    const pad = (n: number) => String(n).padStart(2, '0');
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
  }
}
