import { TestBed } from '@angular/core/testing';
import { GoldSnapshot } from '../api/dashboard-contracts';
import { GoldPanel } from './gold-panel';

const eur = { currency: 'EUR', invoiceCount: 1, netAmount: '150.00', vatAmount: '31.50', grossAmount: '181.50' };
const usd = { currency: 'USD', invoiceCount: 1, netAmount: '25.00', vatAmount: '0.00', grossAmount: '25.00' };
const snapshot: GoldSnapshot = {
  summary: { snapshotId: 'snapshot-id', goldRulesVersion: 'v1', silverRulesVersion: 'v1', sourceCount: 3 },
  aggregates: {
    snapshotId: 'snapshot-id',
    totalsByCurrency: [eur, usd],
    byCustomer: [{ ...eur, customerId: 'E-CUSTOMER' }, { ...usd, customerId: 'U-CUSTOMER' }],
    byMonth: [{ ...eur, month: '2025-12' }, { ...usd, month: '2026-01' }],
    byVatRate: [{ ...eur, vatRate: null }, { ...usd, vatRate: '0.00' }],
    byCustomerMonthVatRate: [
      { ...eur, customerId: 'E-CUSTOMER', month: '2025-12', vatRate: null },
      { ...usd, customerId: 'U-CUSTOMER', month: '2026-01', vatRate: '0.00' },
    ],
  },
  quality: {
    snapshotId: 'snapshot-id',
    quality: {
      sources: { selected: 3, completed: 2, documentRejected: 1 },
      silverRows: { total: 10, accepted: 4, duplicates: 2, rejected: 4 },
      rowRejectionReasons: [{ code: 'total_mismatch', count: 4 }],
      documentRejectionReasons: [{ code: 'invalid_json', count: 1 }],
      goldDecisions: { included: 2, duplicates: 2, conflictCandidates: 0, conflictingIdentities: 0 },
    },
  },
};

function render(result: GoldSnapshot) {
  const fixture = TestBed.createComponent(GoldPanel);
  fixture.componentRef.setInput('loading', false);
  fixture.componentRef.setInput('error', null);
  fixture.componentRef.setInput('snapshot', result);
  fixture.componentRef.setInput('reference', result.summary);
  fixture.detectChanges();
  const page: HTMLElement = fixture.nativeElement;
  return { fixture, page };
}

describe('Gold panel', () => {
  it('renders decimal values and separates currencies in every fiscal view', () => {
    const { fixture, page } = render(snapshot);
    const select = page.querySelector<HTMLSelectElement>('#fiscal-breakdown')!;
    const totals = page.querySelector('table[aria-label="Totals by currency"]')!;
    expect(totals.querySelectorAll('tbody tr')).toHaveLength(2);
    expect(totals.textContent).toContain('181.50');
    expect(totals.textContent).toContain('25.00');
    expect(totals.textContent).not.toContain('206.50');

    for (const option of [...select.options].slice(1)) {
      select.value = option.value;
      select.dispatchEvent(new Event('change'));
      fixture.detectChanges();
      const table = page.querySelector(`table[aria-label="${option.text}"]`)!;
      expect([...table.querySelectorAll('tbody th')].map(header => header.textContent)).toEqual(['EUR', 'USD']);
    }
    expect(page.textContent).toContain('0.00%');
    expect(page.textContent).toContain('Undefined');
    expect(page.textContent).toContain('2025-12');
    expect(page.textContent).toContain('U-CUSTOMER');
  });

  it('renders quality counts and reasons when a snapshot has no eligible invoices', () => {
    const { page } = render({ ...snapshot, aggregates: { ...snapshot.aggregates, totalsByCurrency: [] } });
    expect(page.textContent).toContain('No eligible invoices');
    expect(page.textContent).toContain('total_mismatch');
    expect(page.textContent).toContain('invalid_json');
    expect(page.querySelector('[aria-labelledby="quality-silver"] dd:nth-of-type(3)')?.textContent).toBe('2');
    expect(page.querySelector('[aria-labelledby="quality-sources"] dd:nth-of-type(3)')?.textContent).toBe('1');
    expect(page.querySelector('[aria-labelledby="quality-gold"] dd')?.textContent).toBe('2');
  });
});
