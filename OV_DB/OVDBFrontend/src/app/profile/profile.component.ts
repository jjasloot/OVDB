import { Component, DestroyRef, OnDestroy, OnInit, computed, inject, signal, ChangeDetectionStrategy } from '@angular/core';
import { UntypedFormBuilder, UntypedFormGroup, Validators, FormsModule, ReactiveFormsModule } from '@angular/forms';
import { ApiService } from '../services/api.service';
import { UserProfile, UpdateProfile, ChangePassword, TraewellingTagMapping, TrainlogOperatorMapping } from '../models/user-profile.model';
import { TrawellingConnectionStatus } from '../models/traewelling.model';
import { MatSnackBar } from '@angular/material/snack-bar';
import { MatDialog } from '@angular/material/dialog';
import { AreYouSureDialogComponent } from '../are-you-sure-dialog/are-you-sure-dialog.component';
import { TranslateModule, TranslateService } from '@ngx-translate/core';
import { TranslationService } from '../services/translation.service';
import { UserPreferenceService } from '../services/user-preference.service';
import { MatFormField, MatLabel, MatError } from '@angular/material/form-field';
import { MatInput } from '@angular/material/input';
import { MatButton } from '@angular/material/button';
import { MatSelect, MatOption } from '@angular/material/select';
import { MatCard, MatCardContent, MatCardHeader, MatCardTitle } from '@angular/material/card';
import { MatProgressSpinner } from '@angular/material/progress-spinner';
import { MatIcon } from '@angular/material/icon';
import { MatList, MatListItem, MatListItemTitle, MatListItemLine } from '@angular/material/list';
import { MatDivider } from '@angular/material/divider';
import { Router } from '@angular/router';
import { AuthenticationService } from '../services/authentication.service';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { TagMappingComponent } from './components/tag-mapping/tag-mapping.component';
import { OperatorMappingComponent } from './components/operator-mapping/operator-mapping.component';
import { McpTokensComponent } from './components/mcp-tokens/mcp-tokens.component';
import { TrawellingService } from '../traewelling/services/traewelling.service';

@Component({
  selector: 'app-profile',
  templateUrl: './profile.component.html',
  styleUrls: ['./profile.component.scss'],
  changeDetection: ChangeDetectionStrategy.Eager,
  imports: [
    FormsModule,
    ReactiveFormsModule,
    MatFormField,
    MatLabel,
    MatError,
    MatInput,
    MatButton,
    MatSelect,
    MatOption,
    MatCard,
    MatCardContent,
    MatCardHeader,
    MatCardTitle,
    MatProgressSpinner,
    MatIcon,
    MatList,
    MatListItem,
    MatListItemTitle,
    MatListItemLine,
    MatDivider,
    TranslateModule,
    TagMappingComponent,
    OperatorMappingComponent,
    McpTokensComponent
  ]
})
export class ProfileComponent implements OnInit, OnDestroy {
  private formBuilder = inject(UntypedFormBuilder);
  private apiService = inject(ApiService);
  private snackBar = inject(MatSnackBar);
  private dialog = inject(MatDialog);
  private translateService = inject(TranslateService);
  private translationService = inject(TranslationService);
  private userPreferenceService = inject(UserPreferenceService);
  private router = inject(Router);
  private authService = inject(AuthenticationService);
  private destroyRef = inject(DestroyRef);
  private trawellingService = inject(TrawellingService);

  profileForm: UntypedFormGroup;
  passwordForm: UntypedFormGroup;
  userProfile: UserProfile | null = null;
  trawellingStatus: TrawellingConnectionStatus | null = null;
  loading = false;
  savingProfile = false;
  changingPassword = false;
  trawellingLoading = false;
  trawellingStatusError = false;
  trawellingConnecting = false;
  trawellingDisconnecting = false;
  backfillingScheduled = false;
  backfillResult: { updated: number; found: number; failed: number } | null = null;
  sessions: any[] = [];
  sessionsLoading = false;
  revokingSessionId: number | null = null;
  private pollingIntervalId: number | null = null;
  private oauthMessageListener: ((event: MessageEvent) => void) | null = null;

