import {
  ChangeDetectionStrategy,
  Component,
  computed,
  DestroyRef,
  EventEmitter,
  inject,
  model,
  OnInit,
  signal
} from '@angular/core';
import {NgbActiveModal, NgbCollapse} from '@ng-bootstrap/ng-bootstrap';
import {FormsModule} from '@angular/forms';
import {ToastrService} from '@openng/ngx-toastr';
import {forkJoin, map, of, switchMap} from 'rxjs';
import {takeUntilDestroyed} from "@angular/core/rxjs-interop";
import {TypeaheadComponent} from "../../../typeahead/_components/typeahead.component";
import {CoverImageChooserComponent} from "../../cover-image-chooser/cover-image-chooser.component";
import {EditSeriesRelationComponent} from "../../edit-series-relation/edit-series-relation.component";
import {SentenceCasePipe} from "../../../_pipes/sentence-case.pipe";
import {MangaFormatPipe} from "../../../_pipes/manga-format.pipe";
import {DefaultDatePipe} from "../../../_pipes/default-date.pipe";
import {PublicationStatusPipe} from "../../../_pipes/publication-status.pipe";
import {BytesPipe} from "../../../_pipes/bytes.pipe";
import {ImageComponent} from "../../../shared/image/image.component";
import {DefaultValuePipe} from "../../../_pipes/default-value.pipe";
import {translate, TranslocoModule} from "@jsverse/transloco";
import {UtcToLocalTimePipe} from "../../../_pipes/utc-to-local-time.pipe";
import {EditListComponent} from "../../../shared/edit-list/edit-list.component";
import {AccountService} from "../../../_services/account.service";
import {SettingButtonComponent} from "../../../settings/_components/setting-button/setting-button.component";
import {SettingItemComponent} from "../../../settings/_components/setting-item/setting-item.component";
import {DecimalPipe} from "@angular/common";
import {ActionFactoryService} from "../../../_services/action-factory.service";
import {ActionItem} from "../../../_models/actionables/action-item";
import {Action} from "../../../_models/actionables/action";
import {modalSaved} from "../../../_models/modal/modal-result";
import {Tabs} from "../../../_models/tabs";
import {
  applyExternalMetadataIdRules,
  EditExternalMetadataFormComponent
} from "../../../shared/_components/edit-external-metadata-form/edit-external-metadata-form.component";
import {form, FormField, pattern, required} from "@angular/forms/signals";
import {MangaFormat} from "../../../_models/manga-format";
import {LibraryType} from "../../../_models/library/library";
import {
  CoverChooserConfigFactoryService,
  CoverImageChooserConfig
} from "../../../_services/cover-chooser-config-factory.service";
import {Volume} from "../../../_models/volume";
import {ConfirmService} from "../../../shared/confirm.service";
import {EditModalShellComponent} from "../../../shared/edit-modal-shell/edit-modal-shell.component";
import {EditTabDirective} from "../../../shared/_directive/edit-tab.directive";
import {MetadataProviderTitlePipe} from "../../../_pipes/metadata-provider-title.pipe";
import {SeriesService} from "../../../_services/series.service";
import {ImageService} from "../../../_services/image.service";
import {LibraryService} from "../../../_services/library.service";
import {UploadService} from "../../../_services/upload.service";
import {MetadataService} from "../../../_services/metadata.service";
import {allPeopleRoles, Person, PersonRole} from "../../../_models/metadata/person";
import {TypeaheadConfig} from "../../../typeahead/_models/typeahead-config";
import {Genre} from "../../../_models/metadata/genre";
import {AgeRatingDto} from "../../../_models/metadata/age-rating-dto";
import {PublicationStatusDto} from "../../../_models/metadata/publication-status-dto";
import {SeriesMetadata} from "../../../_models/metadata/series-metadata";
import {LooseLeafOrDefaultNumber, SpecialVolumeNumber, LibrarySeriesCandidate} from "../../../_models/chapter";
import {ChapterService} from "../../../_services/chapter.service";
import {Language} from "../../../_models/metadata/language";
import {Series} from "../../../_models/series";
import {Tag} from "../../../_models/tag";
import {AllMetadataProviders, MetadataProvider} from "../../../_models/kavitaplus/metadata-provider.enum";
import {TimeDifferencePipe} from "../../../_pipes/time-difference.pipe";
import {TypeaheadConfigFactoryService} from "../../../typeahead-config-factory.service";
import {FormFieldDirective} from "../../../_directives/form-field.directive";
import {lockGroup, standaloneLocks, writeFieldLocks, writeNamedLocks} from "../../../_helpers/field-lock";
import {LockableFieldComponent} from "../../../shared/_components/lockable-field/lockable-field.component";
import {personFields, PersonFields, personFieldsFrom} from "../../../_helpers/person-fields";
import {IHasMetadataIds} from "../../../_models/common/i-has-metadata-ids";
import {AgeRating} from "../../../_models/metadata/age-rating";
import {PublicationStatus} from "../../../_models/metadata/publication-status";
import {
  EnumOption,
  SettingSelectComponent
} from "../../../settings/_components/setting-enum-select/setting-select.component";

