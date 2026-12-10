import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { finalize } from 'rxjs';
import { createUploadAttempt, DashboardApiService } from './api/dashboard-api.service';
import { BronzeIngestion, GoldSnapshot, GoldSummary, PipelineExecution, UploadAttempt } from './api/dashboard-contracts';
import { DashboardError, describeRequestError } from './api/dashboard-errors';
import { GoldPanel } from './gold/gold-panel';
import { PipelinePanel } from './pipeline/pipeline-panel';
import { UploadPanel } from './upload/upload-panel';

@Component({
  selector: 'app-root',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [UploadPanel, PipelinePanel, GoldPanel],
  templateUrl: './app.html',
})
export class App {
  private readonly api = inject(DashboardApiService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly ingestionById = signal(new Map<string, BronzeIngestion>());
  private readonly selectedFile = signal<File | null>(null);
  private readonly attempt = signal<UploadAttempt | null>(null);

  readonly selectionLimit = 100;
  readonly ingestions = computed(() => [...this.ingestionById().values()]);
  readonly selectedIds = signal<readonly string[]>([]);
  readonly uploading = signal(false);
  readonly uploadError = signal<DashboardError | null>(null);
  readonly uploadNotice = signal('');
  readonly canUpload = computed(() => this.selectedFile() !== null && !this.uploading());
  readonly canRetryUpload = computed(() => this.attempt() !== null && this.uploadError() !== null);

  readonly running = signal(false);
  readonly pipelineError = signal<DashboardError | null>(null);
  readonly execution = signal<PipelineExecution | null>(null);
  readonly goldLoading = signal(false);
  readonly goldError = signal<DashboardError | null>(null);
  readonly snapshot = signal<GoldSnapshot | null>(null);
  readonly goldReference = computed(() => {
    const execution = this.execution();
    return execution?.status === 'completed' ? execution.goldReference ?? null : null;
  });
  readonly canRun = computed(() => this.selectedIds().length > 0 && !this.running() && !this.goldLoading());

  selectFile(file: File | null): void {
    if (this.uploading()) {
      return;
    }

    this.attempt.set(null);
    this.uploadNotice.set('');
    const filename = file?.name.toLowerCase();
    if (filename && (filename.endsWith('.csv') || filename.endsWith('.json'))) {
      this.selectedFile.set(file);
      this.uploadError.set(null);
    } else {
      this.selectedFile.set(null);
      this.uploadError.set(file ? { message: 'Choose a file with a .csv or .json extension.' } : null);
    }
  }

  upload(): void {
    const file = this.selectedFile();
    if (!file || this.uploading()) {
      return;
    }

    this.sendUpload(createUploadAttempt(file));
  }

  retryUpload(): void {
    const attempt = this.attempt();
    if (attempt && this.canRetryUpload() && !this.uploading()) {
      this.sendUpload(attempt);
    }
  }

  changeSelection(id: string, selected: boolean): void {
    if (this.running() || !this.ingestionById().has(id)) {
      return;
    }

    const current = this.selectedIds();
    if (selected && current.length < this.selectionLimit && !current.includes(id)) {
      this.selectedIds.set([...current, id]);
    } else if (!selected) {
      this.selectedIds.set(current.filter(candidate => candidate !== id));
    }
  }

  run(): void {
    if (!this.canRun()) {
      return;
    }

    const ids = this.selectedIds();
    this.running.set(true);
    this.pipelineError.set(null);
    this.execution.set(null);
    this.snapshot.set(null);
    this.goldError.set(null);

    this.api.execute(ids).pipe(
      takeUntilDestroyed(this.destroyRef),
      finalize(() => this.running.set(false)),
    ).subscribe({
      next: execution => {
        this.execution.set(execution);
        const reference = this.goldReference();
        if (reference) {
          this.loadGold(reference);
        }
      },
      error: error => this.pipelineError.set(describeRequestError(error, 'pipeline')),
    });
  }

  retryGold(): void {
    const reference = this.goldReference();
    if (reference && this.goldError() && !this.goldLoading() && !this.running()) {
      this.loadGold(reference);
    }
  }

  private sendUpload(attempt: UploadAttempt): void {
    this.attempt.set(attempt);
    this.uploading.set(true);
    this.uploadError.set(null);
    this.uploadNotice.set('');
    this.api.upload(attempt).pipe(
      takeUntilDestroyed(this.destroyRef),
      finalize(() => this.uploading.set(false)),
    ).subscribe({
      next: ingestion => {
        const entries = new Map(this.ingestionById());
        entries.set(ingestion.ingestionId, ingestion);
        this.ingestionById.set(entries);
        this.attempt.set(null);
        this.uploadNotice.set('Document ready for selection.');
      },
      error: error => this.uploadError.set(describeRequestError(error, 'upload')),
    });
  }

  private loadGold(reference: GoldSummary): void {
    this.goldLoading.set(true);
    this.goldError.set(null);
    this.api.readGold(reference).pipe(
      takeUntilDestroyed(this.destroyRef),
      finalize(() => this.goldLoading.set(false)),
    ).subscribe({
      next: snapshot => {
        const matchingViews = [snapshot.summary, snapshot.aggregates, snapshot.quality]
          .every(view => view?.snapshotId === reference.snapshotId);
        if (matchingViews) {
          this.snapshot.set(snapshot);
        } else {
          this.goldError.set({ message: 'The API returned inconsistent Gold snapshot views. Retry the snapshot read.' });
        }
      },
      error: error => this.goldError.set(describeRequestError(error, 'gold')),
    });
  }
}