  // Tag mappings
  tagMappings = signal<TraewellingTagMapping[]>([]);
  availableOvdbTags = signal<string[]>([]);

  // Operator mappings
  operatorMappings = signal<TrainlogOperatorMapping[]>([]);
  availableOperators = signal<string[]>([]);

  languages = [
    { value: 'en', label: 'English' },
    { value: 'nl', label: 'Nederlands' }
  ];

  enableTrainlogExport = computed(() => this.userPreferenceService.enableTrainlogExport());

  constructor() {
    this.profileForm = this.formBuilder.group({
      preferredLanguage: ['', Validators.required],
      telegramUserId: [null],
      trainlogMaterialKey: [''],
      trainlogRegistrationKey: [''],
      trainlogSeatKey: ['']
    });

    this.passwordForm = this.formBuilder.group({
      currentPassword: ['', Validators.required],
      newPassword: ['', [Validators.required, Validators.minLength(10)]],
      confirmPassword: ['', Validators.required]
    }, {
      validators: this.passwordMatchValidator
    });
  }

  ngOnInit(): void {
    this.loadProfile();
    this.loadTrawellingStatus();
    this.loadSessions();
    this.loadAvailableOvdbTags();
    this.loadDistinctOperators();
  }

  passwordMatchValidator(group: UntypedFormGroup) {
    const newPassword = group.get('newPassword')?.value;
    const confirmPassword = group.get('confirmPassword')?.value;
    const mismatch = newPassword !== confirmPassword;
    // Also on the control itself: mat-error only shows for an invalid control, not an invalid group.
    const confirm = group.get('confirmPassword');
    if (mismatch && confirm && !confirm.hasError('required')) {
      confirm.setErrors({ ...(confirm.errors ?? {}), passwordMismatch: true });
    } else if (!mismatch && confirm?.hasError('passwordMismatch')) {
      const rest = { ...confirm.errors };
      delete rest['passwordMismatch'];
      confirm.setErrors(Object.keys(rest).length ? rest : null);
    }
    return mismatch ? { passwordMismatch: true } : null;
  }

  loadProfile(): void {
    this.loading = true;
    this.apiService.getUserProfile().subscribe({
      next: (profile) => {
        this.userProfile = profile;
        this.profileForm.patchValue({
          // Older accounts never chose one; without a fallback the required select blocks every save.
          preferredLanguage: profile.preferredLanguage || this.translationService.language,
          telegramUserId: profile.telegramUserId || null,
          trainlogMaterialKey: profile.trainlogMaterialKey || '',
          trainlogRegistrationKey: profile.trainlogRegistrationKey || '',
          trainlogSeatKey: profile.trainlogSeatKey || ''
        });
        // Load tag mappings
        this.tagMappings.set(profile.traewellingTagMappings || []);
        // Load operator mappings
        this.operatorMappings.set(profile.trainlogOperatorMappings || []);
        this.loading = false;
      },
      error: (error) => {
        console.error('Error loading profile:', error);
        this.showMessage('PROFILE.ERROR_LOADING');
        this.loading = false;
      }
    });
  }

  saveProfile(): void {
    if (this.profileForm.valid) {
      this.savingProfile = true;
      const updateProfile: UpdateProfile = {
        preferredLanguage: this.profileForm.value.preferredLanguage,
        telegramUserId: this.profileForm.value.telegramUserId,
        trainlogMaterialKey: this.profileForm.value.trainlogMaterialKey,
        trainlogRegistrationKey: this.profileForm.value.trainlogRegistrationKey,
        trainlogSeatKey: this.profileForm.value.trainlogSeatKey,
        traewellingTagMappings: this.tagMappings(),
        trainlogOperatorMappings: this.operatorMappings()
      };

      this.apiService.updateUserProfile(updateProfile).subscribe({
        next: () => {
          this.showMessage('PROFILE.SAVED_SUCCESSFULLY');
          this.savingProfile = false;

          // Clear the traewelling service tag mappings cache
          this.trawellingService.clearTagMappingsCache();

          // Update language if changed
          if (updateProfile.preferredLanguage !== this.translationService.language) {
            this.translationService.language = updateProfile.preferredLanguage as 'nl' | 'en';
          }
        },
        error: (error) => {
          console.error('Error saving profile:', error);
          this.showMessage('PROFILE.ERROR_SAVING');
          this.savingProfile = false;
        }
      });
    }
  }

