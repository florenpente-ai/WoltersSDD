import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { PipelineExecution } from '../api/dashboard-contracts';
import { DashboardError } from '../api/dashboard-errors';
import { RequestError } from '../api/request-error';

const activityFailures = new Map([
  ['bronze_ingestion_not_found', 'The selected Bronze ingestion is unavailable.'],
  ['bronze_integrity_mismatch', 'The Bronze file did not pass the integrity check.'],
  ['silver_limit_exceeded', 'The file exceeds a Silver processing limit.'],
  ['silver_result_not_found', 'A required committed Silver result is unavailable.'],
  ['gold_limit_exceeded', 'The selection exceeds a Gold processing limit.'],
]);

@Component({
  selector: 'app-pipeline-panel',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RequestError],
  templateUrl: './pipeline-panel.html',
})
export class PipelinePanel {
  readonly execution = input.required<PipelineExecution | null>();
  readonly canRun = input.required<boolean>();
  readonly running = input.required<boolean>();
  readonly error = input.required<DashboardError | null>();
  readonly runRequested = output<void>();

  failureMessage(code: string | undefined): string {
    return activityFailures.get(code ?? '') ?? 'The API reported an activity failure.';
  }

  knownFailureCode(code: string | undefined): string | undefined {
    return code && activityFailures.has(code) ? code : undefined;
  }
}
