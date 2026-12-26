import type { PayloadFields, QueuePayload } from '../types/queue';

export const generateQueueId = (): string => {
  const chars = 'abcdefghijklmnopqrstuvwxyz0123456789';
  let id = 'queue-';
  for (let i = 0; i < 6; i++) {
    id += chars[Math.floor(Math.random() * chars.length)];
  }
  return id;
};

export const generatePayload = (): QueuePayload => ({
  userId: Math.floor(Math.random() * 9000) + 1000,
  action: ['login', 'logout', 'purchase', 'signup'][Math.floor(Math.random() * 4)],
  timestamp: new Date().toISOString(),
});

export const getPriorityClassName = (priority?: number): string => {
  if (priority === 0) return 'priority0';
  if (priority === 1) return 'priority1';
  if (priority === 2) return 'priority2';
  return 'priorityDefault';
};

export const isDeadLetterQueue = (queueId: string): boolean => {
  return queueId.endsWith('-deadletter');
};

export const validateQueueId = (id: string): { valid: boolean; error?: string } => {
  if (!id || id.trim().length === 0) {
    return { valid: false, error: 'Queue ID cannot be empty' };
  }
  if (id.length > 64) {
    return { valid: false, error: 'Queue ID must be 64 characters or less' };
  }
  if (!/^[a-zA-Z0-9_-]+$/.test(id)) {
    return { valid: false, error: 'Queue ID can only contain letters, numbers, hyphens, and underscores' };
  }
  return { valid: true };
};

export const updateQueueIdInUrl = (queueId: string): void => {
  const url = new URL(window.location.href);
  url.searchParams.set('queue_name', queueId);
  window.history.pushState({}, '', url.toString());
};

const truncateToken = (token: string): string => `${token.slice(0, 24)}…`;

const isJsonType = (contentType?: string): boolean => {
  const media = (contentType ?? 'application/json').split(';')[0].trim().toLowerCase();
  return media === 'application/json' || media.endsWith('+json');
};

const formatSize = (bytes: number): string =>
  bytes < 1024 ? `${bytes} B` : bytes < 1024 * 1024 ? `${(bytes / 1024).toFixed(1)} KiB` : `${(bytes / 1024 / 1024).toFixed(1)} MiB`;

/** Bytes encoded as base64, as the wire carries them. */
const base64Length = (base64: string): number =>
  Math.floor((base64.length * 3) / 4) - (base64.endsWith('==') ? 2 : base64.endsWith('=') ? 1 : 0);

/**
 * A delivered payload for display: text as is (JSON pretty-printed), bytes as their content type and
 * size, and a claim token as its content type, size and a truncated token.
 */
export const describePayload = (fields: PayloadFields): string => {
  const contentType = fields.contentType ?? 'application/json';
  if (fields.objectClaimToken) {
    const size = fields.payloadSize !== undefined ? ` · ${formatSize(fields.payloadSize)}` : '';
    return `${contentType}${size} · claim token ${truncateToken(fields.objectClaimToken)}`;
  }
  if (fields.payloadBase64 !== undefined) {
    return `${contentType} · ${formatSize(base64Length(fields.payloadBase64))} (bytes)`;
  }
  if (fields.payload === undefined) return '';
  if (isJsonType(contentType)) {
    try {
      return JSON.stringify(JSON.parse(fields.payload), null, 2);
    } catch {
      // not valid JSON: show it as sent
    }
  }
  return fields.payload;
};

/** The download URL for a payload delivered as a claim token, else undefined. */
export const claimDownloadUrl = (apiBase: string, fields: PayloadFields): string | undefined =>
  fields.objectClaimToken ? `${apiBase}/object/${fields.objectClaimToken}` : undefined;

/** Truncates every objectClaimToken, recursing into arrays/objects for display of arbitrary parsed JSON (e.g. a raw request body containing a batch of items). */
export const truncateClaimTokensDeep = (value: unknown): unknown => {
  if (Array.isArray(value)) {
    return value.map(truncateClaimTokensDeep);
  }
  if (typeof value === 'object' && value !== null) {
    return Object.fromEntries(
      Object.entries(value).map(([key, val]) =>
        [key, key === 'objectClaimToken' && typeof val === 'string' ? truncateToken(val) : truncateClaimTokensDeep(val)])
    );
  }
  return value;
};
