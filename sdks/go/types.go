package daprmq

import (
	"encoding/json"
	"math"
	"net/http"
	"time"

	"google.golang.org/grpc"
)

// Priority lanes. Lower numbers are dequeued first; 2 and above are lower-priority lanes.
const (
	PriorityFastLane = 0
	PriorityNormal   = 1
)

// Ptr returns a pointer to v, for optional fields such as [EnqueueItem.Priority].
func Ptr[T any](v T) *T { return &v }

// ClientOptions configures [NewClient]. A nil *ClientOptions uses the defaults.
type ClientOptions struct {
	// HTTPClient sends the REST calls. Default: one with a 100 s per-attempt limit (the
	// server's own per-call limit), so neither side gives up on a call the other is still running.
	HTTPClient *http.Client
	// GRPCDialOptions are applied after the default plaintext credentials, so pass
	// grpc.WithTransportCredentials to use TLS.
	GRPCDialOptions []grpc.DialOption
	Retry           RetryOptions
}

// NoRetries, as [RetryOptions.Timeout], turns client retries off: each call makes one attempt.
// (A zero Timeout can't mean "off" in Go, since it is also what an unset field holds.)
const NoRetries time.Duration = -1

// RetryOptions controls how calls ride out a DaprMQ that can't serve them yet
// (sdks/testing/RETRIES_AND_READINESS.md). The zero value is the default behaviour.
type RetryOptions struct {
	// Timeout is how long one call may keep retrying a DaprMQ that can't serve it; it is also sent
	// to the server as its retry window. It never cuts short a call that was delivered.
	// 0 means the default, 30 s. [NoRetries] turns client retries off.
	Timeout time.Duration
	// AutoIdempotencyKeys gives each enqueued item without an IdempotencyKey a fresh random one,
	// so an enqueue whose outcome is unknown is retried safely. Costs the server one extra state
	// write per item.
	AutoIdempotencyKeys bool

	// Tuning, normally left alone (0 = default). No attempt starts with less than
	// MinAttemptWindow (6 s) of Timeout left, since the server takes about 5 s to report it can't
	// serve. Backoff starts at InitialBackoff (100 ms) and doubles up to MaxBackoff (2 s), with
	// full jitter.
	MinAttemptWindow time.Duration
	InitialBackoff   time.Duration
	MaxBackoff       time.Duration
}

// EnqueueItem is one item to enqueue.
type EnqueueItem struct {
	// Text is the payload as text, sent as is. Set exactly one of Text and Bytes: each is delivered
	// back in the same form. [JSONItem] builds a JSON item.
	Text string
	// Bytes is the payload as raw bytes (base64 on the HTTP wire, raw on gRPC).
	Bytes []byte
	// ContentType is the payload's media type, at most 255 characters; "" means application/json.
	ContentType string
	// Priority defaults to PriorityNormal (1). Use Ptr(PriorityFastLane) for the fast lane.
	Priority *int
	// IdempotencyKey, when set and the queue has de-duplication on, makes a repeat of this item
	// within the server's window a no-op (counted in ItemsDeduplicated).
	IdempotencyKey string
	// SessionID routes the item to that session of the queue. Every item in one Enqueue call must
	// have the same SessionID (or none); the server rejects a call that mixes them.
	SessionID string
	// ExpiryTTL is the message's time to live, sent in whole seconds (rounded up). Zero uses the
	// server's default (one year unless configured). The server rejects values below its minimum
	// (10 minutes by default) or over 10 years. An item still queued past its expiry is never delivered.
	ExpiryTTL time.Duration
	// DeliverAt, when set, delivers the item no sooner than that time. If any item in a call has a
	// future DeliverAt, the whole call is scheduled and its other items are delivered about a second
	// later. The item's expiry then counts from DeliverAt.
	DeliverAt time.Time
	// ApplicationProperties are string key/value pairs stored and delivered with the item. Keys are
	// case-insensitive HTTP header names; the server rejects more than 64, or more than 64 KiB in all.
	ApplicationProperties map[string]string
}

