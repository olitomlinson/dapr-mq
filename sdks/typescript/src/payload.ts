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
 * How a buffered delivery carries a payload too large to deliver inline (over 4 MiB by default) or
 * one that isn't JSON: `item` is undefined and `objectClaimToken` is set. `openPayload()` reads it
 * either way.
 */
export interface PayloadReference {
  objectClaimToken?: string;
  /** With objectClaimToken: the payload's size in bytes. */
  payloadSize?: number;
  /** With objectClaimToken: the payload's media type. */
  contentType?: string;
  /** The payload as a stream: fetched by its claim token, or else the inline item's JSON. */
  openPayload(signal?: AbortSignal): Promise<PayloadStream>;
}

export type OpenObject = (objectClaimToken: string, options?: { signal?: AbortSignal }) => Promise<PayloadStream>;

/** An inline item's JSON, as a payload stream. */
export function jsonPayload(item: unknown): PayloadStream {
  const data = new TextEncoder().encode(JSON.stringify(item));
  return new PayloadStream(new Blob([data]).stream(), "application/json", data.length);
}

/** A delivery's payload fields: the token, size and content type when it came as a claim token. */
export function payloadReference(
  item: unknown,
  token: { objectClaimToken?: string; payloadSize?: number; contentType?: string },
  openObject: OpenObject,
): PayloadReference {
  const objectClaimToken = token.objectClaimToken || undefined;
  return {
    objectClaimToken,
    payloadSize: objectClaimToken ? token.payloadSize : undefined,
    contentType: objectClaimToken ? token.contentType || undefined : undefined,
    openPayload: (signal?: AbortSignal) => (objectClaimToken ? openObject(objectClaimToken, { signal }) : Promise.resolve(jsonPayload(item))),
  };
}
