import {inject, Injectable} from '@angular/core';
import {HttpClient, HttpParams} from '@angular/common/http';
import {environment} from '../../environments/environment';
import {
  LibraryReleaseScanResult,
  NlkTestResult,
  ReleaseTrackerSettings,
  RssFeedResponse,
  SeriesReleaseCheck,
  UpdateReleaseTrackerSettings
} from '../_models/release-tracker';

@Injectable({
  providedIn: 'root'
})
export class ReleaseTrackerService {
  private readonly http = inject(HttpClient);
  private readonly baseUrl = environment.apiUrl + 'release-tracker/';

  getSettings() {
    return this.http.get<ReleaseTrackerSettings>(this.baseUrl + 'settings');
  }

  updateSettings(dto: UpdateReleaseTrackerSettings) {
    return this.http.post<ReleaseTrackerSettings>(this.baseUrl + 'settings', dto);
  }

  testNlkKey(nlkApiKey?: string) {
    return this.http.post<NlkTestResult>(this.baseUrl + 'test-nlk', {nlkApiKey});
  }

  checkSeries(seriesId: number, forceRefresh = false) {
    const params = new HttpParams().set('forceRefresh', forceRefresh);
    return this.http.get<SeriesReleaseCheck>(this.baseUrl + `series/${seriesId}`, {params});
  }

  updateSeriesQuery(seriesId: number, searchQuery: string) {
    return this.http.post<SeriesReleaseCheck>(this.baseUrl + 'series-query', {seriesId, searchQuery});
  }

  scanLibraryReleases(libraryId: number | null = null, forceRefresh = false) {
    let params = new HttpParams().set('forceRefresh', forceRefresh);
    if (libraryId !== null && libraryId > 0) {
      params = params.set('libraryId', libraryId);
    }
    return this.http.get<LibraryReleaseScanResult>(this.baseUrl + 'scan', {params});
  }

  getRssFeedItems(onlyMatched = false, forceRefresh = false) {
    const params = new HttpParams()
      .set('onlyMatched', onlyMatched)
      .set('forceRefresh', forceRefresh);
    return this.http.get<RssFeedResponse>(this.baseUrl + 'rss', {params});
  }
}
