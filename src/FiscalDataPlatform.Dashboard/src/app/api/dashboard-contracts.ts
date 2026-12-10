export interface BronzeIngestion {
  ingestionId: string;
  originalFileName: string;
  ingestedAtUtc: string;
  format: 'csv' | 'json';
  sizeBytes: number;
  sha256: string;
}

export interface UploadAttempt {
  file: File;
  encodedFileName: string;
  key: string;
}

export interface PipelineRequest {
  ingestionIds: readonly string[];
}

export interface PipelineActivity {
  name: string;
  type: 'silver' | 'gold';
  status: 'completed' | 'failed' | 'blocked';
  ingestionId?: string;
  silverResultReference?: { ingestionId: string; rulesVersion: string };
  silverBusinessStatus?: 'completed' | 'document_rejected';
  failureCode?: string;
  publicationDisposition?: 'published' | 'replayed';
}

export interface PipelineExecution {
  correlationId: string;
  status: 'completed' | 'failed';
  activities: PipelineActivity[];
  goldReference?: GoldSummary;
}

export interface GoldSummary {
  snapshotId: string;
  goldRulesVersion: string;
  silverRulesVersion: string;
  sourceCount: number;
}

export interface CurrencyAggregate {
  currency: string;
  invoiceCount: number;
  netAmount: string;
  vatAmount: string;
  grossAmount: string;
}

export interface CustomerAggregate extends CurrencyAggregate {
  customerId: string;
}

export interface MonthAggregate extends CurrencyAggregate {
  month: string;
}

export interface RateAggregate extends CurrencyAggregate {
  vatRate: string | null;
}

export interface CombinedAggregate extends CustomerAggregate, MonthAggregate, RateAggregate {}

export interface GoldAggregates {
  snapshotId: string;
  totalsByCurrency: CurrencyAggregate[];
  byCustomer: CustomerAggregate[];
  byMonth: MonthAggregate[];
  byVatRate: RateAggregate[];
  byCustomerMonthVatRate: CombinedAggregate[];
}

export interface ReasonCount {
  code: string;
  count: number;
}

export interface GoldQuality {
  snapshotId: string;
  quality: {
    sources: { selected: number; completed: number; documentRejected: number };
    silverRows: { total: number; accepted: number; duplicates: number; rejected: number };
    rowRejectionReasons: ReasonCount[];
    documentRejectionReasons: ReasonCount[];
    goldDecisions: {
      included: number;
      duplicates: number;
      conflictCandidates: number;
      conflictingIdentities: number;
    };
  };
}

export interface GoldSnapshot {
  summary: GoldSummary;
  aggregates: GoldAggregates;
  quality: GoldQuality;
}
