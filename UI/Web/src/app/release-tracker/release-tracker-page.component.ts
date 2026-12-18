import {ChangeDetectionStrategy, Component, computed, DestroyRef, inject, OnInit, signal} from '@angular/core';
import {FormsModule} from '@angular/forms';
import {ActivatedRoute, RouterLink} from '@angular/router';
import {takeUntilDestroyed} from '@angular/core/rxjs-interop';
import {NgbNav, NgbNavContent, NgbNavItem, NgbNavLink, NgbNavOutlet} from '@ng-bootstrap/ng-bootstrap';
import {ToastrService} from '@openng/ngx-toastr';
import {translate, TranslocoDirective} from '@jsverse/transloco';
import {SideNavCompanionBarComponent} from '../sidenav/_components/side-nav-companion-bar/side-nav-companion-bar.component';
import {ReleaseTrackerService} from '../_services/release-tracker.service';
import {LibraryService} from '../_services/library.service';
import {AccountService} from '../_services/account.service';
import {
  ExternalRssFeedConfig,
  LibraryReleaseScanResult,
  NlkTestResult,
  ReleaseTrackerSettings,
  ReleaseVolumeItem,
  RssFeedResponse,
  SeriesReleaseCheck
} from '../_models/release-tracker';

type HubTab = 'isbn' | 'rss' | 'settings';

@Component({
  selector: 'app-release-tracker-page',
  imports: [
    FormsModule,
    RouterLink,
    NgbNav,
    NgbNavItem,
    NgbNavLink,
    NgbNavContent,
    NgbNavOutlet,
    TranslocoDirective,
    SideNavCompanionBarComponent
  ],
  templateUrl: './release-tracker-page.component.html',
  styleUrl: './release-tracker-page.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush
})
export class ReleaseTrackerPageComponent implements OnInit {
  private readonly releaseService = inject(ReleaseTrackerService);
  private readonly libraryService = inject(LibraryService);
  protected readonly accountService = inject(AccountService);
  private readonly route = inject(ActivatedRoute);
  private readonly toastr = inject(ToastrService);
  private readonly destroyRef = inject(DestroyRef);

  protected activeTab: HubTab = 'isbn';

  protected readonly settings = signal<ReleaseTrackerSettings | null>(null);
  protected readonly libraries = signal<Array<{id: number; name: string}>>([]);

  // ISBN Scan State
  protected selectedLibraryId = 0;
  protected onlyWithUpdates = true;
  protected seriesFilterText = '';
  protected readonly isScanning = signal(false);
  protected readonly scanResult = signal<LibraryReleaseScanResult | null>(null);
  protected readonly showOwnedSeriesIds = signal<ReadonlySet<number>>(new Set());

  // RSS Feed State
  protected rssOnlyMatched = true;
  protected readonly isLoadingRss = signal(false);
  protected readonly rssResult = signal<RssFeedResponse | null>(null);

  // Settings Form State
  protected apiKeyInput = '';
  protected clearSavedKey = false;
  protected includePaperBooksInput = false;
  protected editableFeeds = signal<ExternalRssFeedConfig[]>([]);
  protected newFeedName = '';
  protected newFeedUrl = '';
  protected readonly isTestingKey = signal(false);
  protected readonly keyTestResult = signal<NlkTestResult | null>(null);
  protected readonly isSavingSettings = signal(false);

  protected readonly filteredSeriesResults = computed<SeriesReleaseCheck[]>(() => {
    const res = this.scanResult();
    if (!res) return [];
    const q = this.seriesFilterText.trim().toLowerCase();

    return res.seriesResults.filter(s => {
      if (this.onlyWithUpdates && s.missingCount === 0 && s.newCount === 0 && s.upcomingCount === 0 && s.matchedRssItems.length === 0) {
        return false;
      }
      if (q.length > 0 && !s.seriesName.toLowerCase().includes(q) && !s.searchQuery.toLowerCase().includes(q)) {
        return false;
      }
      return true;
    });
  });

  ngOnInit(): void {
    const requestedTab = this.route.snapshot.queryParamMap.get('tab');
    if (requestedTab === 'rss' || requestedTab === 'settings' || requestedTab === 'isbn') {
      this.activeTab = requestedTab;
    }

    this.libraryService.getLibraryNames()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe(names => {
        const list = Object.entries(names).map(([id, name]) => ({id: Number(id), name}));
        this.libraries.set(list);
      });

    this.loadSettings(true);
  }