  changePassword(): void {
    if (this.passwordForm.valid) {
      this.changingPassword = true;
      const changePassword: ChangePassword = {
        currentPassword: this.passwordForm.value.currentPassword,
        newPassword: this.passwordForm.value.newPassword
      };

      this.apiService.changePassword(changePassword).subscribe({
        next: () => {
          // The backend revokes every refresh token, this session's too: without signing out now
          // the session would just die silently once the access token runs out.
          this.changingPassword = false;
          this.authService.logOut('/login');
          this.showMessage('PROFILE.PASSWORD_CHANGED_RELOGIN');
        },
        error: (error) => {
          console.error('Error changing password:', error);
          const errorMessage = error.error?.message || error.error || 'PROFILE.ERROR_CHANGING_PASSWORD';
          this.showMessage(errorMessage);
          this.changingPassword = false;
        }
      });
    }
  }

  private showMessage(messageKey: string): void {
    this.translateService.get(messageKey)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe(message => {
        this.snackBar.open(message, '', { duration: 3000 });
      });
  }

  loadTrawellingStatus(): void {
    this.trawellingLoading = true;
    this.trawellingStatusError = false;
    this.apiService.getTrawellingStatus().subscribe({
      next: (status) => {
        this.trawellingStatus = status;
        this.trawellingLoading = false;
      },
      error: (error) => {
        console.error('Error loading Träwelling status:', error);
        this.trawellingStatusError = true;
        this.trawellingLoading = false;
      }
    });
  }

  get liveSyncBroken(): boolean {
    const health = this.trawellingStatus?.liveSyncHealth;
    return !!this.trawellingStatus?.liveSyncEnabled && (health === 'DisabledUpstream' || health === 'Missing');
  }

  get liveSyncActive(): boolean {
    return !!this.trawellingStatus?.liveSyncEnabled && !this.liveSyncBroken;
  }

  connectTraewelling(liveSync = false): void {
    this.trawellingConnecting = true;
    this.apiService.getTrawellingConnectUrl(liveSync).subscribe({
      next: (response) => {
        // Open the authorization URL in a new window
        const authWindow = window.open(response.authorizationUrl, '_blank', 'width=600,height=700');
        if (!authWindow) {
          // Blocked popup: nothing would ever close, so the buttons would stay disabled for good.
          this.trawellingConnecting = false;
          this.showMessage('PROFILE.TRAEWELLING_POPUP_BLOCKED');
          return;
        }

        // Listen for messages from the popup
        const messageListener = (event: MessageEvent) => {
          if (event.origin !== window.location.origin) {
            return; // Ignore messages from other origins
          }

          if (event.data.type === 'oauth-success') {
            window.removeEventListener('message', messageListener);
            this.stopPolling();
            this.trawellingConnecting = false;
            this.showMessage('PROFILE.TRAEWELLING_CONNECTED_SUCCESSFULLY');
            this.loadTrawellingStatus();
          } else if (event.data.type === 'oauth-error') {
            window.removeEventListener('message', messageListener);
            this.stopPolling();
            this.trawellingConnecting = false;
            this.showMessage('PROFILE.TRAEWELLING_ERROR_CONNECTING');
          }
        };

        this.oauthMessageListener = messageListener;
        window.addEventListener('message', messageListener);

        // Fallback: Poll for the window to be closed (in case postMessage fails)
        this.pollingIntervalId = window.setInterval(() => {
          if (authWindow?.closed) {
            this.stopPolling();
            window.removeEventListener('message', messageListener);
            if (this.trawellingConnecting) {
              // Only reload if we haven't already handled the message
              this.trawellingConnecting = false;
              this.loadTrawellingStatus();
            }
          }
        }, 1000);
      },
      error: (error) => {
        console.error('Error getting Träwelling connect URL:', error);
        this.showMessage('PROFILE.TRAEWELLING_ERROR_CONNECTING');
        this.trawellingConnecting = false;
      }
    });
  }

