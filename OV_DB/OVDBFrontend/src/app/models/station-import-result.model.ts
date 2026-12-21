/** How a region station import ended; comes with its last progress update. */
export interface StationImportResult {
  success: boolean;
  added: number;
  existing: number;
  /** How recent the OpenStreetMap data was, if the server said so. */
  dataTimestamp: string | null;
}
