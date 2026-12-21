import { injectLocateControl } from "src/app/utils/locate-control";
import { firstValueFrom } from 'rxjs';
import {
  ChangeDetectorRef,
  Component,
  OnInit,
  inject,
  input,
  signal,
  ChangeDetectionStrategy
} from "@angular/core";
import { ActivatedRoute } from "@angular/router";
import { MatCheckboxChange, MatCheckbox } from "@angular/material/checkbox";
import { LatLngBounds, LatLng, divIcon, circleMarker, Layer } from "leaflet";
import { Region } from "src/app/models/region.model";
import { StationAdminProperties } from "src/app/models/stationAdminProperties.model";
import { ApiService } from "src/app/services/api.service";
import { RegionsService } from "src/app/services/regions.service";
import { TranslationService } from "src/app/services/translation.service";
import { LeafletModule } from "@bluehalo/ngx-leaflet";
import { HttpErrorResponse } from "@angular/common/http";
import { DatePipe, KeyValuePipe, NgClass } from "@angular/common";
import { MatProgressSpinner } from "@angular/material/progress-spinner";
import { MatExpansionPanel, MatExpansionPanelHeader } from "@angular/material/expansion";
import { MatButton, MatIconButton } from "@angular/material/button";
import { TooltipComponent, MatTooltip } from "@angular/material/tooltip";
import { MatFormField, MatLabel } from "@angular/material/form-field";
import { MatInput } from "@angular/material/input";
import { FormsModule } from "@angular/forms";
import { MatIcon } from "@angular/material/icon";
import { MatSelect } from "@angular/material/select";
import { MatOption } from "@angular/material/core";
import { StationImportResult } from "src/app/models/station-import-result.model";
import { SignalRService } from "src/app/services/signal-r.service";
import { MapTileLayersService } from "src/app/services/map-tile-layers.service";
import { MatChip } from "@angular/material/chips";
import { MatSnackBar } from "@angular/material/snack-bar";
import { TranslateModule, TranslateService } from "@ngx-translate/core";
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { createMarkerClusterGroup } from "src/app/leaflet-markercluster-loader";
@Component({
  selector: "app-admin-stations-map",
  templateUrl: "./admin-stations-map.component.html",
  styleUrls: ["./admin-stations-map.component.scss"],
  changeDetection: ChangeDetectionStrategy.Eager,
  imports: [
    LeafletModule,
    NgClass,
    MatProgressSpinner,
    MatExpansionPanel,
    MatExpansionPanelHeader,
    MatButton,
    MatCheckbox,
    TooltipComponent,
    MatTooltip,
    MatFormField,
    MatLabel,
    MatInput,
    FormsModule,
    MatIconButton,
    MatIcon,
    MatSelect,
    MatOption,
    MatChip,
    KeyValuePipe,
    DatePipe,
    TranslateModule,
  ]
})
export class AdminStationsMapComponent implements OnInit {
  /** "My location" button; bound to (leafletMapReady). */
  locate = injectLocateControl();
  private apiService = inject(ApiService);
  private cd = inject(ChangeDetectorRef);
  private route = inject(ActivatedRoute);
  private snackBar = inject(MatSnackBar);
  private translateService = inject(TranslateService);

  regionsService = inject(RegionsService);
  translationService = inject(TranslationService);
  signalRService = inject(SignalRService);
  private mapTileLayersService = inject(MapTileLayersService);
  baseLayers = this.mapTileLayersService.createBaseLayers();
  readonly guid = input<string>();
  options = {
    layers: [this.mapTileLayersService.defaultLayer(this.baseLayers)],
    zoom: 5,
  };
  private _bounds!: LatLngBounds;
  total!: number;
  visited!: number;
  regions: Region[] = [];
  selectedRegions: number[] = [];
  selectedStation = signal<StationAdminProperties | null>(null);
  allRegions = signal<Region[]>([]);
  selectedRegionId?: number;
  selectedNewStationId?: string;
  get bounds(): LatLngBounds {
    return this._bounds;
  }
  set bounds(value: LatLngBounds) {
    if (!!value && value.isValid()) {
      this._bounds = value;
    } else {
      this.bounds = new LatLngBounds(
        new LatLng(50.656245, 2.92136),
        new LatLng(53.604563, 7.428211)
      );
    }
  }
  leafletLayersControl = {
    baseLayers: this.baseLayers,
    overlays: {},
  };
  layers: Layer[] = [];

  loading = true;

  progressUpdates: Record<number, number> = {};
  importResults: Record<number, StationImportResult | undefined> = {};


