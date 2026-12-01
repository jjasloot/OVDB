import { Component, DestroyRef, OnDestroy, OnInit, computed, inject, signal, ChangeDetectionStrategy } from '@angular/core';
import { takeUntilDestroyed, toSignal } from '@angular/core/rxjs-interop';
import { AbstractControl, FormControl, ReactiveFormsModule, ValidationErrors, Validators } from '@angular/forms';
import { MatCardModule } from '@angular/material/card';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';
import { MatCheckboxModule } from '@angular/material/checkbox';
import { MatButtonModule } from '@angular/material/button';
import { MatIconModule } from '@angular/material/icon';
import { MatDividerModule } from '@angular/material/divider';
import { MatTooltipModule } from '@angular/material/tooltip';
import { MatProgressSpinnerModule } from '@angular/material/progress-spinner';
import { MatSnackBar } from '@angular/material/snack-bar';
import { MatDialog } from '@angular/material/dialog';
import { TranslateModule, TranslateService } from '@ngx-translate/core';
import { environment } from 'src/environments/environment';
import { ApiService } from '../../../services/api.service';
import { TranslationService } from '../../../services/translation.service';
import { AreYouSureDialogComponent } from '../../../are-you-sure-dialog/are-you-sure-dialog.component';
import { CreatedMcpToken, McpChange, McpToken } from '../../../models/mcp-token.model';

/** Both limits are enforced by the server; they are repeated here to say so before the request. */
const MAX_NAME_LENGTH = 100;
const MAX_TOKENS = 20;

/** Like `Validators.required`, but a name of only spaces is no name either. */
function nameRequired(control: AbstractControl<string>): ValidationErrors | null {
  return control.value.trim().length > 0 ? null : { required: true };
}

/** Where an assistant reaches the MCP server: `mcp` on the backend this frontend talks to. */
function mcpEndpointUrl(): string {
  const backend = environment.backend;
  const base = /^https?:\/\//i.test(backend) ? backend : window.location.origin + '/';
  return (base.endsWith('/') ? base : base + '/') + 'mcp';
}

/**
 * The profile-page card for the personal access tokens an AI assistant uses to reach OVDB's MCP
 * server. Renders nothing, and asks the server for nothing more, unless the feature is on.
 */
@Component({
  selector: 'app-mcp-tokens',
  standalone: true,
  imports: [
    ReactiveFormsModule,
    MatCardModule,
    MatFormFieldModule,
    MatInputModule,
    MatCheckboxModule,
    MatButtonModule,
    MatIconModule,
    MatDividerModule,
    MatTooltipModule,
    MatProgressSpinnerModule,
    TranslateModule
  ],
  templateUrl: './mcp-tokens.component.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
  styleUrls: ['./mcp-tokens.component.scss']
})
export class McpTokensComponent implements OnInit, OnDestroy {
  private apiService = inject(ApiService);
  private snackBar = inject(MatSnackBar);
  private dialog = inject(MatDialog);
  private translateService = inject(TranslateService);
  private translationService = inject(TranslationService);
  private destroyRef = inject(DestroyRef);

  readonly maxNameLength = MAX_NAME_LENGTH;
  readonly maxTokens = MAX_TOKENS;
  readonly endpointUrl = mcpEndpointUrl();

  /** Resolved server-side; the token endpoints enforce the same rule independently. */
  enabled = signal(false);
  loading = signal(false);
  creating = signal(false);
  revokingId = signal<number | null>(null);

  private tokens = signal<McpToken[]>([]);

  /** What assistants did with a write token, newest first. Empty for anyone who never made one. */
  changes = signal<McpChange[]>([]);

  /** Newest first, whatever order the server lists them in, so a new token lands on top. */
  sortedTokens = computed(() =>
    [...this.tokens()].sort((a, b) => new Date(b.createdAt).getTime() - new Date(a.createdAt).getTime())
  );
  limitReached = computed(() => this.tokens().length >= MAX_TOKENS);

  /**
   * The token that was just created, the only time it can be shown. It lives in this signal
   * alone: never in storage, the URL or a log, and it is gone with the panel or the component.
   */
  createdToken = signal<CreatedMcpToken | null>(null);

  command = computed(() => {
    const created = this.createdToken();
    return created === null
      ? ''
      : `claude mcp add --transport http ovdb ${this.endpointUrl} --header "Authorization: Bearer ${created.token}"`;
  });

  nameControl = new FormControl('', {
    nonNullable: true,
    validators: [nameRequired, Validators.maxLength(MAX_NAME_LENGTH)]
  });
  /** Off unless ticked: only a token made with it can change anything. */
  canWriteControl = new FormControl(false, { nonNullable: true });
  /** Only with write access; off by default, since some apps decline such questions unseen. */
  confirmInClientControl = new FormControl({ value: false, disabled: true }, { nonNullable: true });

