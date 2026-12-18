import {ChangeDetectionStrategy, Component, computed, DestroyRef, effect, inject, input, signal} from '@angular/core';
import {FormsModule} from '@angular/forms';
import {RouterLink} from '@angular/router';
import {takeUntilDestroyed} from '@angular/core/rxjs-interop';
import {ToastrService} from '@openng/ngx-toastr';
import {translate, TranslocoDirective} from '@jsverse/transloco';
import {ReleaseTrackerService} from '../_services/release-tracker.service';
import {AccountService} from '../_services/account.service';
import {ReleaseVolumeItem, SeriesReleaseCheck} from '../_models/release-tracker';

@Component({
  selector: 'app-series-release-tab',
  imports: [FormsModule, RouterLink, TranslocoDirective],
  templateUrl: './series-release-tab.component.html',
  styleUrl: './release-tracker-page.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush
})
export class SeriesReleaseTabComponent {
  private readonly releaseService = inject(ReleaseTrackerService);
  protected readonly accountService = inject(AccountService);
  private readonly toastr = inject(ToastrService);
  private readonly destroyRef = inject(DestroyRef);

  seriesId = input.required<number>();

  protected readonly loading = signal(false);
  protected readonly data = signal<SeriesReleaseCheck | null>(null);
  protected readonly showOwned = signal(false);
  protected readonly editingQuery = signal(false);
  protected queryOverrideInput = '';

  protected readonly visibleItems = computed<ReleaseVolumeItem[]>(() => {
    const d = this.data();
    if (!d) return [];
    return this.showOwned() ? d.items : d.items.filter(i => !i.isOwned);
  });

  constructor() {
    effect(() => {
      const id = this.seriesId();
      if (id > 0) {
        this.fetchSeriesReleases(id, false);
      }
    });
  }

  fetchSeriesReleases(id: number, forceRefresh: boolean): void {
    this.loading.set(true);
    this.releaseService.checkSeries(id, forceRefresh)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (res) => {
          this.data.set(res);
          this.queryOverrideInput = res.customQueryOverride || res.searchQuery;
          this.loading.set(false);
        },
        error: () => {
          this.loading.set(false);
          this.toastr.error(translate('release-tracker.scan-failed'));
        }
      });
  }

  toggleShowOwned(): void {
    this.showOwned.update(v => !v);
  }

  toggleEditQuery(): void {
    const current = this.data();
    if (current) {
      this.queryOverrideInput = current.customQueryOverride || current.searchQuery;
    }
    this.editingQuery.update(v => !v);
  }

  saveQueryOverride(): void {
    const id = this.seriesId();
    if (id <= 0 || this.loading()) return;
    this.loading.set(true);
    this.releaseService.updateSeriesQuery(id, this.queryOverrideInput.trim())
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (res) => {
          this.data.set(res);
          this.queryOverrideInput = res.customQueryOverride || res.searchQuery;
          this.editingQuery.set(false);
          this.loading.set(false);
        },
        error: () => {
          this.loading.set(false);
        }
      });
  }

  resetQueryOverride(): void {
    this.queryOverrideInput = '';
    this.saveQueryOverride();
  }
}