// JSONItem is an item whose payload is v marshalled to JSON, as application/json. Set the other
// fields on the result.
func JSONItem(v any) (EnqueueItem, error) {
	text, err := json.Marshal(v)
	if err != nil {
		return EnqueueItem{}, err
	}
	return EnqueueItem{Text: string(text)}, nil
}

// MessageExpiry is a delivered message's expiry, embedded in every delivered type. Zero values mean
// none: an item with no expiry, or one that was never dead-lettered.
type MessageExpiry struct {
	// ExpiryAt is when the message expires.
	ExpiryAt time.Time
	// ExpiryTTL is the time to live ExpiryAt was computed from.
	ExpiryTTL time.Duration
	// OriginalExpiryTTL is set on items from a dead-letter queue: the producer's time to live,
	// before dead-lettering replaced it with the dead-letter period.
	OriginalExpiryTTL time.Duration
}

func messageExpiry(expiryAt *float64, expiryTTLSeconds, originalExpiryTTLSeconds *int32) MessageExpiry {
	var e MessageExpiry
	if expiryAt != nil {
		e.ExpiryAt = unixSeconds(*expiryAt)
	}
	if expiryTTLSeconds != nil {
		e.ExpiryTTL = time.Duration(*expiryTTLSeconds) * time.Second
	}
	if originalExpiryTTLSeconds != nil {
		e.OriginalExpiryTTL = time.Duration(*originalExpiryTTLSeconds) * time.Second
	}
	return e
}

// EnqueueOptions is reserved for future options; pass nil.
type EnqueueOptions struct{}

type EnqueueResult struct {
	Success           bool
	Message           string
	ItemsEnqueued     int
	ItemsDeduplicated int
	// ItemsScheduled counts items scheduled for later delivery (0 when the call took the immediate path).
	ItemsScheduled int
	// ScheduleIDs has one id per item when the call was scheduled, nil otherwise. Pass one to
	// [Client.CancelScheduled] to cancel that item before it is delivered.
	ScheduleIDs []string
}

// PublishOptions is reserved for future options; pass nil.
type PublishOptions struct{}

// PublishResult describes an accepted publish. A scheduled publish (any item with a future
// DeliverAt) has no PublishID or Sequence yet, only ScheduleIDs, one per item.
type PublishResult struct {
	PublishID   string
	Sequence    int64
	ScheduleIDs []string
}

// SubscribeOptions configures [Client.Subscribe]. A nil value uses the defaults.
type SubscribeOptions struct {
	// DedupEnabled turns idempotency-key de-duplication on for the subscriber's queue.
	// Unset uses the server default.
	DedupEnabled *bool
}

type SubscribeResult struct {
	// QueueID is the subscriber's queue.
	QueueID string
}

// DequeueLockedOptions configures [Client.DequeueLocked]. A nil value uses the defaults.
type DequeueLockedOptions struct {
	// Count is the most items to return (1-1000). Default 1.
	Count int
	// LockTTL is how long the locks last, in whole seconds (rounded up). Default 30 s.
	LockTTL time.Duration
	// LeaseID is required on a leased session queue.
	LeaseID string
	// AllowCompetingConsumers lets each caller hold its own locks. By default a queue serves one
	// lock at a time and further locked dequeues come back Locked.
	AllowCompetingConsumers bool
}

type DequeueLockedItem struct {
	Priority      int
	LockID        string
	LockExpiresAt time.Time
	// DeliveryCount is how many times the item has been delivered, counting this delivery (1 on the first).
	DeliveryCount int
	MessageExpiry
	// Body is the payload: Text or Bytes, or a claim token when it is too large to deliver inline.
	Body
	// ApplicationProperties are the producer's string key/value pairs, delivered with the item; nil when none.
	ApplicationProperties map[string]string
}

