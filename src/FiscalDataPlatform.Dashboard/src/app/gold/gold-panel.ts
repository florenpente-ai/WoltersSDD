import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { CombinedAggregate, CurrencyAggregate, GoldSnapshot, GoldSummary } from '../api/dashboard-contracts';
import { DashboardError } from '../api/dashboard-errors';
import { RequestError } from '../api/request-error';

const breakdowns = [
  { key: 'byCustomer', label: 'Customer', customer: true, month: false, vat: false },
  { key: 'byMonth', label: 'Issue month', customer: false, month: true, vat: false },
  { key: 'byVatRate', label: 'Effective VAT rate', customer: false, month: false, vat: true },
  { key: 'byCustomerMonthVatRate', label: 'Customer, month and VAT', customer: true, month: true, vat: true },
] as const;

interface FiscalTable {
  label: string;
  rows: readonly (CurrencyAggregate & Partial<CombinedAggregate>)[];
  customer: boolean;
  month: boolean;
  vat: boolean;
}

@Component({
  selector: 'app-gold-panel',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RequestError],
  templateUrl: './gold-panel.html',
})
export class GoldPanel {
  readonly reference = input.required<GoldSummary | null>();
  readonly snapshot = input.required<GoldSnapshot | null>();
  readonly loading = input.required<boolean>();
  readonly error = input.required<DashboardError | null>();
  readonly retryRequested = output<void>();
  readonly breakdowns = breakdowns;

  protected readonly chosenBreakdown = signal('');
  readonly breakdown = computed<FiscalTable | undefined>(() => {
    const view = breakdowns.find(candidate => candidate.key === this.chosenBreakdown());
    const snapshot = this.snapshot();
    return view && snapshot ? { ...view, rows: snapshot.aggregates[view.key] } : undefined;
  });

  selectBreakdown(event: Event): void {
    this.chosenBreakdown.set((event.target as HTMLSelectElement).value);
  }
}
