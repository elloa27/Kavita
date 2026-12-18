import {inject, Injectable} from '@angular/core';
import {environment} from "../../environments/environment";
import {HttpClient} from "@angular/common/http";
import {Chapter, ChapterEpubSeriesInfo} from "../_models/chapter";
import {ChapterDetailPlus} from "../_models/chapter-detail-plus";

@Injectable({
  providedIn: 'root'
})
export class ChapterService {
  private httpClient = inject(HttpClient);


  baseUrl = environment.apiUrl;

  getChapterMetadata(chapterId: number) {
    return this.httpClient.get<Chapter>(this.baseUrl + 'chapter?chapterId=' + chapterId);
  }

  getEpubSeriesInfo(chapterId: number) {
    return this.httpClient.get<ChapterEpubSeriesInfo>(this.baseUrl + 'chapter/epub-series-info?chapterId=' + chapterId);
  }

  updateEpubSeries(chapterId: number, seriesName: string, volumeIndex: string) {
    return this.httpClient.post<boolean>(this.baseUrl + 'chapter/update-epub-series', {chapterId, seriesName, volumeIndex});
  }

  enableEpubWrite(libraryId: number) {
    return this.httpClient.post<boolean>(this.baseUrl + 'chapter/enable-epub-write', {libraryId});
  }

  batchMergeSeries(libraryId: number, targetSeriesName: string, seriesIds: number[]) {
    return this.httpClient.post<number>(this.baseUrl + 'chapter/batch-merge-series', {
      libraryId,
      targetSeriesName,
      seriesIds
    });
  }

  deleteChapter(chapterId: number) {
    return this.httpClient.delete<boolean>(this.baseUrl + 'chapter?chapterId=' + chapterId);
  }

  deleteMultipleChapters(seriesId: number, chapterIds: Array<number>) {
    return this.httpClient.post<boolean>(this.baseUrl + `chapter/delete-multiple?seriesId=${seriesId}`, {chapterIds});
  }

  updateChapter(chapter: Chapter) {
    return this.httpClient.post<Chapter>(this.baseUrl + 'chapter/update', chapter);
  }

  chapterDetailPlus(seriesId: number, chapterId: number) {
    return this.httpClient.get<ChapterDetailPlus>(this.baseUrl + `chapter/chapter-detail-plus?chapterId=${chapterId}&seriesId=${seriesId}`);
  }

}