  disconnectTraewelling(): void {
    this.dialog.open(AreYouSureDialogComponent, {
      data: { item: this.translateService.instant('PROFILE.DISCONNECT_TRAEWELLING_ITEM') },
    }).afterClosed().subscribe((confirmed: boolean) => {
      if (confirmed) {
        this.doDisconnectTraewelling();
      }
    });
  }

  private doDisconnectTraewelling(): void {
    this.trawellingDisconnecting = true;
    this.apiService.disconnectTraewelling().subscribe({
      next: () => {
        this.showMessage('PROFILE.TRAEWELLING_DISCONNECTED_SUCCESSFULLY');
        this.trawellingStatus = { connected: false };
        this.trawellingDisconnecting = false;
      },
      error: (error) => {
        console.error('Error disconnecting Träwelling:', error);
        this.showMessage('PROFILE.TRAEWELLING_ERROR_DISCONNECTING');
        this.trawellingDisconnecting = false;
      }
    });
  }

  viewTrawellingTrips(): void {
    this.router.navigate(['/admin/traewelling']);
  }

  backfillScheduledTimes(): void {
    this.backfillingScheduled = true;
    this.backfillResult = null;
    this.apiService.backfillScheduledTimes().subscribe({
      next: (result) => {
        this.backfillResult = result;
        this.backfillingScheduled = false;
      },
      error: () => {
        this.backfillingScheduled = false;
      }
    });
  }

  loadSessions(): void {
    this.sessionsLoading = true;
    this.authService.getActiveSessions().subscribe({
      next: (sessions) => {
        this.sessions = sessions;
        this.sessionsLoading = false;
      },
      error: (error) => {
        console.error('Error loading sessions:', error);
        this.showMessage('PROFILE.ERROR_LOADING_SESSIONS');
        this.sessionsLoading = false;
      }
    });
  }

  revokeSession(sessionId: number): void {
    const dialogRef = this.dialog.open(AreYouSureDialogComponent, {
      data: { item: this.translateService.instant('PROFILE.REVOKE_SESSION_ITEM') },
    });
    dialogRef.afterClosed().subscribe((confirmed: boolean) => {
      if (!confirmed) {
        return;
      }
      this.revokingSessionId = sessionId;
      this.authService.revokeSession(sessionId).subscribe({
        next: () => {
          this.showMessage('PROFILE.SESSION_REVOKED_SUCCESSFULLY');
          this.revokingSessionId = null;
          this.loadSessions(); // Reload the list
        },
        error: (error) => {
          console.error('Error revoking session:', error);
          this.showMessage('PROFILE.ERROR_REVOKING_SESSION');
          this.revokingSessionId = null;
        }
      });
    });
  }

  formatDate(dateString: string): string {
    const date = new Date(dateString);
    // In the app's language rather than the browser's.
    return date.toLocaleString(this.translationService.dateLocale);
  }

  isCurrentSession(session: any): boolean {
    // Simple heuristic: the most recently used session is likely the current one
    if (!this.sessions.length) return false;
    const mostRecent = this.sessions.reduce((prev, current) => {
      const prevTime = new Date(prev.lastUsedAt || prev.createdAt).getTime();
      const currentTime = new Date(current.lastUsedAt || current.createdAt).getTime();
      return currentTime > prevTime ? current : prev;
    });
    return session.id === mostRecent.id;
  }