// DequeueLockedResult holds the dequeued items. An empty queue has no items and Locked false;
// a queue whose lock is held by another consumer has Locked true.
type DequeueLockedResult struct {
	Items   []DequeueLockedItem
	Locked  bool
	Message string
}

// LockOptions configures calls that act on a lock. A nil value uses the defaults.
type LockOptions struct {
	// LeaseID is required on a leased session queue.
	LeaseID string
}

// AcknowledgeOutcome is the outcome of one lock in [Client.AcknowledgeBatch].
type AcknowledgeOutcome string

const (
	// AcknowledgeOutcomeAcknowledged: settled by this call.
	AcknowledgeOutcomeAcknowledged AcknowledgeOutcome = "ACKNOWLEDGED"
	// AcknowledgeOutcomeLockNotFound: no such lock - never existed, or already settled. After the
	// client retried a batch whose outcome was unknown, this can mean the earlier attempt settled it.
	AcknowledgeOutcomeLockNotFound AcknowledgeOutcome = "LOCK_NOT_FOUND"
	// AcknowledgeOutcomeLockExpired: plain queue only; the lock's TTL passed, so the item is
	// returning to the queue.
	AcknowledgeOutcomeLockExpired AcknowledgeOutcome = "LOCK_EXPIRED"
	// AcknowledgeOutcomeInvalidLockID: empty lock id.
	AcknowledgeOutcomeInvalidLockID AcknowledgeOutcome = "INVALID_LOCK_ID"
)

type LockAcknowledgeResult struct {
	LockID  string
	Outcome AcknowledgeOutcome
}

type AcknowledgeBatchResult struct {
	ItemsAcknowledged int
	// Results has one entry per requested lock, in request order.
	Results []LockAcknowledgeResult
}

type NackResult struct {
	// DeadLettered is true if the nack exceeded the server's max delivery count, so the item was
	// dead-lettered instead.
	DeadLettered  bool
	DeliveryCount int
	DLQID         string
}

// AcceptSessionOptions configures [Client.AcceptSession]. A nil value uses the defaults.
type AcceptSessionOptions struct {
	// SessionID claims that session. Empty claims any available one.
	SessionID string
	// LeaseDuration in whole seconds (1-300, rounded up). Default 30 s.
	LeaseDuration time.Duration
}

// RenewSessionLeaseOptions configures [Client.RenewSessionLease]. A nil value uses the defaults.
type RenewSessionLeaseOptions struct {
	// Additional lease time in whole seconds (rounded up). Default 30 s.
	Additional time.Duration
}

type SessionLease struct {
	SessionID      string
	LeaseID        string
	LeaseExpiresAt time.Time
}

// ConsumeSessionOptions configures [Client.ConsumeSession]. A nil value uses the defaults.
type ConsumeSessionOptions struct {
	// SessionID claims that session. Empty claims any available one.
	SessionID string
	// LeaseDuration in whole seconds (1-300, rounded up). The server renews it for as long as the
	// stream stays open. Default 30 s.
	LeaseDuration time.Duration
	// PrefetchCount is how many delivered but unsettled items to keep in flight. Default 1. Above
	// 1, a Nack can reorder the session: items already in flight are delivered before it comes back.
	PrefetchCount int
	// SessionIdleTimeout ends the stream (io.EOF) once no message has arrived for this long,
	// releasing the session. Default: the lease duration.
	SessionIdleTimeout time.Duration
	// ResumeToken, with SessionID, carries on with a session claimed by a stream that broke, or ended
	// because its server was shutting down (see [SessionStream.Drained]): both come from that stream's
	// OnAssigned. The server keeps the session for it until its lease runs out, after which Receive
	// returns CodeSessionLost. If the session can't be reached, it returns a gRPC Unavailable error: try again.
	ResumeToken string
	// HeldDeliveries, with ResumeToken, are the earlier stream's deliveries still held, or settled without
	// knowing that the settlement arrived (at most 1000). Receive returns them again first, to settle on this
	// stream. The server returns the session's other items to their positions, without counting a delivery.
	HeldDeliveries []*SessionDelivery
	// OnAssigned, if set, is called from Receive when the session is claimed or resumed. The token is
	// for ResumeToken, and stays the same however often the session is resumed.
	OnAssigned func(sessionID, resumeToken string)
	// OnSettleFailed, if set, is called from Receive when the server rejects an Ack, Nack or DeadLetter.
	// The stream carries on. CodeLockNotFound after resuming means it was already settled.
	OnSettleFailed func(lockID string, err error)
}

