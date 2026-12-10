import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { createUploadAttempt, DashboardApiService } from './dashboard-api.service';
import { BronzeIngestion } from './dashboard-contracts';

describe('DashboardApiService', () => {
  let api: DashboardApiService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    api = TestBed.inject(DashboardApiService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it.each([
    { name: "réport (1)!.CSV", header: 'r%C3%A9port%20%281%29%21.CSV', format: 'csv', status: 201 },
    { name: 'invoices.json', header: 'invoices.json', format: 'json', status: 200 },
  ] as const)('sends the original binary file and upload headers for $name', example => {
    const bytes = new Uint8Array([0xef, 0xbb, 0xbf, 10, 0xff]);
    const file = new File([bytes], example.name, { type: 'text/plain' });
    const attempt = createUploadAttempt(file);
    const metadata: BronzeIngestion = {
      ingestionId: 'a'.repeat(64),
      originalFileName: example.name,
      format: example.format,
      ingestedAtUtc: '2026-01-10T00:00:00Z',
      sha256: 'b'.repeat(64),
      sizeBytes: bytes.length,
    };

    let result: BronzeIngestion | undefined;
    api.upload(attempt).subscribe(ingestion => result = ingestion);

    const pending = http.expectOne({ method: 'POST', url: '/api/bronze/ingestions' });
    const { request } = pending;
    expect(request.body).toBe(file);
    expect(request.serializeBody()).toBe(file);
    expect(request.headers.get('Content-Type')).toBe('application/octet-stream');
    expect(request.headers.get('X-Invoice-Filename')).toBe(example.header);
    expect(request.headers.get('Idempotency-Key')).toMatch(/^[a-f0-9]{8}-[a-f0-9]{4}-4[a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12}$/);

    pending.flush(metadata, { status: example.status, statusText: example.status === 201 ? 'Created' : 'OK' });
    expect(result).toEqual(metadata);
  });

  it('sends only ingestionIds in the original selection order', () => {
    api.execute(['second', 'first']).subscribe();
    const request = http.expectOne({ method: 'POST', url: '/api/pipelines/bronze-silver-gold' });
    expect(request.request.serializeBody()).toBe('{"ingestionIds":["second","first"]}');
    expect(request.request.detectContentTypeHeader()).toBe('application/json');
    request.flush({ status: 'failed', activities: [], correlationId: 'pipeline-trace' });
  });
});