  loadSettings(autoFetchAfterLoad = false): void {
    this.releaseService.getSettings()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe(s => {
        this.settings.set(s);
        this.includePaperBooksInput = s.includePaperBooks;
        this.editableFeeds.set(s.rssFeeds.map(f => ({...f})));
        this.apiKeyInput = '';
        this.clearSavedKey = false;

        if (autoFetchAfterLoad) {
          if (s.hasNlkApiKey) {
            this.runLibraryScan(false);
          }
          if (s.rssFeeds.length > 0) {
            this.loadRssItems(false);
          }
        }
      });
  }

  runLibraryScan(forceRefresh: boolean): void {
    if (this.isScanning()) return;
    this.isScanning.set(true);
    const libId = this.selectedLibraryId > 0 ? this.selectedLibraryId : null;

    this.releaseService.scanLibraryReleases(libId, forceRefresh)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (res) => {
          this.scanResult.set(res);
          this.isScanning.set(false);
        },
        error: () => {
          this.isScanning.set(false);
          this.toastr.error(translate('release-tracker.scan-failed'));
        }
      });
  }

  onFilterControlChanged(): void {
    // Triggers re-render via template bindings; trigger signal clone so computed re-evaluates
    const current = this.scanResult();
    if (current) {
      this.scanResult.set({...current});
    }
  }

  toggleShowOwned(seriesId: number): void {
    this.showOwnedSeriesIds.update(prev => {
      const next = new Set(prev);
      if (!next.delete(seriesId)) {
        next.add(seriesId);
      }
      return next;
    });
  }

  visibleVolumesForSeries(s: SeriesReleaseCheck): ReleaseVolumeItem[] {
    if (this.showOwnedSeriesIds().has(s.seriesId)) {
      return s.items;
    }
    return s.items.filter(i => !i.isOwned);
  }

  loadRssItems(forceRefresh: boolean): void {
    if (this.isLoadingRss()) return;
    this.isLoadingRss.set(true);

    this.releaseService.getRssFeedItems(this.rssOnlyMatched, forceRefresh)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (res) => {
          this.rssResult.set(res);
          this.isLoadingRss.set(false);
        },
        error: () => {
          this.isLoadingRss.set(false);
          this.toastr.error(translate('release-tracker.rss-load-failed'));
        }
      });
  }

  testApiKey(): void {
    if (this.isTestingKey()) return;
    this.isTestingKey.set(true);
    this.keyTestResult.set(null);

    const candidate = this.apiKeyInput.trim() !== '' ? this.apiKeyInput.trim() : undefined;
    this.releaseService.testNlkKey(candidate)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (res) => {
          this.keyTestResult.set(res);
          this.isTestingKey.set(false);
        },
        error: () => {
          this.isTestingKey.set(false);
        }
      });
  }

  addRssFeed(): void {
    const url = this.newFeedUrl.trim();
    if (!url) return;
    if (!url.startsWith('http://') && !url.startsWith('https://')) {
      this.toastr.warning(translate('release-tracker.invalid-rss-url'));
      return;
    }

    const name = this.newFeedName.trim() || url;
    this.editableFeeds.update(list => [
      ...list,
      {
        id: Math.random().toString(36).substring(2, 10),
        name,
        url,
        enabled: true
      }
    ]);
    this.newFeedName = '';
    this.newFeedUrl = '';
  }

  removeRssFeed(id: string): void {
    this.editableFeeds.update(list => list.filter(f => f.id !== id));
  }

  markClearApiKey(): void {
    this.clearSavedKey = true;
    this.apiKeyInput = '';
    this.keyTestResult.set(null);
  }

  saveSettings(): void {
    if (this.isSavingSettings()) return;
    this.isSavingSettings.set(true);

    // Auto-append pending RSS feed row if user typed URL without clicking "+"
    if (this.newFeedUrl.trim().startsWith('http://') || this.newFeedUrl.trim().startsWith('https://')) {
      this.addRssFeed();
    }

    const trimmedKey = this.apiKeyInput.trim();
    const keepExisting = !this.clearSavedKey && trimmedKey === '';

    this.releaseService.updateSettings({
      nlkApiKey: trimmedKey !== '' ? trimmedKey : undefined,
      keepExistingApiKey: keepExisting,
      includePaperBooks: this.includePaperBooksInput,
      rssFeeds: this.editableFeeds()
    }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: (updated) => {
        this.settings.set(updated);
        this.editableFeeds.set(updated.rssFeeds.map(f => ({...f})));
        this.apiKeyInput = '';
        this.clearSavedKey = false;
        this.isSavingSettings.set(false);
        this.toastr.success(translate('release-tracker.settings-saved'));
      },
      error: () => {
        this.isSavingSettings.set(false);
        this.toastr.error(translate('release-tracker.settings-save-failed'));
      }
    });
  }

  switchToSettingsTab(): void {
    this.activeTab = 'settings';
  }
}
