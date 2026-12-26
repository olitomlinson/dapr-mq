// Large payloads: streamed payloads and claim tokens (proposals/done/large-payload-offload.md).

/**
 * A payload read as it arrives, from `dequeueStream`, `openObject` or a delivery's `openPayload()`.
 * Read it once: `body` as a stream, or `bytes()`/`text()`/`json()`. `close()` releases a body you
 * don't read.
 */
export class PayloadStream {
  constructor(
    /** The payload, as it arrives. */
    readonly body: ReadableStream<Uint8Array>,
    /** The payload's media type, as given at enqueue. */
    readonly contentType: string | undefined,
    /** The payload's size in bytes; undefined if the server didn't say. */
    readonly length: number | undefined,
  ) {}

  /** The whole payload, held in memory. */
  async bytes(): Promise<Uint8Array> {
    return new Uint8Array(await new Response(this.body).arrayBuffer());
  }

  async text(): Promise<string> {
    return new TextDecoder().decode(await this.bytes());
  }

  async json(): Promise<unknown> {
    return JSON.parse(await this.text());
  }

  /** Releases the HTTP response without reading the rest. On a streamed item, this does not release its lock. */
  async close(): Promise<void> {
    if (!this.body.locked) {
      await this.body.cancel();
    }
  }
}

/**
 * One locked item from `dequeueStream`, its payload unread. The lock started when the call
 * returned: read the payload, then settle by `lockId`.
 */
export class StreamedItem extends PayloadStream {
  constructor(
    body: ReadableStream<Uint8Array>,
    contentType: string | undefined,
    length: number | undefined,
    readonly lockId: string,
    readonly priority: number,
    /** In Unix seconds. */
    readonly lockExpiresAt: number,
    /** 1 on a first delivery, 2 on the first redelivery, and so on. */
    readonly deliveryCount: number,
    /** When the message expires, in Unix seconds; undefined if it never does. */
    readonly expiryAt: number | undefined,
    /** The producer's application properties, from dequeue-stream's app-property-{key} headers. */
    readonly applicationProperties: Record<string, string> = {},
  ) {
    super(body, contentType, length);
  }
}

/** A locked queue has `locked` and no `item`; an empty one returns null instead of a result. */
export interface DequeueStreamResult {
  item?: StreamedItem;
  locked: boolean;
  message?: string;
}

/**
 * A delivered payload, in the form it was sent: `text` for text, `bytes` for bytes, with its
 * `contentType` (application/json by default). One too large to deliver inline (over 4 MiB by
 * default) has neither: `objectClaimToken` is set, with `payloadSize`. `openPayload()` reads it either way.
 */
export interface DeliveredPayload {
  /** The payload as text, when it was sent as text. */
  text?: string;
  /** The payload's raw bytes, when it was sent as bytes. */
  bytes?: Uint8Array;
  contentType: string;
  objectClaimToken?: string;
  /** With objectClaimToken: the payload's size in bytes. */
  payloadSize?: number;
  /** With objectClaimToken: whether the payload was sent as text rather than bytes. */
  payloadIsText?: boolean;
  /** The payload's bytes, whichever form it was sent in; empty for a claim token. */
  payload(): Uint8Array;
  /** The payload parsed as JSON, from either form. */
  decodeJson<T = unknown>(): T;
  /** The payload as a stream with its content type: fetched by its claim token, or the inline payload. */
  openPayload(signal?: AbortSignal): Promise<PayloadStream>;
}

export type OpenObject = (objectClaimToken: string, options?: { signal?: AbortSignal }) => Promise<PayloadStream>;

/** A delivery's payload: its inline text or bytes, or its claim token. */
export function deliveredPayload(
  fields: { text?: string; bytes?: Uint8Array; contentType?: string; objectClaimToken?: string; payloadSize?: number; payloadIsText?: boolean },
  openObject: OpenObject,
): DeliveredPayload {
  const objectClaimToken = fields.objectClaimToken || undefined;
  const contentType = fields.contentType || "application/json";
  const { text, bytes } = fields;
  const payload = () => bytes ?? (text !== undefined ? new TextEncoder().encode(text) : new Uint8Array());
  return {
    text,
    bytes,
    contentType,
    objectClaimToken,
    payloadSize: objectClaimToken ? fields.payloadSize : undefined,
    payloadIsText: objectClaimToken ? fields.payloadIsText === true : undefined,
    payload,
    decodeJson: <T>() => JSON.parse(text ?? new TextDecoder().decode(payload())) as T,
    openPayload: (signal?: AbortSignal) => {
      if (objectClaimToken) return openObject(objectClaimToken, { signal });
      const data = payload();
      return Promise.resolve(new PayloadStream(new Blob([data]).stream(), contentType, data.length));
    },
  };
}