interface MetadataFormModel extends PersonFields {
  summary: string;
  ageRating: AgeRating;
  publicationStatus: PublicationStatus;
  language: string;
  releaseYear: string;
  genres: Genre[];
  tags: Tag[];
  webLinks: string;
}

interface FormModel extends IHasMetadataIds {
  id: number;
  name: string;
  localizedName: string;
  sortName: string;
  epubSeriesName: string;
  epubVolumeIndex: string;
  rating: number;
  coverImage: string;
  metadataProviderOverride: string;
  metadata: MetadataFormModel;
}

const blacklist = [Action.Edit, Action.Info, Action.IncognitoRead, Action.Read, Action.SendTo,
  Action.AddToWantToReadList, Action.AddToCollection, Action.AddToReadingList, Action.RemoveFromWantToReadList,
  Action.RemoveFromWantToReadList];

@Component({
  selector: 'app-edit-series-modal',
  imports: [
    FormsModule,
    TypeaheadComponent,
    CoverImageChooserComponent,
    EditSeriesRelationComponent,
    SentenceCasePipe,
    MangaFormatPipe,
    DefaultDatePipe,
    PublicationStatusPipe,
    BytesPipe,
    ImageComponent,
    NgbCollapse,
    DefaultValuePipe,
    TranslocoModule,
    UtcToLocalTimePipe,
    EditListComponent,
    SettingButtonComponent,
    SettingItemComponent,
    DecimalPipe,
    EditExternalMetadataFormComponent,
    EditModalShellComponent,
    EditTabDirective,
    MetadataProviderTitlePipe,
    TimeDifferencePipe,
    FormFieldDirective,
    FormField,
    LockableFieldComponent,
    SettingSelectComponent
  ],
  templateUrl: './edit-series-modal.component.html',
  styleUrls: ['./edit-series-modal.component.scss'],
  changeDetection: ChangeDetectionStrategy.OnPush
})
export class EditSeriesModalComponent implements OnInit {

