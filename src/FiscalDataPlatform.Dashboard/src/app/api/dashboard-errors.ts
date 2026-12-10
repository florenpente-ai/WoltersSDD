import { HttpErrorResponse } from '@angular/common/http';

export interface DashboardError {
  message: string;
  traceId?: string;
  activity?: 'Silver' | 'Gold';
}

type Operation = 'upload' | 'pipeline' | 'gold';

const operationName: Record<Operation, string> = {
  upload: 'Upload',
  pipeline: 'Pipeline request',
  gold: 'Gold snapshot read',
};

export function describeRequestError(error: unknown, operation: Operation): DashboardError {
  const action = operationName[operation];
  if (!(error instanceof HttpErrorResponse)) {
    return { message: `${action} could not be completed.` };
  }

  const body: unknown = error.error;
  const traceId = typeof body === 'object' && body !== null && 'traceId' in body &&
    typeof body.traceId === 'string' && /^[a-zA-Z0-9:_-]{1,128}$/.test(body.traceId)
    ? body.traceId
    : undefined;
  const activityType = typeof body === 'object' && body !== null && 'activityType' in body
    ? body.activityType
    : undefined;
  const activity = operation === 'pipeline' && error.status === 500
    ? activityType === 'silver' ? 'Silver' : activityType === 'gold' ? 'Gold' : undefined
    : undefined;

  return { message: messageForStatus(error.status, operation), traceId, activity };
}

function messageForStatus(status: number, operation: Operation): string {
  const action = operationName[operation];

  switch (status) {
    case 0:
    case 502:
    case 503:
    case 504:
      return `${action} could not reach the local API. Check that the Development API is running, then retry.`;
    case 400:
      return operation === 'upload'
        ? 'The API rejected the upload. Check the filename and file, then try again.'
        : `${action} was invalid. Check the selection or snapshot reference and try again.`;
    case 404:
      return operation === 'gold'
        ? 'The Gold snapshot or the local API route is unavailable.'
        : `${action} could not find the local Development API route.`;
    case 409:
      return 'This upload key already belongs to a different file. Select the file again to start a new upload.';
    case 413:
      return operation === 'upload'
        ? 'The file exceeds the configured Bronze upload limit. Choose a smaller file.'
        : `${action} exceeds the supported request limit.`;
    case 415:
      return 'The API accepts CSV or JSON files as a binary upload.';
    case 500:
      return `${action} failed on the local API. Check the API logs and retry.`;
    default:
      return `${action} received an unexpected response from the local API.`;
  }
}