// ConsumeOptions configures [Client.Consume]. A nil value uses the defaults.
type ConsumeOptions struct {
	// PrefetchCount is how many delivered but unsettled items to keep in flight (1-1000). Default 1.
	// Above 1, a Nack can reorder the queue: items already in flight are delivered before it comes back.
	PrefetchCount int
	// LockTTL in whole seconds (1-300, rounded up). The server renews each delivered item's lock
	// until it is settled, so this only bounds how long an item stays locked after this client
	// disappears without closing the stream. Default 30 s.
	LockTTL time.Duration
	// AllowCompetingConsumers lets this stream hold locks while other consumers hold theirs. By
	// default the queue serves one lock holder at a time.
	AllowCompetingConsumers bool
	// OnSettleFailed, if set, is called from Receive when the server rejects an Ack, Nack or
	// DeadLetter (for example CodeLockNotFound once the lock was lost). The stream carries on.
	OnSettleFailed func(lockID string, err error)
	// RenewOnlyStarted renews only the locks of items reported started with [QueueDelivery.Started],
	// as Azure Service Bus renews only messages a handler is processing. A delivered item never
	// reported started runs out its lock and returns to the queue, counting as a delivery. By default
	// the server renews every delivered item's lock until it is settled.
	RenewOnlyStarted bool
	// MaxAutoLockRenewalDuration, with RenewOnlyStarted, is how long after an item is reported started
	// the server stops renewing its lock, so a stuck handler can't hold it forever. Sent in whole
	// seconds, rounded up. Default no limit.
	MaxAutoLockRenewalDuration time.Duration
	// OnLockLost, if set, is called from Receive when an unsettled item's lock is lost. The reason is
	// RENEWAL_LIMIT, NOT_STARTED, LOCK_NOT_FOUND or LOCK_EXPIRED. The item may be delivered again, and
	// settling this delivery will fail. The stream carries on.
	OnLockLost func(lockID, reason string)
	// HeldLocks are unsettled deliveries from a stream that broke, or ended because its server was
	// shutting down, to reclaim (at most 1000). The server leaves their locks to run until they expire;
	// closing a stream returns its items at once instead. Receive returns them again first,
	// and they are settled through those new deliveries. One whose lock is
	// already gone comes back through OnLockLost.
	HeldLocks []HeldLock
}

// HeldLock is a delivery held from a stream that ended.
type HeldLock struct {
	Delivery *QueueDelivery
	// StartedAt is when a handler started it (zero if none has), which MaxAutoLockRenewalDuration
	// still counts from.
	StartedAt time.Time
}

// WaitForReadyOptions configures [Client.WaitForReady]. A nil value uses the defaults.
type WaitForReadyOptions struct {
	// Service is the gRPC health service to watch. Default [OperationsHealthService]; use
	// "daprmq.DaprMQ" to wait only for this server instance.
	Service string
}

// wholeSeconds rounds d up to whole seconds, or returns def when d is zero or less.
func wholeSeconds(d time.Duration, def int) int {
	if d <= 0 {
		return def
	}
	return int((d + time.Second - 1) / time.Second)
}

func unixSeconds(f float64) time.Time {
	sec := math.Floor(f)
	return time.Unix(int64(sec), int64(math.Round((f-sec)*1e9)))
}
