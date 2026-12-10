import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { BronzeIngestion } from '../api/dashboard-contracts';
import { DashboardError } from '../api/dashboard-errors';
import { RequestError } from '../api/request-error';

@Component({
  selector: 'app-upload-panel',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, RequestError],
  templateUrl: './upload-panel.html',
})
export class UploadPanel {
  readonly ingestions = input.required<readonly BronzeIngestion[]>();
  readonly selectedIds = input.required<readonly string[]>();
  readonly selectionLocked = input.required<boolean>();
  readonly selectionLimit = input.required<number>();
  readonly uploading = input.required<boolean>();
  readonly canUpload = input.required<boolean>();
  readonly canRetry = input.required<boolean>();
  readonly error = input.required<DashboardError | null>();
  readonly notice = input.required<string>();

  readonly fileSelected = output<File | null>();
  readonly uploadRequested = output<void>();
  readonly retryRequested = output<void>();
  readonly selectionChanged = output<{ id: string; selected: boolean }>();

  selectFile(event: Event): void {
    const field = event.target as HTMLInputElement;
    this.fileSelected.emit(field.files?.item(0) ?? null);
  }

  changeSelection(id: string, event: Event): void {
    this.selectionChanged.emit({ id, selected: (event.target as HTMLInputElement).checked });
  }
}
