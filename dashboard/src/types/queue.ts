// API request/response types matching the DaprMQ API

/**
 * A delivered payload in the form it was sent: `payload` (text) or `payloadBase64` (bytes), with its
 * `contentType`. One over the inline delivery cap has neither: `objectClaimToken` and `payloadSize` are set.
 */
export interface PayloadFields {
  payload?: string;
  payloadBase64?: string;
  contentType?: string;
  objectClaimToken?: string;
  payloadSize?: number;
}

export interface EnqueueItem {
  payload?: string;
  payloadBase64?: string;
  contentType?: string;
  priority: number;
  idempotencyKey?: string;
  applicationProperties?: Record<string, string>;
}

export interface EnqueueRequest {
  items: EnqueueItem[];
}

export interface EnqueueResponse {
  success: boolean;
  message: string;
  itemsEnqueued: number;
  itemsDeduplicated?: number;
}

export interface DequeueResponseItem extends PayloadFields {
  priority?: number;
  lockId?: string;
  lockExpiresAt?: number;
  applicationProperties?: Record<string, string>;
}

export interface DequeueResponse {
  items: DequeueResponseItem[];
  locked?: boolean;
  message?: string;
}

export interface DequeueLockedResponseItem extends PayloadFields {
  priority: number;
  lockId: string;
  lockExpiresAt: number;
  applicationProperties?: Record<string, string>;
}

export interface DequeueLockedResponse {
  items: DequeueLockedResponseItem[];
  locked?: boolean;
  message?: string;
}

export interface AcknowledgeRequest {
  lockId: string;
}

export interface DeadLetterRequest {
  lockId: string;
}

export interface DeadLetterResponse {
  dlqId: string;
}

export interface NackRequest {
  lockId: string;
}

export interface NackResponse {
  success: boolean;
  message: string;
  deadLettered: boolean;
  deliveryCount: number;
  dlqId?: string;
}

// UI state types
export interface DequeuedMessage extends PayloadFields {
  priority?: number;
  applicationProperties?: Record<string, string>;
  locked?: boolean;
  lockId?: string;
  lockExpiresAt?: number;
  acknowledged?: boolean;
  deadLettered?: boolean;
  dlqId?: string;
  nacked?: boolean;
  deliveryCount?: number;
}

export interface ApiError {
  status: number | string;
  data: unknown;
}

// Utility types
export interface QueuePayload {
  userId: number;
  action: string;
  timestamp: string;
}

// HTTP Sink types
export interface RegisterSinkRequest {
  url: string;
  maxConcurrency: number;
  lockTtlSeconds: number;
  pollingIntervalSeconds: number;
}

export interface RegisterSinkResponse {
  sinkActorId: string;
}

export interface SinkConfig {
  url: string;
  maxConcurrency: number;
  lockTtlSeconds: number;
  pollingIntervalSeconds: number;
}

// WireMock types
export interface WiremockRequestItem extends PayloadFields {
  priority?: number;
  lockId?: string;
  lockExpiresAt?: number;
}

export interface WiremockRequest {
  id: string;
  request: {
    method: string;
    url: string;
    body: string;
    bodyAsBase64?: string;
    loggedDateString: string;
    headers: Record<string, string | string[]>;
  };
  response: {
    status: number;
    body: string;
  };
  parsedItems?: WiremockRequestItem[]; // Parsed from request body when available
}

export interface WiremockAdminResponse {
  requests: WiremockRequest[];
  meta: {
    total: number;
  };
}
