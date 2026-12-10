import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { DashboardError } from './dashboard-errors';

@Component({
  selector: 'app-request-error',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (error(); as failure) {
      <div class="feedback feedback-error" role="alert">
        <p>{{ failure.message }}</p>
        @if (failure.activity) {
          <p>Activity: {{ failure.activity }}</p>
        }
        @if (failure.traceId) {
          <p>Trace ID <code>{{ failure.traceId }}</code></p>
        }
      </div>
    }
  `,
})
export class RequestError {
  readonly error = input.required<DashboardError | null>();
}