  private readonly modal = inject(NgbActiveModal);
  private readonly seriesService = inject(SeriesService);
  protected readonly imageService = inject(ImageService);
  private readonly libraryService = inject(LibraryService);
  private readonly uploadService = inject(UploadService);
  private readonly metadataService = inject(MetadataService);
  protected readonly accountService = inject(AccountService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly actionFactoryService = inject(ActionFactoryService);
  private readonly coverChooserConfigFactory = inject(CoverChooserConfigFactoryService);
  private readonly confirmService = inject(ConfirmService);
  private readonly typeaheadSettingsFactory = inject(TypeaheadConfigFactoryService);
  private readonly chapterService = inject(ChapterService);
  private readonly toastr = inject(ToastrService);

  series = model.required<Series>();

  private readonly formModel = signal<FormModel>({
    coverImage: '',
    id: 0,
    name: '',
    localizedName: '',
    sortName: '',
    epubSeriesName: '',
    epubVolumeIndex: '',
    rating: 0,
    metadataProviderOverride: '',
    aniListId: 0,
    malId: 0,
    hardcoverId: 0,
    metronId: 0,
    comicVineId: null,
    mangaBakaId: 0,
    cbrId: 0,
    metadata: {
      summary: '',
      ageRating: AgeRating.Unknown,
      publicationStatus: PublicationStatus.OnGoing,
      language: '',
      releaseYear: '',
      genres: [],
      tags: [],
      webLinks: '',
      ...personFieldsFrom({}),
    }
  });
  protected readonly formGroup = form(this.formModel, p => {
    required(p.name);
    required(p.sortName);
    pattern(p.metadata.releaseYear, /^[1-9]\d{3}$/);
    applyExternalMetadataIdRules(p);
  });

  protected readonly locks = lockGroup(this.formGroup, () => this.series(), [
    'name', 'sortName', 'localizedName', 'coverImage',
  ]);
  protected readonly metadataLocks = lockGroup(this.formGroup.metadata, () => this.metadata()!, [
    'summary', 'ageRating', 'publicationStatus', 'language', 'releaseYear', 'genres', 'tags',
  ]);
  protected readonly personLocks = standaloneLocks(() => this.metadata()!,
    Object.values(personFields).map(f => f.lock));


  protected readonly isLoadingVolumes = signal<boolean>(false);
  protected readonly tasks = computed(() => this.actionFactoryService.getActionablesForSettingsPage(
    this.actionFactoryService.getSeriesActions(), blacklist));
  protected readonly activeTabId = signal<Tabs>(Tabs.General);
  protected readonly libraryName = signal<string>('');
  protected readonly libraryType = signal<LibraryType>(LibraryType.Manga);

  protected readonly expandedVolumes = signal<ReadonlySet<number>>(new Set());
  protected readonly seriesVolumes = signal<Volume[]>([]);
  protected readonly epubSeriesInfoLoaded = signal(false);
  protected readonly epubWriteEnabled = signal(false);
  protected readonly existingLibrarySeriesNames = signal<string[]>([]);
  protected readonly librarySeriesCandidates = signal<LibrarySeriesCandidate[]>([]);
  protected readonly showBatchMergePanel = signal(false);
  protected readonly selectedMergeSeriesIds = signal<ReadonlySet<number>>(new Set());
  protected readonly isEnablingEpubWrite = signal(false);
  protected readonly isBatchMerging = signal(false);
  protected readonly batchTargetSeriesName = signal('');
  protected readonly batchFilterQuery = signal('');
  protected readonly filteredMergeCandidates = computed(() => {
    const q = this.batchFilterQuery().trim().toLowerCase();
    const all = this.librarySeriesCandidates();
    return q ? all.filter(c => c.name.toLowerCase().includes(q)) : all;
  });
  protected readonly splitInProgressChapterId = signal<number | null>(null);
  private initialEpubSeriesName = '';
  private initialEpubVolumeIndex = '';
  protected readonly allSeriesChapters = computed(() =>
    this.seriesVolumes().flatMap(v => v.chapters.map(c => ({volume: v, chapter: c}))));
  protected readonly isSingleBookSeries = computed(() =>
    this.libraryType() === LibraryType.Book && this.allSeriesChapters().length === 1);
  protected readonly isMultiBookSeries = computed(() =>
    this.libraryType() === LibraryType.Book && this.allSeriesChapters().length > 1);
  protected readonly size = computed(() => {
    return this.seriesVolumes().reduce((sum1, volume) => {
      return sum1 + volume.chapters.reduce((sum2, chapter) => {
        return sum2 + chapter.files.reduce((sum3, file) => {
          return sum3 + file.bytes;
        }, 0);
      }, 0);
    }, 0);
  });
  protected readonly volumeRows = computed(() => this.seriesVolumes().map(v => ({
    volume: v,
    files: v.chapters.flatMap(c => c.files.map(f => ({...f, chapter: c.range}))),
  })));



  // Typeaheads
  protected readonly tagsTypeaheadSettings = computed(() => {
    return this.typeaheadSettingsFactory.forTag({id: 'tags', savedData: this.formModel().metadata.tags ?? []});
  });
  protected readonly languageTypeaheadSettings = computed(() => {
    return this.typeaheadSettingsFactory.forLanguage({id: 'language', currentSelectedLanguage: this.formModel().metadata.language})
  });
  protected readonly genreTypeaheadSettings = computed(() => {
    return this.typeaheadSettingsFactory.forGenre({id: 'genres', savedData: this.formModel().metadata.genres ?? []});
  });
  private readonly peopleSettings = signal<Partial<Record<PersonRole, TypeaheadConfig<Person>>>>({});

  protected readonly ageRatings = signal<AgeRatingDto[]>([]);
  protected readonly publicationStatuses = signal<PublicationStatusDto[]>([]);
  protected readonly metadata = signal<SeriesMetadata | null>(null);
  private selectedCover = '';
  private coverImageReset = false;
  private coverImageDirty = false;

  protected readonly saveNestedComponents = new EventEmitter<void>();

  protected readonly chooserConfig = computed<CoverImageChooserConfig>(() => ({
    ...this.coverChooserConfigFactory.forSeries(this.series(), this.seriesVolumes(), this.libraryType()),
    isLocked: this.locks.coverImage()
  }));

  protected readonly weblinks = computed(() => {
    const webLinks = this.formGroup.metadata.webLinks().value();
    if (!webLinks || webLinks.length === 0) return [];
    return webLinks.split(',');
  });

  getPersonsSettings(role: PersonRole) {
    return this.peopleSettings()[role];
  }

  ngOnInit(): void {
    const series = this.series();

    this.formModel.update(m => ({
      ...m,
      id: series.id,
      name: series.name,
      localizedName: series.localizedName,
      sortName: series.sortName,
      rating: series.userRating,
      metadataProviderOverride: series.metadataProviderOverride?.toString() ?? '',
      aniListId: series.aniListId,
      malId: series.malId,
      hardcoverId: series.hardcoverId,
      metronId: series.metronId,
      comicVineId: series.comicVineId,
      mangaBakaId: series.mangaBakaId,
      cbrId: series.cbrId,
    }));

    this.libraryService.getLibraryNames().pipe(takeUntilDestroyed(this.destroyRef)).subscribe(names => {
      this.libraryName.set(names[this.series().libraryId]);
    });

    this.metadataService.getAllAgeRatings().subscribe(ratings => {
      this.ageRatings.set(ratings);
    });

    this.metadataService.getAllPublicationStatus().subscribe(statuses => {
      this.publicationStatuses.set(statuses);
    });

    this.seriesService.getMetadata(this.series().id).subscribe(metadata => {
      if (metadata) {
        this.metadata.set(metadata);

        this.setupPersonTypeahead();

        this.formModel.update(m => ({
          ...m,
          metadata: {
            ...m.metadata,
            summary: metadata.summary || '',
            ageRating: metadata.ageRating,
            publicationStatus: metadata.publicationStatus,
            language: metadata.language,
            releaseYear: metadata.releaseYear > 0 ? metadata.releaseYear.toString() : '',
            genres: metadata.genres ?? [],
            tags: metadata.tags ?? [],
            webLinks: metadata.webLinks,
            ...personFieldsFrom(metadata),
          },
        }));
      }
    });

    this.isLoadingVolumes.set(true);

    forkJoin({volumes: this.seriesService.getVolumes(this.series().id), libraryType: this.libraryService.getLibraryType(this.series().libraryId)}).subscribe(res => {
      const volumes = res.volumes;
      const libraryType = res.libraryType;

      this.libraryType.set(libraryType);
      this.isLoadingVolumes.set(false);
      this.seriesVolumes.set(volumes);

      const allChapters = volumes.flatMap(v => v.chapters);
      if (libraryType === LibraryType.Book && this.accountService.hasAdminRole() && allChapters.length > 0) {
        this.chapterService.getEpubSeriesInfo(allChapters[0].id)
          .pipe(takeUntilDestroyed(this.destroyRef))
          .subscribe({
            next: (info) => {
              this.epubWriteEnabled.set(info.writeMetadataEnabled);
              this.existingLibrarySeriesNames.set(info.existingLibrarySeriesNames ?? []);
              this.librarySeriesCandidates.set(info.librarySeriesCandidates ?? []);
              const cleanDefaultTarget = info.suggestedBaseSeriesName || (this.series().name.includes('\uFFFD') ? '' : this.series().name);
              this.batchTargetSeriesName.set(cleanDefaultTarget);
              if (allChapters.length === 1) {
                this.initialEpubSeriesName = (info.seriesName ?? '').trim();
                this.initialEpubVolumeIndex = (info.volumeIndex ?? '').trim();
                this.formGroup.epubSeriesName().value.set(info.seriesName ?? '');
                this.formGroup.epubVolumeIndex().value.set(info.volumeIndex || info.suggestedVolumeIndex || '');
              }
              this.epubSeriesInfoLoaded.set(true);
            },
            error: () => {
              this.epubSeriesInfoLoaded.set(true);
            }
          });
      }
    });

  }




  setupPersonTypeahead() {
    this.metadataService.getAllPeople().pipe(takeUntilDestroyed(this.destroyRef)).subscribe(people => {
      const settings: Partial<Record<PersonRole, TypeaheadConfig<Person>>> = {};

      for (const role of allPeopleRoles) {
        const field = personFields[role];
        const personSettings = this.typeaheadSettingsFactory.forPerson({id: field.id, role});
        const preset = this.formGroup.metadata[field.model]().value();

        if (preset.length > 0) {
          personSettings.savedData = people.filter(p => preset.some(x => x.id === p.id));
          this.formGroup.metadata[field.model]().value.set(personSettings.savedData);
        }

        settings[role] = personSettings;
      }

      this.peopleSettings.set(settings);
    });
  }

  close() {
    if (this.coverImageReset) {
      this.modal.close(modalSaved(this.series(), true));
    } else {
      this.modal.dismiss();
    }
  }

  toggleVolume(id: number) {
    this.expandedVolumes.update(s => {
      const next = new Set(s);
      if (!next.delete(id)) {
        next.add(id);
      }
      return next;
    });
  }

  updateWeblinks(items: Array<string>) {
    this.formGroup.metadata.webLinks().value.set(items.map(s => s.replaceAll(',', '%2C')).join(','));
  }


  async save() {
    const metadata = this.metadata();
    if (metadata === null) return;

    const {epubSeriesName, epubVolumeIndex, ...model} = this.formModel();
    const singleChap = this.isSingleBookSeries() ? this.allSeriesChapters()[0]?.chapter : null;
    const trimmedEpubSeries = epubSeriesName.trim();
    const trimmedEpubVol = epubVolumeIndex.trim();
    const singleBookEpubChanged = Boolean(
      singleChap && this.epubWriteEnabled() && (
        trimmedEpubSeries !== this.initialEpubSeriesName ||
        (trimmedEpubSeries !== '' && trimmedEpubVol !== this.initialEpubVolumeIndex)
      )
    );

    // If the user renamed the series but has a locked (custom) sort name, offer to align it.
    // When the sort name is unlocked the backend reseeds it from the new name automatically.
    const nameChanged = !singleBookEpubChanged && (this.formGroup.name().dirty() ?? false);
    if (nameChanged && this.series().sortNameLocked && model.sortName !== model.name) {
      if (await this.confirmService.confirm(translate('edit-series-modal.align-sort-name'))) {
        model.sortName = model.name;
        this.formGroup.sortName().value.set(model.name);
      }
    }

    const originalSeriesId = this.series().id;
    const seriesPayload = {
      ...this.series(),
      ...model,
      ...(singleBookEpubChanged ? {name: this.series().name} : {}),
      metadataProviderOverride: model.metadataProviderOverride === '' ? null : parseInt(model.metadataProviderOverride, 10) as MetadataProvider
    };
    writeFieldLocks(seriesPayload, this.locks);

    const metadataPayload: SeriesMetadata = {
      ...metadata,
      ...model.metadata,
      releaseYear: parseInt(model.metadata.releaseYear, 10) || 0,
    };
    writeFieldLocks(metadataPayload, this.metadataLocks);
    writeNamedLocks(metadataPayload, this.personLocks);

    this.saveNestedComponents.emit();

    // updateSeries runs first so a name collision (400) short-circuits the chain before metadata is written
    this.seriesService.updateSeries(seriesPayload).pipe(
      switchMap(series => series.id !== originalSeriesId
        ? of(series)
        : this.seriesService.updateMetadata(metadataPayload).pipe(map(() => series))),
      switchMap(series => this.coverImageDirty && series.id === originalSeriesId
        ? this.uploadService.updateSeriesCoverImage(originalSeriesId, this.selectedCover, true).pipe(map(() => series))
        : of(series)),
      switchMap(series => singleBookEpubChanged && singleChap
        ? this.chapterService.updateEpubSeries(singleChap.id, trimmedEpubSeries, trimmedEpubVol).pipe(map(() => series))
        : of(series))
    ).subscribe((c) => {
      if (singleBookEpubChanged || c.id !== originalSeriesId) {
        this.toastr.info(translate('edit-chapter-modal.epub-regroup-queued'));
      }
      this.series.set(c);
      const needsCoverUpdate = this.coverImageDirty || this.coverImageReset;
      this.modal.close(modalSaved(this.series(), needsCoverUpdate));
    });
  }

  splitChapterOut(chapterId: number) {
    if (this.splitInProgressChapterId() !== null) return;
    this.splitInProgressChapterId.set(chapterId);
    this.chapterService.updateEpubSeries(chapterId, '', '').subscribe({
      next: (regrouped) => {
        this.splitInProgressChapterId.set(null);
        if (regrouped) {
          this.toastr.info(translate('edit-chapter-modal.epub-regroup-queued'));
          this.seriesVolumes.update(vols => vols
            .map(v => ({...v, chapters: v.chapters.filter(c => c.id !== chapterId)}))
            .filter(v => v.chapters.length > 0));
        }
      },
      error: () => {
        this.splitInProgressChapterId.set(null);
      }
    });
  }

  enableEpubWriteNow() {
    if (this.isEnablingEpubWrite()) return;
    this.isEnablingEpubWrite.set(true);
    this.chapterService.enableEpubWrite(this.series().libraryId)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (ok) => {
          this.isEnablingEpubWrite.set(false);
          if (ok) {
            this.epubWriteEnabled.set(true);
            this.toastr.success(translate('edit-series-modal.epub-write-enabled-toast'));
          }
        },
        error: () => {
          this.isEnablingEpubWrite.set(false);
        }
      });
  }

  toggleBatchMergePanel() {
    this.showBatchMergePanel.update(v => !v);
  }

  toggleCandidateSelection(seriesId: number) {
    this.selectedMergeSeriesIds.update(prev => {
      const next = new Set(prev);
      if (!next.delete(seriesId)) {
        next.add(seriesId);
      }
      return next;
    });
  }

  selectAllFilteredCandidates() {
    const visible = this.filteredMergeCandidates();
    this.selectedMergeSeriesIds.update(prev => {
      const next = new Set(prev);
      for (const item of visible) {
        next.add(item.seriesId);
      }
      return next;
    });
  }

  clearSelectedCandidates() {
    this.selectedMergeSeriesIds.set(new Set());
  }

  executeBatchMerge() {
    if (this.isBatchMerging()) return;
    const targetName = this.batchTargetSeriesName().trim();
    if (!targetName) {
      this.toastr.warning(translate('edit-series-modal.batch-merge-name-required'));
      return;
    }

    const selected = Array.from(this.selectedMergeSeriesIds());
    if (selected.length === 0) {
      this.toastr.warning(translate('edit-series-modal.batch-merge-select-required'));
      return;
    }

    const allIds = [this.series().id, ...selected];
    this.isBatchMerging.set(true);
    this.chapterService.batchMergeSeries(this.series().libraryId, targetName, allIds)
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: () => {
          this.isBatchMerging.set(false);
          this.toastr.info(translate('edit-chapter-modal.epub-regroup-queued'));
          this.modal.close(modalSaved(this.series(), false));
        },
        error: (err) => {
          this.isBatchMerging.set(false);
          const msg = typeof err?.error === 'string' && err.error ? err.error : translate('edit-series-modal.batch-merge-failed');
          this.toastr.error(msg);
        }
      });
  }


  updateTags(tags: Tag[]) {
    this.formGroup.metadata.tags().value.set(tags);
  }

  updateGenres(genres: Genre[]) {
    this.formGroup.metadata.genres().value.set(genres);
  }

  updatePerson(persons: Person[], role: PersonRole) {
    const field = personFields[role];
    this.formGroup.metadata[field.model]().value.set(persons);
    this.personLocks[field.lock].set(true);
  }

  updateLanguage(language: Array<Language>) {
    if (language.length === 0) {
      this.formGroup.metadata.language().value.set('');
      return;
    }
    this.formGroup.metadata.language().value.set(language[0].isoCode);
  }

  handleCoverChanged(event: { isDirty: boolean; fileName: string }) {
    this.coverImageDirty = event.isDirty;
    this.selectedCover = event.fileName;
  }

  handleReset() {
    this.coverImageReset = true;
    this.locks.coverImage.set(false);
  }

  async runTask(action: ActionItem<Series>) {
    action.callback(action,  this.series());
  }

  formatVolumeName(volume: Volume) {
    if (volume.minNumber === LooseLeafOrDefaultNumber) {
      return translate('edit-series-modal.loose-leaf-volume');
    } else if (volume.minNumber === SpecialVolumeNumber) {
      return translate('edit-series-modal.specials-volume');
    }
    return translate('edit-series-modal.volume-num', {num: volume.name});
  }

  changeTab(tab?: Tabs) {
    if (!tab) return;
    this.activeTabId.set(tab);
  }

  get MetadataProvidersEnumOptions(): EnumOption<MetadataProvider | null>[] {
    const options: EnumOption<MetadataProvider | null>[] = AllMetadataProviders.map(p => ({value: p}));
    options.push({value: null});

    return options;
  }

  protected readonly LooseLeafOrDefaultNumber = LooseLeafOrDefaultNumber;
  protected readonly MangaFormat = MangaFormat;
  protected readonly Tabs = Tabs;
  protected readonly PersonRole = PersonRole;
  protected readonly Action = Action;
  protected readonly parseInt = parseInt;
  protected readonly AllMetadataProviders = AllMetadataProviders;
  protected readonly LibraryType = LibraryType;
}
