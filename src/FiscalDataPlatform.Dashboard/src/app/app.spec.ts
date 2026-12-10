import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { BronzeIngestion, GoldSnapshot, GoldSummary, PipelineExecution } from './api/dashboard-contracts';
import { App } from './app';

const bronzeUrl = '/api/bronze/ingestions';
const pipelineUrl = '/api/pipelines/bronze-silver-gold';

const summary: GoldSummary = {
  snapshotId: 'a'.repeat(64), goldRulesVersion: 'v1', silverRulesVersion: 'v1', sourceCount: 1,
};
const goldUrl = `/api/gold/snapshots/v1/${summary.snapshotId}`;

function metadata(id: string, originalFileName = 'invoices.csv'): BronzeIngestion {
  return { ingestionId: id, originalFileName, ingestedAtUtc: '2026-01-01T00:00:00Z',
    format: 'csv', sizeBytes: 120, sha256: 'b'.repeat(64) };
}

function snapshot(reference: GoldSummary): GoldSnapshot {
  return {
    summary: reference,
    aggregates: {
      snapshotId: reference.snapshotId,
      totalsByCurrency: [{ currency: 'EUR', invoiceCount: 1, netAmount: '100.00', vatAmount: '21.00', grossAmount: '121.00' }],
      byCustomer: [], byMonth: [], byVatRate: [], byCustomerMonthVatRate: [],
    },
    quality: {
      snapshotId: reference.snapshotId,
      quality: {
        sources: { selected: 1, completed: 1, documentRejected: 0 },
        silverRows: { total: 1, accepted: 1, duplicates: 0, rejected: 0 },
        rowRejectionReasons: [], documentRejectionReasons: [],
        goldDecisions: { included: 1, duplicates: 0, conflictCandidates: 0, conflictingIdentities: 0 },
      },
    },
  };
}

