import type { DequeuedMessage } from '../types/queue';
import { PriorityBadge } from './PriorityBadge';
import { LockInfo } from './LockInfo';
import { API_BASE } from '../services/queueApi';
import { claimDownloadUrl, describePayload } from '../utils/queueHelpers';
import styles from './MessageItem.module.css';
import lockStyles from './LockInfo.module.css';

interface MessageItemProps {
  message: DequeuedMessage;
  onAcknowledge: () => void;
  onDeadLetter: () => void;
  onNack?: () => void;
}

export const MessageItem = ({ message, onAcknowledge, onDeadLetter, onNack }: MessageItemProps) => {
  const hasLockInfo = message.locked && message.lockId;
  const downloadUrl = claimDownloadUrl(API_BASE, message);

  return (
    <div className={styles.container}>
      <PriorityBadge priority={message.priority} />
      <pre className={hasLockInfo ? styles.preWithLock : ''}>
        {describePayload(message)}
      </pre>
      {message.applicationProperties && Object.keys(message.applicationProperties).length > 0 && (
        <pre title="Application properties">
          {JSON.stringify(message.applicationProperties, null, 2)}
        </pre>
      )}
      {downloadUrl && !hasLockInfo && (
        <div className={lockStyles.lockActions}>
          <a
            href={downloadUrl}
            title={downloadUrl}
            className={lockStyles.downloadBtn}
            download
          >
            ⬇ Download object
          </a>
        </div>
      )}
      {hasLockInfo && (
        <LockInfo
          message={message}
          onAcknowledge={onAcknowledge}
          onDeadLetter={onDeadLetter}
          onNack={onNack}
          downloadUrl={downloadUrl}
        />
      )}
    </div>
  );
};