  /** The name as a signal, so the counter and the create button follow it under OnPush. */
  nameValue = toSignal(this.nameControl.valueChanges, { initialValue: this.nameControl.value });

  canCreate = computed(() => {
    const name = this.nameValue().trim();
    return !this.creating() && !this.limitReached() && name.length > 0 && name.length <= MAX_NAME_LENGTH;
  });

  constructor() {
    this.canWriteControl.valueChanges.pipe(takeUntilDestroyed()).subscribe((canWrite) => {
      if (canWrite) {
        this.confirmInClientControl.enable();
      } else {
        this.confirmInClientControl.reset();
        this.confirmInClientControl.disable();
      }
    });
  }

  ngOnInit(): void {
    this.apiService.getFeatures()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (features) => {
          // Strictly true: a backend without the MCP server does not send the field at all.
          if (features.mcp === true) {
            this.enabled.set(true);
            this.loadTokens();
            this.loadChanges();
          }
        },
        error: () => this.enabled.set(false)
      });
  }

  ngOnDestroy(): void {
    this.createdToken.set(null);
  }

  private loadTokens(): void {
    this.loading.set(true);
    this.apiService.getMcpTokens()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (tokens) => {
          this.tokens.set(tokens);
          this.loading.set(false);
        },
        error: () => {
          this.showMessage('PROFILE.MCP_ERROR_LOADING_TOKENS');
          this.loading.set(false);
        }
      });
  }

  private loadChanges(): void {
    this.apiService.getMcpChanges()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (changes) => this.changes.set(changes),
        // The log is an extra: without it the card still does its job, so no message.
        error: () => this.changes.set([])
      });
  }

  createToken(): void {
    if (!this.canCreate()) {
      this.nameControl.markAsTouched();
      return;
    }

    this.creating.set(true);
    this.apiService.createMcpToken({
      name: this.nameControl.value.trim(),
      canWrite: this.canWriteControl.value,
      confirmInClient: this.canWriteControl.value && this.confirmInClientControl.value
    })
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (created) => {
          // The list keeps everything but the token itself.
          this.tokens.update((tokens) => [...tokens, {
            id: created.id,
            name: created.name,
            prefix: created.prefix,
            canWrite: created.canWrite,
            confirmInClient: created.confirmInClient,
            createdAt: created.createdAt,
            lastUsedAt: created.lastUsedAt
          }]);
          this.createdToken.set(created);
          this.nameControl.reset();
          // Back to read-only, so the next token does not inherit write access by accident.
          this.canWriteControl.reset();
          this.creating.set(false);
        },
        error: () => {
          // Deliberately not logged: nothing about a token request belongs in the console.
          this.showMessage('PROFILE.MCP_ERROR_CREATING_TOKEN');
          this.creating.set(false);
        }
      });
  }

  dismissCreated(): void {
    this.createdToken.set(null);
  }

  revokeToken(token: McpToken): void {
    const dialogRef = this.dialog.open(AreYouSureDialogComponent, {
      data: { item: this.translateService.instant('PROFILE.MCP_REVOKE_TOKEN_ITEM', { name: token.name }) },
    });
    dialogRef.afterClosed()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe((confirmed: boolean) => {
        if (!confirmed) {
          return;
        }
        this.revokingId.set(token.id);
        this.apiService.revokeMcpToken(token.id)
          .pipe(takeUntilDestroyed(this.destroyRef))
          .subscribe({
            next: () => {
              this.tokens.update((tokens) => tokens.filter((t) => t.id !== token.id));
              // A revoked token is worthless: stop offering it for copying.
              if (this.createdToken()?.id === token.id) {
                this.createdToken.set(null);
              }
              this.revokingId.set(null);
              this.showMessage('PROFILE.MCP_TOKEN_REVOKED');
            },
            error: () => {
              this.showMessage('PROFILE.MCP_ERROR_REVOKING_TOKEN');
              this.revokingId.set(null);
            }
          });
      });
  }

  async copy(text: string, copiedMessageKey: string): Promise<void> {
    try {
      // Absent outside a secure context, and refused without permission: both end up in the catch.
      await navigator.clipboard.writeText(text);
      this.showMessage(copiedMessageKey);
    } catch {
      // The text is selectable in the page, so copying by hand still works.
      this.showMessage('PROFILE.MCP_COPY_FAILED', 5000);
    }
  }

  formatDate(dateString: string): string {
    // In the app's language rather than the browser's.
    return new Date(dateString).toLocaleString(this.translationService.dateLocale);
  }

  private showMessage(messageKey: string, duration = 3000): void {
    this.translateService.get(messageKey)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe((message: string) => {
        this.snackBar.open(message, '', { duration });
      });
  }
}