  constructor() {
    this.signalRService.stationUpdates$.pipe(takeUntilDestroyed()).subscribe(update => {
      this.progressUpdates[update.regionId] = update.percentage;
      this.importResults[update.regionId] = update.result;
      if (update.percentage >= 100) {
        this.getData();
      }
    });
  }
  get percentage() {
    if (this.total === 0) {
      return "?";
    }
    return Math.round((this.visited / this.total) * 1000) / 10;
  }
  ngOnInit(): void {
    const lat = parseFloat(this.route.snapshot.queryParamMap.get('lat') ?? '');
    const lon = parseFloat(this.route.snapshot.queryParamMap.get('lon') ?? '');
    if (isFinite(lat) && isFinite(lon)) {
      // Set initial bounds to a ~1 km box around the requested location so the
      // map opens centred there rather than fitting all markers.
      this.bounds = new LatLngBounds(
        new LatLng(lat - 0.005, lon - 0.010),
        new LatLng(lat + 0.005, lon + 0.010)
      );
      this.getData(false);
    } else {
      this.getData(true);
    }
    this.getRegions();
  }

  getRegions() {
    this.regionsService.getRegions().subscribe({
      next: (regions) => {
        this.regions = regions;
        this.setAllRegions();
      },
      error: (error) => {
        console.error(error);
      },
    });
  }

  getNameById(regionId: number) {
    const region = this.regions.find(r => r.id == regionId);
    return region ? this.name(region) : '';
  }

  async getData(updateBounds = false) {
    this.loading = true;

    const text = await firstValueFrom(this.apiService
      .getStationsAdminMap(this.selectedRegions));
    const parent = this;
    const markers = await createMarkerClusterGroup({
      iconCreateFunction: (cluster) => {
        return divIcon({
          html: "<b>" + cluster.getChildCount() + "</b>",
          className: cluster
            .getAllChildMarkers()
            .every((r) => r.feature!.properties.visited)
            ? "green"
            : cluster
              .getAllChildMarkers()
              .every((r) => !r.feature!.properties.visited)
              ? "red"
              : "orange",
        });
      },
      disableClusteringAtZoom: 10,
      maxClusterRadius: 40,
    });
    text.forEach((station) => {
      const marker = circleMarker(
        new LatLng(station.lattitude, station.longitude),
        {
          radius: 6,
          fillColor: station.hidden
            ? "#FF0000"
            : station.special
              ? "#0000FF"
              : "#00FF00",
          color: "#000",
          weight: 1,
          opacity: 1,
          fillOpacity: 0.65,
        }
      );
      marker.feature = {
        properties: station,
        type: "Feature",
        geometry: null!,
      };
      markers.addLayer(marker);
    });
    markers.addEventListener("click", async (f) => {
      this.selectedStation.set(f.propagatedFrom.feature.properties as StationAdminProperties);
      this.cd.detectChanges();
    });

    this.layers = [markers];
    if (updateBounds) {
      this.bounds = markers.getBounds();
    }
    this.loading = false;
    this.cd.detectChanges();
  }

  isRegionChecked(id: number) {
    return this.selectedRegions.includes(id);
  }

  setRegion(id: number, event: MatCheckboxChange, subRegions?: Region[]) {
    if (event.checked && !this.selectedRegions.includes(id)) {
      this.selectedRegions.push(id);
      this.selectedRegions = this.selectedRegions.filter(
        (i) => !subRegions?.map((r) => r.id).includes(i)
      );
    }
    if (!event.checked && this.selectedRegions.includes(id)) {
      this.selectedRegions = this.selectedRegions.filter((i) => i !== id);
      this.selectedRegions = this.selectedRegions.filter(
        (i) => !subRegions?.map((r) => r.id).includes(i)
      );
    }
  }

  anyChecked(regions: Region[]) {
    return regions.some((r) => this.selectedRegions.includes(r.id));
  }

  name(item: Region) {
    return this.translationService.getNameForItem(item);
  }

  deleteStation() {
    this.apiService
      .deleteStationAdmin(this.selectedStation()!.id)
      .subscribe(() => {
        this.getData();
        this.selectedStation.set(null);
      });
  }

  setAllRegions() {
    const list = [...this.regions];
    this.regions.forEach((region) => {
      list.push(...region.subRegions);
    });
    this.allRegions.set(list);
  }

  updateRegion() {
    if (!this.selectedRegionId) return;
    this.apiService
      .updateStationsInRegion(this.selectedRegionId)
      .subscribe(() => {
        this.getData();
      });
  }
  loadNewStation() {
    // The API route constrains the id to a long, so a pasted id with stray
    // whitespace would 404 instead of importing.
    const osmId = this.selectedNewStationId?.trim();
    if (!osmId) return;
    this.apiService.importStation(osmId).subscribe({
      next: () => {
        this.getData();
        this.selectedNewStationId = undefined;
      },
      error: (error: HttpErrorResponse) => {
        const key = error.status === 404 ? "STATIONIMPORT.NOT_FOUND" : "STATIONIMPORT.FAILED";
        this.snackBar.open(this.translateService.instant(key), undefined, { duration: 5000 });
      },
    });
  }

  updateStation(hidden = false, special = false) {
    if (!this.selectedStation()) {
      return;
    }
    this.apiService.updateStationAdmin(this.selectedStation()!.id, special, hidden).subscribe(() => {
      this.getData();
      const station = this.selectedStation()!;
      station.hidden = hidden;
      station.special = special;
      this.selectedStation.set(station);
    });
  }
}
