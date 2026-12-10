import { HttpErrorResponse } from '@angular/common/http';
import { describeRequestError } from './dashboard-errors';

describe('Dashboard error messages', () => {
  it.each([
    [400, 'rejected the upload'],
    [404, 'Development API route'],
    [409, 'different file'],
    [413, 'configured Bronze upload limit'],
    [415, 'CSV or JSON'],
    [500, 'failed on the local API'],
    [502, 'could not reach the local API'],
    [0, 'could not reach the local API'],
  ])('maps HTTP %s to local wording without displaying server details', (status, message) => {
    const failure = describeRequestError(new HttpErrorResponse({
      status,
      error: { title: 'private-path.example', detail: 'private credentials', traceId: '0123-api-4567' },
    }), 'upload');
    expect(failure.message).toContain(message);
    expect(failure.traceId).toBe('0123-api-4567');
    expect(JSON.stringify(failure)).not.toContain('private');
  });

  it('handles a non-JSON proxy response and ignores unsafe trace or activity fields', () => {
    const proxyFailure = describeRequestError(new HttpErrorResponse({
      status: 502, error: '<html>private proxy log</html>',
    }), 'pipeline');
    expect(proxyFailure.message).toContain('could not reach the local API');
    expect(JSON.stringify(proxyFailure)).not.toContain('private proxy log');

    const rejected = describeRequestError(new HttpErrorResponse({
      status: 500, error: { traceId: '<script>', activityType: 'private-path' },
    }), 'pipeline');
    expect(rejected.traceId).toBeUndefined();
    expect(rejected.activity).toBeUndefined();
  });
});
