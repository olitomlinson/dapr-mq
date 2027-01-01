// What QueueConsumer and SessionQueueConsumer share for moving to another stream.

export function sleep(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    const abort = () => {
      clearTimeout(timer);
      reject(new DOMException("Aborted", "AbortError"));
    };
    const timer = setTimeout(() => {
      signal.removeEventListener("abort", abort);
      resolve();
    }, ms);
    if (signal.aborted) {
      abort();
    } else {
      signal.addEventListener("abort", abort, { once: true });
    }
  });
}

/**
 * How long a dead connection can go unnoticed, with margin: two 10-second keepalive waits. Anything
 * written before that was received.
 */
export const BREAK_NOTICED_WITHIN_MS = 30_000;
export const STREAM_WORKED_AFTER_MS = 10_000;
export const MAX_RECONNECT_JITTER_MS = 500;
/** Held locks, or a session's lease, are running out, with as little as 10 seconds left when the stream breaks. */
export const MAX_BACKOFF_HOLDING_LOCKS_MS = 5_000;
/** The server's limit, for a session's lease too. */
export const MAX_LOCK_TTL_MS = 300_000;