  parseUserAgent(userAgent: string): string {
    if (!userAgent || userAgent === 'Unknown Device') {
      return this.translateService.instant('PROFILE.UNKNOWN_DEVICE');
    }

    // Parse browser
    let browser = this.translateService.instant('PROFILE.UNKNOWN_BROWSER');
    let browserVersion = '';

    if (userAgent.includes('Firefox/')) {
      const match = userAgent.match(/Firefox\/([\d.]+)/);
      browser = 'Firefox';
      browserVersion = match ? match[1] : '';
    } else if (userAgent.includes('Edg/')) {
      const match = userAgent.match(/Edg\/([\d.]+)/);
      browser = 'Edge';
      browserVersion = match ? match[1] : '';
    } else if (userAgent.includes('Chrome/')) {
      const match = userAgent.match(/Chrome\/([\d.]+)/);
      browser = 'Chrome';
      browserVersion = match ? match[1] : '';
    } else if (userAgent.includes('Safari/') && !userAgent.includes('Chrome')) {
      const match = userAgent.match(/Version\/([\d.]+)/);
      browser = 'Safari';
      browserVersion = match ? match[1] : '';
    }

    // Parse OS
    let os = '';
    if (userAgent.includes('Windows NT 10.0')) {
      os = 'Windows 10/11';
    } else if (userAgent.includes('Windows NT 6.3')) {
      os = 'Windows 8.1';
    } else if (userAgent.includes('Windows NT 6.2')) {
      os = 'Windows 8';
    } else if (userAgent.includes('Windows NT 6.1')) {
      os = 'Windows 7';
    } else if (userAgent.includes('Windows')) {
      os = 'Windows';
    } else if (userAgent.includes('Mac OS X')) {
      const match = userAgent.match(/Mac OS X ([\d_]+)/);
      os = match ? `macOS ${match[1].replace(/_/g, '.')}` : 'macOS';
    } else if (userAgent.includes('Android')) {
      const match = userAgent.match(/Android ([\d.]+)/);
      os = match ? `Android ${match[1]}` : 'Android';
    } else if (userAgent.includes('iPhone') || userAgent.includes('iPad')) {
      const device = userAgent.includes('iPad') ? 'iPad' : 'iPhone';
      const match = userAgent.match(/OS ([\d_]+)/);
      const version = match ? match[1].replace(/_/g, '.') : '';
      os = version ? `${device} (iOS ${version})` : device;
    } else if (userAgent.includes('Linux')) {
      os = 'Linux';
    }

    // Format the result
    const versionStr = browserVersion ? ` ${browserVersion.split('.')[0]}` : '';
    const result = os
      ? this.translateService.instant('PROFILE.BROWSER_ON_OS', { browser: `${browser}${versionStr}`, os })
      : `${browser}${versionStr}`;

    return result;
  }

  private stopPolling(): void {
    if (this.pollingIntervalId !== null) {
      window.clearInterval(this.pollingIntervalId);
      this.pollingIntervalId = null;
    }
  }

  ngOnDestroy(): void {
    // Guard against leaking the OAuth polling interval and window message listener when the
    // user navigates away mid-connect (or the popup was blocked).
    this.stopPolling();
    if (this.oauthMessageListener) {
      window.removeEventListener('message', this.oauthMessageListener);
      this.oauthMessageListener = null;
    }
  }

  loadAvailableOvdbTags(): void {
    this.apiService.getAutocompleteForTags().subscribe({
      next: (tags) => {
        this.availableOvdbTags.set(tags);
      },
      error: (error) => {
        console.error('Error loading available OVDB tags:', error);
      }
    });
  }

  loadDistinctOperators(): void {
    this.apiService.getDistinctOperators().subscribe({
      next: (operators) => {
        this.availableOperators.set(operators);
      },
      error: (error) => {
        console.error('Error loading distinct operators:', error);
      }
    });
  }

  onTagMappingsChange(mappings: TraewellingTagMapping[]): void {
    this.tagMappings.set(mappings);
  }

  onOperatorMappingsChange(mappings: TrainlogOperatorMapping[]): void {
    this.operatorMappings.set(mappings);
  }
}