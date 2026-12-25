import { useState, useEffect } from 'react';
import type { QueuePayload } from '../types/queue';
import { validateQueuePayload } from '../utils/payloadValidation';
import styles from './EnqueueSection.module.css';

const API_BASE = import.meta.env.VITE_API_BASE_URL || 'http://localhost:8002';

interface EnqueueSectionProps {
  queueId: string;
  currentPayload: QueuePayload;
  isEnqueuing: boolean;
  lastEnqueueDeduplicated?: boolean;
  onEnqueue: (priority: number, payload: QueuePayload, idempotencyKey?: string, applicationProperties?: Record<string, string>) => void;
}

export const EnqueueSection = ({ queueId, currentPayload, isEnqueuing, lastEnqueueDeduplicated, onEnqueue }: EnqueueSectionProps) => {
  const [activeTab, setActiveTab] = useState<'simple' | 'curl'>('simple');
  const [priority, setPriority] = useState<number>(0);
  const [jsonText, setJsonText] = useState<string>('');
  const [validationError, setValidationError] = useState<string | null>(null);
  const [isValid, setIsValid] = useState(true);
  const [idempotencyKey, setIdempotencyKey] = useState<string>('');
  const [propertiesText, setPropertiesText] = useState<string>('');

  // Application properties: an optional JSON object of string values, e.g. {"tenant":"acme"}.
  const parseProperties = (): Record<string, string> | undefined | null => {
    if (!propertiesText.trim()) return undefined;
    try {
      const parsed: unknown = JSON.parse(propertiesText);
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)
        && Object.values(parsed).every(v => typeof v === 'string')) {
        return parsed as Record<string, string>;
      }
    } catch {
      // fall through
    }
    return null;
  };
  const properties = parseProperties();

  useEffect(() => {
    setJsonText(JSON.stringify(currentPayload, null, 2));
    setValidationError(null);
    setIsValid(true);
  }, [currentPayload]);

  const generateCurl = (queueId: string, payload: QueuePayload, priority: number): string => {
    const item: Record<string, unknown> = { payload: JSON.stringify(payload), priority };
    if (idempotencyKey) item.idempotencyKey = idempotencyKey;
    if (properties) item.applicationProperties = properties;
    const body = JSON.stringify({ items: [item] });
    return `curl -X POST '${API_BASE}/queue/${queueId}/enqueue' \\\n  -H 'Content-Type: application/json' \\\n  -d '${body}'`;
  };

  const copyToClipboard = async (text: string) => {
    await navigator.clipboard.writeText(text);
  };

  const incrementPriority = () => setPriority(p => p + 1);
  const decrementPriority = () => setPriority(p => Math.max(0, p - 1));
  const handlePriorityInput = (e: React.ChangeEvent<HTMLInputElement>) => {
    const value = parseInt(e.target.value, 10);
    if (!isNaN(value) && value >= 0) {
      setPriority(value);
    }
  };

  const handleJsonChange = (e: React.ChangeEvent<HTMLTextAreaElement>) => {
    const text = e.target.value;
    setJsonText(text);

    const result = validateQueuePayload(text);
    setIsValid(result.valid);
    setValidationError(result.error || null);
  };

  const handleEnqueue = () => {
    const result = validateQueuePayload(jsonText);
    if (result.valid && result.payload && properties !== null) {
      onEnqueue(priority, result.payload as unknown as QueuePayload, idempotencyKey || undefined, properties);
    }
  };

  const generateIdempotencyKey = () => setIdempotencyKey(crypto.randomUUID());

  const getPayloadForCurl = (): QueuePayload => {
    const result = validateQueuePayload(jsonText);
    return result.valid && result.payload ? (result.payload as unknown as QueuePayload) : currentPayload;
  };

  return (
    <div className="card">
      <h3>Enqueue</h3>

      <div className={styles.tabButtons}>
        <button
          className={activeTab === 'simple' ? styles.tabActive : styles.tab}
          onClick={() => setActiveTab('simple')}
        >
          Simple
        </button>
        <button
          className={activeTab === 'curl' ? styles.tabActive : styles.tab}
          onClick={() => setActiveTab('curl')}
        >
          CURL
        </button>
      </div>

      {activeTab === 'simple' && (
        <div>
          <textarea
            className={styles.jsonEditor}
            value={jsonText}
            onChange={handleJsonChange}
            disabled={isEnqueuing}
            spellCheck={false}
            rows={8}
          />
          {validationError && (
            <div className={styles.validationError}>{validationError}</div>
          )}

          <div className={styles.priorityControl}>
            <label>Priority:</label>
            <button onClick={decrementPriority} disabled={isEnqueuing}>-</button>
            <input
              type="number"
              value={priority}
              onChange={handlePriorityInput}
              min="0"
              disabled={isEnqueuing}
            />
            <button onClick={incrementPriority} disabled={isEnqueuing}>+</button>
          </div>

          <div className={styles.idempotencyControl}>
            <label>Idempotency Key:</label>
            <input
              type="text"
              value={idempotencyKey}
              onChange={(e) => setIdempotencyKey(e.target.value)}
              placeholder="optional - dedup within TTL window"
              disabled={isEnqueuing}
            />
            <button onClick={generateIdempotencyKey} disabled={isEnqueuing} title="Generate a UUID">
              Generate
            </button>
            {idempotencyKey && (
              <button onClick={() => setIdempotencyKey('')} disabled={isEnqueuing} title="Clear">
                ×
              </button>
            )}
          </div>

          <div className={styles.idempotencyControl}>
            <label>Properties:</label>
            <input
              type="text"
              value={propertiesText}
              onChange={(e) => setPropertiesText(e.target.value)}
              placeholder='optional - {"tenant":"acme"}'
              disabled={isEnqueuing}
            />
          </div>
          {properties === null && (
            <div className={styles.validationError}>Properties must be a JSON object of string values</div>
          )}

          <button
            className={styles.enqueueBtn}
            onClick={handleEnqueue}
            disabled={isEnqueuing || !isValid || properties === null}
          >
            {isEnqueuing ? 'Enqueuing...' : 'Enqueue'}
          </button>

          {lastEnqueueDeduplicated && (
            <div className={styles.dedupNotice}>
              This item was not enqueued — its idempotency key was already used within the TTL window.
            </div>
          )}
        </div>
      )}

      {activeTab === 'curl' && (
        <div className={styles.curlSection}>
          <pre>{generateCurl(queueId, getPayloadForCurl(), priority)}</pre>
          <button
            className={styles.copyBtn}
            onClick={() => copyToClipboard(generateCurl(queueId, getPayloadForCurl(), priority))}
          >
            Copy
          </button>
        </div>
      )}
    </div>
  );
};
