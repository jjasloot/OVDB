import { GeoJsonObject } from 'geojson';

/** Mirrors OVDB_database.Models.NetworkMode. */
export enum NetworkMode {
  Rail = 0,
  UrbanRail = 1,
}

/** Mirrors OVDB_database.Models.NetworkStatus. */
export enum NetworkStatus {
  Queued = 0,
  Assembling = 1,
  Ready = 2,
  Failed = 3,
}

export interface NetworkStatusRow {
  id: number;
  mode: NetworkMode;
  status: NetworkStatus;
  assembledAt: string | null;
  osmDataTimestamp: string | null;
  edgeCount: number;
  version: number;
  totalKm: number;
  bonusKm: number;
  classifiedByRelations: boolean;
  error: string | null;
}

export interface RegionNetworkSummary {
  mode: NetworkMode;
  version: string;
  totalKm: number;
  bonusKm: number;
  edgeCount: number;
  assembledAt: string | null;
  classifiedByRelations: boolean;
}

export interface RegionNetworks {
  regionId: number;
  name: string;
  nameNL: string;
  parentRegionId: number | null;
  /** The assembled regions this network comes from: itself, the one around it, or those inside it. */
  assembledIn: number[];
  /** Fewer than partsTotal: only some of a country's parts have been assembled, and the totals cover just those. */
  partsDone: number;
  partsTotal: number;
  networks: RegionNetworkSummary[];
}

export interface NetworkGeometryEdge {
  id: number;
  name: string | null;
  fromStation: string | null;
  toStation: string | null;
  lengthKm: number;
  isPassenger: boolean;
  geometry: GeoJsonObject;
}

export interface NetworkGeometry {
  version: string;
  totalKm: number;
  bonusKm: number;
  edges: NetworkGeometryEdge[];
}

export interface CoveredEdge {
  id: number;
  /** [start, end] fractions of the simplified geometry's length. */
  intervals: [number, number][];
}

export interface NetworkCompletion {
  /** The network version the coverage was read against; must equal the geometry's. */
  version: string;
  percent: number;
  coveredKm: number;
  totalKm: number;
  bonusKm: number;
  edges: CoveredEdge[];
}

/** Mirrors OVDB_database.Models.NetworkOverrideKind. */
export enum NetworkOverrideKind {
  Excluded = 0,
  ForceRail = 1,
  ForceUrbanRail = 2,
  CountAsPassenger = 3,
}

export interface EdgeWays {
  regionId: number;
  osmWayIds: number[];
}

export interface NetworkWayOverride {
  id: number;
  /** The assembled region it was made in. */
  regionId: number;
  osmWayId: number;
  kind: NetworkOverrideKind;
  createdAt: string;
}

/** The overrides one curation action created: same kind, same timestamp. Undone as a unit. */
export interface NetworkOverrideGroup {
  regionId: number;
  kind: NetworkOverrideKind;
  createdAt: string;
  osmWayIds: number[];
}

export interface MissingRun {
  name: string;
  fromStation: string | null;
  toStation: string | null;
  missingKm: number;
  edgeIds: number[];
}

export interface NetworkGap {
  lengthKm: number;
  edgeIds: number[];
}
