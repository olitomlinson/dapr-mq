import * as grpc from "@grpc/grpc-js";
import * as protoLoader from "@grpc/proto-loader";
import { fileURLToPath } from "node:url";
import path from "node:path";

// Copied from server/src/DaprMQ.ApiServer/Protos/daprmq.proto (the single source of truth) by
// scripts/sync-proto.mjs, so the published package carries it.
const PROTO_PATH = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../../proto/daprmq.proto");

export interface ConsumeSessionStartMessage {
  queueId: string;
  sessionId?: string;
  leaseSeconds: number;
  prefetchCount: number;
  sessionIdleTimeoutSeconds?: number;
  resumeToken?: string;
  heldLockIds?: string[];
}

export interface ConsumeSessionRequestMessage {
  start?: ConsumeSessionStartMessage;
  stopping?: { runningLockIds: string[] };
  ack?: { lockId: string };
  deadLetter?: { lockId: string };
  nack?: { lockId: string };
}

export interface SessionAssignedMessage {
  sessionId: string;
  leaseExpiresAt: number;
  resumeToken: string;
}

/** Proto3 optional fields: absent, not 0, when unset. */
/**
 * The payload: `body` names the oneof field set, "payload" (text) or "payloadRaw"; unset for a
 * claim token, which sets objectClaimToken and payloadSize instead.
 */
export interface PayloadTokenFields {
  body?: "payload" | "payloadRaw";
  payload?: string;
  payloadRaw?: Uint8Array;
  objectClaimToken: string;
  payloadSize: number;
  payloadIsText?: boolean;
  contentType: string;
}

export interface ExpiryFields {
  expiryAt?: number;
  expiryTtlSeconds?: number;
  originalExpiryTtlSeconds?: number;
  /** A proto map: {} when the item has none (defaults: true), undefined only from a fake. */
  applicationProperties?: Record<string, string>;
}

export interface SessionDeliveredMessage extends ExpiryFields, PayloadTokenFields {
  lockId: string;
  priority: number;
  lockExpiresAt: number;
}

export interface SessionErrorMessage {
  errorCode: string;
  message: string;
  /** Set when this rejects the settlement of that item; the stream carries on. */
  lockId?: string;
}

export interface SessionLostMessage {
  message: string;
}

export interface SessionDrainedMessage {
  sessionId: string;
}

export interface ConsumeSessionResponseMessage {
  payload: "sessionAssigned" | "delivered" | "error" | "sessionLost" | "sessionDrained" | "draining";
  sessionAssigned?: SessionAssignedMessage;
  delivered?: SessionDeliveredMessage;
  error?: SessionErrorMessage;
  sessionLost?: SessionLostMessage;
  sessionDrained?: SessionDrainedMessage;
  draining?: Record<string, never>;
}

export interface ConsumeStartMessage {
  queueId: string;
  prefetchCount: number;
  lockTtlSeconds: number;
  allowCompetingConsumers: boolean;
  lockRenewal?: "RENEW_DELIVERED" | "RENEW_STARTED";
  maxRenewalSeconds?: number;
  heldLocks?: { lockId: string; startedSecondsAgo?: number }[];
}

export interface ConsumeRequestMessage {
  start?: ConsumeStartMessage;
  started?: { lockIds: string[] };
  stopping?: { runningLockIds: string[] };
  ack?: { lockId: string };
  nack?: { lockId: string };
  deadLetter?: { lockId: string };
}

export interface ConsumeDeliveredMessage extends ExpiryFields, PayloadTokenFields {
  lockId: string;
  priority: number;
  lockExpiresAt: number;
  deliveryCount: number;
}

export interface ConsumeResponseMessage {
  payload: "delivered" | "settleFailed" | "error" | "lockLost" | "draining";
  delivered?: ConsumeDeliveredMessage;
  settleFailed?: { lockId: string; errorCode: string; message: string };
  lockLost?: { lockId: string; reason: string };
  draining?: Record<string, never>;
  error?: { errorCode: string; message: string };
}

export interface DaprMQGrpcClient extends grpc.Client {
  consumeSession(): grpc.ClientDuplexStream<ConsumeSessionRequestMessage, ConsumeSessionResponseMessage>;
  consume(): grpc.ClientDuplexStream<ConsumeRequestMessage, ConsumeResponseMessage>;
}

interface DaprMQGrpcPackage {
  daprmq: {
    DaprMQ: new (address: string, credentials: grpc.ChannelCredentials, options?: grpc.ChannelOptions) => DaprMQGrpcClient;
  };
}

let cachedPackage: DaprMQGrpcPackage | undefined;

function loadPackage(): DaprMQGrpcPackage {
  if (!cachedPackage) {
    const packageDefinition = protoLoader.loadSync(PROTO_PATH, {
      keepCase: false,
      longs: Number,
      enums: String,
      defaults: true,
      oneofs: true,
    });
    cachedPackage = grpc.loadPackageDefinition(packageDefinition) as unknown as DaprMQGrpcPackage;
  }
  return cachedPackage;
}

export function createDaprMQGrpcClient(address: string, credentials: grpc.ChannelCredentials, options?: grpc.ChannelOptions): DaprMQGrpcClient {
  const { daprmq } = loadPackage();
  return new daprmq.DaprMQ(address, credentials, options);
}
