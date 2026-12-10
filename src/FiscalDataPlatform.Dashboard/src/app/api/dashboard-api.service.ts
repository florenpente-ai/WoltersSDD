import { HttpClient } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { forkJoin, Observable, throwError } from 'rxjs';
import {
  BronzeIngestion,
  GoldAggregates,
  GoldQuality,
  GoldSnapshot,
  GoldSummary,
  PipelineExecution,
  PipelineRequest,
  UploadAttempt,
} from './dashboard-contracts';

@Injectable({ providedIn: 'root' })
export class DashboardApiService {
  private readonly http = inject(HttpClient);

  upload(attempt: UploadAttempt): Observable<BronzeIngestion> {
    return this.http.post<BronzeIngestion>('/api/bronze/ingestions', attempt.file, {
      headers: {
        'Content-Type': 'application/octet-stream',
        'X-Invoice-Filename': attempt.encodedFileName,
        'Idempotency-Key': attempt.key,
      },
    });
  }

  execute(ingestionIds: readonly string[]): Observable<PipelineExecution> {
    const body: PipelineRequest = { ingestionIds };
    return this.http.post<PipelineExecution>('/api/pipelines/bronze-silver-gold', body);
  }

  readGold(reference: GoldSummary): Observable<GoldSnapshot> {
    if (reference.goldRulesVersion !== 'v1' || !/^[a-f0-9]{64}$/.test(reference.snapshotId)) {
      return throwError(() => new Error('Invalid Gold snapshot reference'));
    }

    const url = `/api/gold/snapshots/v1/${reference.snapshotId}`;
    return forkJoin({
      summary: this.http.get<GoldSummary>(url),
      aggregates: this.http.get<GoldAggregates>(`${url}/aggregates`),
      quality: this.http.get<GoldQuality>(`${url}/quality`),
    });
  }
}

export function createUploadAttempt(file: File): UploadAttempt {
  const encodedFileName = encodeURIComponent(file.name).replace(/[!'()*]/g, character =>
    `%${character.charCodeAt(0).toString(16).toUpperCase()}`,
  );
  return { file, encodedFileName, key: crypto.randomUUID() };
}