describe('Dashboard workflow', () => {
  let fixture: ComponentFixture<App>;
  let app: App;
  let http: HttpTestingController;
  let page: HTMLElement;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    fixture = TestBed.createComponent(App);
    app = fixture.componentInstance;
    page = fixture.nativeElement;
    http = TestBed.inject(HttpTestingController);
    fixture.detectChanges();
  });

  afterEach(() => http.verify());

  function addIngestion(id: string, filename = 'invoices.csv'): void {
    app.selectFile(new File(['synthetic'], filename));
    app.upload();
    http.expectOne(bronzeUrl).flush(metadata(id, filename), { status: 201, statusText: 'Created' });
  }

  function runSuccessful(
    reference = summary,
    disposition: 'published' | 'replayed' = 'published',
    businessStatus: 'completed' | 'document_rejected' = 'completed',
  ): void {
    app.run();
    const execution: PipelineExecution = {
      status: 'completed',
      correlationId: 'test-correlation',
      goldReference: reference,
      activities: [
        { name: 'silver:test', type: 'silver', status: 'completed', ingestionId: 'test',
          silverBusinessStatus: businessStatus, publicationDisposition: disposition },
        { name: 'gold', type: 'gold', status: 'completed', publicationDisposition: disposition },
      ],
    };
    http.expectOne(pipelineUrl).flush(execution);
  }

  function flushGold(reference = summary): void {
    const url = `/api/gold/snapshots/v1/${reference.snapshotId}`;
    const result = snapshot(reference);
    http.expectOne({ method: 'GET', url }).flush(result.summary);
    http.expectOne({ method: 'GET', url: `${url}/aggregates` }).flush(result.aggregates);
    http.expectOne({ method: 'GET', url: `${url}/quality` }).flush(result.quality);
  }

  it('blocks duplicate uploads, retries unchanged and upserts replayed metadata', () => {
    const file = new File(['[{}]'], 'copy.JSON');
    app.selectFile(file);
    app.upload();
    app.upload();
    fixture.detectChanges();
    expect(page.textContent).toContain('Uploading document');
    expect(page.querySelector<HTMLButtonElement>('button[type="submit"]')?.disabled).toBe(true);
    const first = http.expectOne(bronzeUrl);
    const key = first.request.headers.get('Idempotency-Key');
    first.error(new ProgressEvent('error'));
    fixture.detectChanges();
    expect(page.textContent).toContain('could not reach the local API');

    app.retryUpload();
    app.retryUpload();
    const retry = http.expectOne(bronzeUrl);
    expect(retry.request.body).toBe(first.request.body);
    expect(retry.request.headers.get('Idempotency-Key')).toBe(key);
    expect(retry.request.headers.get('X-Invoice-Filename')).toBe('copy.JSON');
    const ingestion = { ...metadata('first', file.name), format: 'json' };
    retry.flush(ingestion);
    expect(app.ingestions()).toEqual([ingestion]);

    app.upload();
    const newAttempt = http.expectOne(bronzeUrl);
    expect(newAttempt.request.headers.get('Idempotency-Key')).not.toBe(key);
    newAttempt.flush(ingestion);
    fixture.detectChanges();
    expect(page.querySelectorAll('app-upload-panel .entry')).toHaveLength(1);
    expect(page.textContent).toContain('first');
    expect(app.canUpload()).toBe(true);
  });

  it('rejects unsupported extensions before sending a request', () => {
    app.selectFile(new File(['hello'], 'invoices.txt'));
    app.upload();
    fixture.detectChanges();
    expect(page.querySelector('[role="alert"]')?.textContent).toContain('.csv or .json');
    expect(app.ingestions()).toEqual([]);
    http.expectNone(bronzeUrl);
  });

  it('guards empty, duplicate, unknown and excess selections and freezes the request order', () => {
    expect(app.canRun()).toBe(false);
    app.run();
    http.expectNone(pipelineUrl);

    for (let index = 0; index <= 100; index++) {
      addIngestion(`source-${index}`);
    }

    app.changeSelection('unknown', true);
    for (let index = 99; index >= 0; index--) {
      app.changeSelection(`source-${index}`, true);
    }
    app.changeSelection('source-99', true);
    app.changeSelection('source-100', true);
    expect(app.selectedIds()).toHaveLength(100);
    fixture.detectChanges();
    expect(page.querySelectorAll<HTMLInputElement>('input[type=checkbox]')[100].disabled).toBe(true);

    app.run();
    app.run();
    app.changeSelection('source-99', false);
    fixture.detectChanges();
    expect(page.textContent).toContain('Running the pipeline');
    expect(page.querySelector('fieldset')?.disabled).toBe(true);
    const run = http.expectOne(pipelineUrl);
    expect(run.request.body).toEqual({ ingestionIds: Array.from({ length: 100 }, (_, index) => `source-${99 - index}`) });
    run.flush({}, { status: 413, statusText: 'Content Too Large' });
    expect(app.canRun()).toBe(true);
  });

  it('renders recognized failures in HTTP 200 without requesting a Gold snapshot', () => {
    addIngestion('test');
    app.changeSelection('test', true);
    app.run();
    http.expectOne(pipelineUrl).flush({
      correlationId: 'test-correlation', status: 'failed',
      activities: [
        { name: 'silver:test', type: 'silver', status: 'failed', ingestionId: 'test', failureCode: 'silver_limit_exceeded' },
        { name: 'gold', type: 'gold', status: 'blocked' },
      ],
    });
    fixture.detectChanges();
    expect(page.textContent).toContain('Pipeline failed');
    expect(page.textContent).toContain('silver_limit_exceeded');
    expect(page.textContent).toContain('blocked');
    expect(page.textContent).toContain('test-correlation');
    expect(page.querySelector('.publication')).toBeNull();
    http.expectNone(request => request.url.startsWith('/api/gold'));
    expect(app.canRun()).toBe(true);
  });

  it('shows a recognized Gold failure after completed Silver without requesting a snapshot', () => {
    addIngestion('test');
    app.changeSelection('test', true);
    app.run();
    http.expectOne(pipelineUrl).flush({
      correlationId: 'test-correlation', status: 'failed',
      activities: [
        { name: 'silver:test', type: 'silver', status: 'completed', publicationDisposition: 'replayed' },
        { name: 'gold', type: 'gold', status: 'failed', failureCode: 'gold_limit_exceeded' },
      ],
    });
    fixture.detectChanges();
    expect(page.textContent).toContain('Pipeline failed');
    expect(page.textContent).toContain('gold_limit_exceeded');
    expect([...page.querySelectorAll('.publication')].map(element => element.textContent?.trim()))
      .toEqual(['replayed']);
    http.expectNone(request => request.url.startsWith('/api/gold'));
  });

  it('shows a completed document rejection and uses publication dispositions on replay', () => {
    addIngestion('test');
    app.changeSelection('test', true);
    runSuccessful(summary, 'published', 'document_rejected');
    fixture.detectChanges();
    expect(page.textContent).toContain('Document rejected');
    expect(page.textContent).toContain('Loading Gold snapshot');
    expect([...page.querySelectorAll('.publication')].map(element => element.textContent?.trim()))
      .toEqual(['published', 'published']);
    expect(app.canRun()).toBe(false);
    app.run();
    http.expectNone(pipelineUrl);
    flushGold();
    fixture.detectChanges();
    expect(page.textContent).toContain('121.00');
    expect(app.canRun()).toBe(true);
    runSuccessful(summary, 'replayed', 'document_rejected');
    fixture.detectChanges();
    expect([...page.querySelectorAll('.publication')].map(element => element.textContent?.trim()))
      .toEqual(['replayed', 'replayed']);
    expect(page.textContent).toContain(summary.snapshotId);
    flushGold();
  });

  it('cancels the failed read batch and retries only the same snapshot', () => {
    addIngestion('test');
    app.changeSelection('test', true);
    runSuccessful();
    const lateSummary = http.expectOne(goldUrl);
    const lateQuality = http.expectOne(`${goldUrl}/quality`);
    http.expectOne(`${goldUrl}/aggregates`).flush('private proxy output', { status: 404, statusText: 'Not Found' });

    expect(lateSummary.cancelled).toBe(true);
    expect(lateQuality.cancelled).toBe(true);
    fixture.detectChanges();
    expect(page.textContent).toContain('Pipeline completed');
    expect(page.textContent).toContain(summary.snapshotId);
    expect(page.textContent).toContain('Retry snapshot read');
    expect(page.textContent).not.toContain('private proxy output');
    expect(app.goldLoading()).toBe(false);

    app.retryGold();
    app.retryGold();
    http.expectNone(pipelineUrl);
    flushGold();
    expect(app.snapshot()?.summary).toEqual(summary);
  });

  it('clears the previous view and rejects mismatched IDs when a newer run starts', () => {
    addIngestion('test');
    app.changeSelection('test', true);
    runSuccessful();
    flushGold();
    expect(app.snapshot()?.summary).toEqual(summary);

    const newer = { ...summary, snapshotId: 'c'.repeat(64) };
    runSuccessful(newer);
    expect(app.snapshot()).toBeNull();

    const expected = snapshot(newer);
    const newUrl = `/api/gold/snapshots/v1/${newer.snapshotId}`;
    http.expectOne(newUrl).flush(expected.summary);
    http.expectOne(`${newUrl}/aggregates`).flush(snapshot(summary).aggregates);
    http.expectOne(`${newUrl}/quality`).flush(expected.quality);
    expect(app.snapshot()).toBeNull();
    expect(app.goldError()?.message).toContain('inconsistent');
    expect(app.goldReference()).toEqual(newer);

    app.retryGold();
    flushGold(newer);
    expect(app.snapshot()?.summary).toEqual(newer);
  });

  it('renders the safe trace and activity for a pipeline HTTP 500 and clears pending state', () => {
    addIngestion('test');
    app.changeSelection('test', true);
    app.run();
    http.expectOne(pipelineUrl).flush(
      { traceId: 'request-trace', activityType: 'gold', detail: 'private connection string' },
      { status: 500, statusText: 'Internal Server Error' },
    );
    fixture.detectChanges();
    const alert = page.querySelector('[role="alert"]')?.textContent;
    expect(alert).toContain('request-trace');
    expect(alert).toContain('Activity: Gold');
    expect(alert).not.toContain('private connection string');
    expect(app.running()).toBe(false);
    expect(app.canRun()).toBe(true);
  });
});
