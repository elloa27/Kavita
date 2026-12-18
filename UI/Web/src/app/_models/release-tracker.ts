export interface ExternalRssFeedConfig {
  id: string;
  name: string;
  url: string;
  enabled: boolean;
}

export interface ReleaseTrackerSettings {
  hasNlkApiKey: boolean;
  maskedNlkApiKey: string;
  includePaperBooks: boolean;
  rssFeeds: ExternalRssFeedConfig[];
}

export interface UpdateReleaseTrackerSettings {
  nlkApiKey?: string;
  keepExistingApiKey: boolean;
  includePaperBooks: boolean;
  rssFeeds: ExternalRssFeedConfig[];
}

export interface NlkTestResult {
  success: boolean;
  message: string;
  sampleTotalCount: number;
}

export type ReleaseVolumeStatus = 'owned' | 'missing' | 'new' | 'upcoming';

export interface ReleaseVolumeItem {
  volumeLabel: string;
  volumeNumber: number | null;
  isSideStory: boolean;
  title: string;
  author: string;
  publisher: string;
  isbn: string;
  publishDate: string;
  isEbook: boolean;
  isOwned: boolean;
  status: ReleaseVolumeStatus;
  ridiSearchUrl: string;
}

export interface RssMatchedItem {
  feedId: string;
  feedName: string;
  title: string;
  link: string;
  publishedAt: string;
  summary: string;
  matchedSeriesId: number | null;
  matchedSeriesName: string | null;
  matchedLibraryId: number | null;
  ridiSearchUrl: string;
}

export interface SeriesReleaseCheck {
  seriesId: number;
  libraryId: number;
  libraryName: string;
  seriesName: string;
  searchQuery: string;
  customQueryOverride: string;
  hasNlkApiKey: boolean;
  errorMessage?: string | null;
  ownedVolumeLabels: string[];
  maxOwnedVolume: number;
  latestPublishedVolume: number;
  missingCount: number;
  newCount: number;
  upcomingCount: number;
  items: ReleaseVolumeItem[];
  matchedRssItems: RssMatchedItem[];
  checkedAtUtc: string;
  seriesRidiSearchUrl: string;
}

export interface LibraryReleaseScanResult {
  hasNlkApiKey: boolean;
  scannedSeriesCount: number;
  seriesWithUpdatesCount: number;
  errorMessage?: string | null;
  seriesResults: SeriesReleaseCheck[];
}

export interface RssFeedResponse {
  configuredFeedCount: number;
  totalItems: number;
  matchedItemsCount: number;
  errors: string[];
  items: RssMatchedItem[];
}
