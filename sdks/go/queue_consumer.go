package daprmq

import (
	"context"
	"errors"
	"io"
	"math/rand/v2"
	"slices"
	"sync"
	"time"
)

// QueueHandler handles one message from a plain queue. Returning nil acks it; returning an error
// applies [QueueConsumerOptions.OnHandlerError]. ctx is cancelled if the message's lock is lost, which
// [QueueMessage.LockLostReason] then explains, or when Stop gives up waiting for running handlers
// (DrainTimeout). Use context.WithoutCancel(ctx) for cleanup that must still run.
type QueueHandler func(ctx context.Context, msg QueueMessage) error

// QueueMessage is one message handed to a [QueueHandler].
type QueueMessage struct {
	QueueID  string
	LockID   string
	Priority int
	// DeliveryCount is 1 on a first delivery, 2 on the first redelivery, and so on.
	DeliveryCount int
	MessageExpiry
	// Body is the payload: Text or Bytes, or a claim token when it is too large to deliver inline.
	Body
	// ApplicationProperties are the producer's string key/value pairs, delivered with the item; nil when none.
	ApplicationProperties map[string]string

	lostReason func() string
}

// LockLostReason is why the message's lock was lost, or "" while it is held. Once it is set, the
// handler's context is cancelled too: the message may already be with another consumer, and this
// delivery won't be settled. RENEWAL_LIMIT means the handler ran past
// [QueueConsumerOptions.MaxAutoLockRenewalDuration], and STREAM_LOST that the consumer couldn't
// reconnect within [QueueConsumerOptions.LockTTL].
func (m QueueMessage) LockLostReason() string {
	if m.lostReason == nil {
		return ""
	}
	return m.lostReason()
}

// QueueHandlerFailureAction is what a [QueueConsumer] does when its handler returns an error.
type QueueHandlerFailureAction int

const (
	// NackQueueMessage returns the message to its original position for redelivery (the default).
	// It counts toward the server's max delivery count, past which it is dead-lettered.
	NackQueueMessage QueueHandlerFailureAction = iota
	// DeadLetterQueueMessage moves the message to "{queueID}-deadletter".
	DeadLetterQueueMessage
)

// QueueConsumerOptions configures a [QueueConsumer]. Zero fields use the defaults.
type QueueConsumerOptions struct {
	// MaxActiveMessages is how many delivered but unsettled messages the server keeps in flight to
	// this consumer: the stream's PrefetchCount (1-1000). Messages over MaxConcurrentHandlers wait
	// locked, and one still waiting after LockTTL returns to the queue, counting as a delivery.
	// Default MaxConcurrentHandlers, so nothing waits, or 100 when handlers are unlimited.
	MaxActiveMessages int
	// MaxConcurrentHandlers is how many handlers run at once. Default 0: unlimited, which
	// MaxActiveMessages bounds.
	MaxConcurrentHandlers int
	// LockTTL is passed to the stream; the server renews each lock while its handler runs. It is also
	// how long the consumer has to reconnect after a break before its locks expire. Default 30 s.
	LockTTL time.Duration
	// MaxAutoLockRenewalDuration is how long the server keeps renewing a message's lock after its
	// handler starts. A handler still running past it loses the lock, and its ctx is cancelled.
	// Default 5 minutes; negative means no limit.
	MaxAutoLockRenewalDuration time.Duration
	// AllowCompetingConsumers lets replicas share the queue, each holding its own locks. Default
	// true; set it with Ptr(false) to make this the queue's only lock holder.
	AllowCompetingConsumers *bool
	// StrictOrder handles messages one at a time in queue order, including after a nack: it forces
	// a window of 1, one handler, and no competing consumers.
	StrictOrder bool
	// OnHandlerError defaults to NackQueueMessage.
	OnHandlerError QueueHandlerFailureAction
	// MaxRetriableErrorsPerSec paces nacks after handler errors, so a failing handler doesn't spin.
	// Default 10; negative means unpaced.
	MaxRetriableErrorsPerSec float64
	// MinBackoff and MaxBackoff bound the wait between failed attempts to connect, which doubles each
	// time (at most 5 s while the consumer holds messages). A stream that was working and breaks is
	// reopened at once. Defaults 1 s and 60 s.
	MinBackoff time.Duration
	MaxBackoff time.Duration
	// DrainTimeout is how long Stop waits for running handlers before cancelling them. Default 30 s.
	DrainTimeout time.Duration
}

// QueueConsumer runs a handler over a plain queue's [Client.Consume] stream: success acks the
// message, and an error nacks or dead-letters it. If the stream breaks, or its server shuts down,
// handlers carry on: the consumer opens another, reclaims their locks, and settles their messages there.
type QueueConsumer struct {
	client  *Client
	queueID string
	handler QueueHandler
	options QueueConsumerOptions
	stream  ConsumeOptions

	// sleep is a test seam for the reconnect backoff and nack pacing.
	sleep func(ctx context.Context, d time.Duration) error

	paceMu   sync.Mutex
	epoch    time.Time
	nextNack time.Duration

	mu         sync.Mutex
	started    bool
	stopCtx    context.Context // cancelled when stopping begins
	beginStop  context.CancelFunc
	handlerCtx context.Context // cancelled when draining gives up
	hardStop   context.CancelFunc
	running    sync.WaitGroup
	stopOnce   sync.Once
	done       chan struct{}
	stopErr    error

	doneCtx context.Context // cancelled when stopping is over: closes the stream
	finish  context.CancelFunc

	// Guards everything below, which outlives any one stream.
	stateMu  sync.Mutex
	held     map[string]*consumed // delivered and not yet settled, by lock id: running, or in waiting
	waiting  []*consumed          // for a handler, in order
	settled  []*consumed          // oldest first, until the server must have received it
	handling int
}

// NewQueueConsumer creates a consumer; call Start to begin consuming.
func NewQueueConsumer(client *Client, queueID string, handler QueueHandler, options *QueueConsumerOptions) *QueueConsumer {
	o := QueueConsumerOptions{}
	if options != nil {
		o = *options
	}
	if o.MaxActiveMessages <= 0 {
		o.MaxActiveMessages = 100
		if o.MaxConcurrentHandlers > 0 {
			o.MaxActiveMessages = o.MaxConcurrentHandlers
		}
	}
	if o.MaxAutoLockRenewalDuration == 0 {
		o.MaxAutoLockRenewalDuration = 5 * time.Minute
	}
	if o.MaxRetriableErrorsPerSec == 0 {
		o.MaxRetriableErrorsPerSec = 10
	}
	if o.MinBackoff <= 0 {
		o.MinBackoff = time.Second
	}
	if o.MaxBackoff <= 0 {
		o.MaxBackoff = time.Minute
	}
	if o.DrainTimeout <= 0 {
		o.DrainTimeout = 30 * time.Second
	}
	stream := ConsumeOptions{
		PrefetchCount:           o.MaxActiveMessages,
		LockTTL:                 o.LockTTL,
		AllowCompetingConsumers: o.AllowCompetingConsumers == nil || *o.AllowCompetingConsumers,
		// As Service Bus's processor: only messages in a handler are renewed.
		RenewOnlyStarted:           true,
		MaxAutoLockRenewalDuration: o.MaxAutoLockRenewalDuration,
		KeepLocksOnBreak:           true,
	}
	if o.StrictOrder {
		stream.PrefetchCount, stream.AllowCompetingConsumers, o.MaxConcurrentHandlers = 1, false, 1
	}

	c := &QueueConsumer{client: client, queueID: queueID, handler: handler, options: o, stream: stream, sleep: sleep,
		epoch: time.Now(), done: make(chan struct{}), held: map[string]*consumed{}}
	c.doneCtx, c.finish = context.WithCancel(context.Background())
	c.stopCtx, c.beginStop = context.WithCancel(context.Background())
	c.handlerCtx, c.hardStop = context.WithCancel(context.Background())
	return c
}

// Start begins consuming in the background. Cancelling ctx stops the consumer as Stop does;
// handlers get a context carrying ctx's values that is not cancelled with it. Start after the
// first call, or after Stop, does nothing.
func (c *QueueConsumer) Start(ctx context.Context) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.started || c.stopCtx.Err() != nil {
		return
	}
	c.started = true
	c.handlerCtx, c.hardStop = context.WithCancel(context.WithoutCancel(ctx))

	c.running.Add(1)
	go c.run()
	go func() {
		select {
		case <-ctx.Done():
			c.stop()
		case <-c.stopCtx.Done():
		}
	}()
}

// Stop stops handing out messages, and has the server return those no handler has started straight
// away, without counting it as a delivery. It lets running handlers finish and settle for up to
// DrainTimeout, reconnecting if it has to, then closes the stream. It returns context.DeadlineExceeded if handlers had to be cancelled, or ctx's
// error if ctx ends first. Calling Stop more than once is harmless.
func (c *QueueConsumer) Stop(ctx context.Context) error {
	c.stop()
	select {
	case <-c.done:
		return c.stopErr
	case <-ctx.Done():
		c.hardStop()
		return ctx.Err()
	}
}

// Done is closed once the consumer has fully stopped.
func (c *QueueConsumer) Done() <-chan struct{} { return c.done }

func (c *QueueConsumer) stop() {
	c.stopOnce.Do(func() {
		c.mu.Lock()
		c.beginStop()
		hardStop := c.hardStop
		c.mu.Unlock()

		go func() {
			runDone := make(chan struct{})
			go func() {
				c.running.Wait()
				close(runDone)
			}()
			timer := time.NewTimer(c.options.DrainTimeout)
			defer timer.Stop()
			select {
			case <-runDone:
			case <-timer.C:
				c.stopErr = context.DeadlineExceeded
				hardStop()
				<-runDone
			}
			hardStop()
			close(c.done)
		}()
	})
}

const (
	// How long a dead connection can go unnoticed, with margin: two 10-second keepalive waits.
	// Anything written before that was received.
	breakNoticedWithin = 30 * time.Second
	streamWorkedAfter  = 10 * time.Second
	maxReconnectJitter = 500 * time.Millisecond
	// Held locks are running out, with as little as 10 seconds left when the stream breaks.
	maxBackoffHoldingLocks = 5 * time.Second
	maxLockTTL             = 300 * time.Second // the server's limit
)

// consumed is one message, from its delivery until it is settled or its lock is lost. It outlives
// the stream that delivered it. Everything is guarded by the consumer's stateMu.
type consumed struct {
	delivery       *QueueDelivery // settles on the latest stream, which is open only while connected
	connected      bool
	disconnectedAt time.Time
	lostReason     string // "" while the lock is held

	startedAt time.Time // zero until its handler starts
	cancel    context.CancelFunc

	settle    func(*QueueDelivery) error // how it was settled
	sent      bool                       // whether that has been written to a stream
	settledAt time.Time
}

func (c *QueueConsumer) run() {
	defer c.running.Done()
	// On stop the stream stays open until running handlers have settled on it, then closes: closing
	// it under a handler would lose that message's ack.
	defer context.AfterFunc(c.stopCtx, c.finishIfIdle)()
	defer context.AfterFunc(c.handlerCtx, c.finishIfIdle)()

	backoff := c.options.MinBackoff
	for c.doneCtx.Err() == nil {
		openedAt := time.Now()
		worked := c.serveStream()
		holding := c.streamEnded()
		if c.doneCtx.Err() != nil {
			return
		}

		// A stream that worked is reopened at once, but for a short random delay, so that a gateway's
		// consumers don't all reconnect together when it goes away.
		wait := backoff
		if worked || time.Since(openedAt) >= streamWorkedAfter {
			wait = rand.N(maxReconnectJitter)
			backoff = c.options.MinBackoff
		} else {
			backoff = min(backoff*2, c.options.MaxBackoff)
		}
		if holding {
			wait = min(wait, maxBackoffHoldingLocks)
		}
		if c.sleep(c.doneCtx, wait) != nil {
			return
		}
	}
}

// serveStream runs one stream until it breaks, the server ends it, or the consumer is done, and
// reports whether it worked: it delivered something, or the server ended it.
func (c *QueueConsumer) serveStream() (worked bool) {
	reclaiming, held := c.takeReclaimable()
	options := c.stream
	options.OnLockLost = c.lockLost
	options.HeldLocks = held

	// Not handlerCtx: cancelling that must close the stream, not break it, or its locks would be kept.
	ctx, cancel := context.WithCancel(context.WithoutCancel(c.handlerCtx))
	defer cancel()
	opened := context.AfterFunc(c.doneCtx, cancel) // stop waiting for a connection
	stream, err := c.client.Consume(ctx, c.queueID, &options)
	opened()
	if err != nil {
		return false
	}

	over := make(chan struct{})
	defer close(over)
	go func() {
		select {
		case <-c.stopCtx.Done():
			_ = stream.StopDelivering(c.stillToSettle())
		case <-over:
			return
		}
		select {
		case <-c.doneCtx.Done():
			_ = stream.Close()
		case <-over:
		}
	}()

	// The stream is always read, even with every handler busy, so a lost lock is seen at once.
	for {
		d, err := stream.Receive()
		if err != nil {
			return worked || errors.Is(err, io.EOF)
		}
		if m, ok := reclaiming[d.LockID]; ok {
			delete(reclaiming, d.LockID)
			c.reclaimed(m, d)
			continue
		}
		worked = true
		c.stateMu.Lock()
		// Once stopping, it's never started: the server returns it.
		m := &consumed{delivery: d, connected: true}
		c.held[d.LockID] = m
		c.waiting = append(c.waiting, m)
		c.startWaiting()
		c.stateMu.Unlock()
	}
}

// takeReclaimable is what the next stream reclaims: every message still held, every settlement not
// sent yet, and the last ones sent, which the server may not have received. It never delivers past
// the window, so each delivery shows that earlier settlements arrived: at most a window of messages
// is in doubt.
func (c *QueueConsumer) takeReclaimable() (map[string]*consumed, []HeldLock) {
	c.stateMu.Lock()
	defer c.stateMu.Unlock()
	inDoubt := c.stream.PrefetchCount - len(c.held)
	for _, m := range c.settled {
		if !m.sent {
			inDoubt--
		}
	}
	var keep []*consumed
	for _, m := range slices.Backward(c.settled) {
		if m.sent {
			if inDoubt <= 0 {
				continue
			}
			inDoubt--
		}
		keep = append(keep, m)
	}
	slices.Reverse(keep)
	c.settled = keep

	reclaiming := make(map[string]*consumed, len(keep)+len(c.held))
	held := make([]HeldLock, 0, len(keep)+len(c.held))
	add := func(m *consumed) {
		reclaiming[m.delivery.LockID] = m
		held = append(held, HeldLock{Delivery: m.delivery, StartedAt: m.startedAt})
	}
	for _, m := range keep {
		add(m)
	}
	for _, m := range c.held {
		if !m.startedAt.IsZero() {
			add(m)
		}
	}
	for _, m := range c.waiting {
		add(m)
	}
	return reclaiming, held
}

// reclaimed: a message from an earlier stream is on this one, so carry on from wherever it had got to.
func (c *QueueConsumer) reclaimed(m *consumed, d *QueueDelivery) {
	c.stateMu.Lock()
	m.delivery, m.connected, m.sent = d, true, false
	settled, lost, started := m.settle != nil, m.lostReason != "", !m.startedAt.IsZero()
	c.startWaiting()
	c.stateMu.Unlock()

	switch {
	case settled:
		c.sendSettlement(m)
		c.finishIfIdle()
	case lost:
		_ = d.Nack() // given up on while reconnecting
	case started:
		_ = d.Started() // its handler may have started after the locks to reclaim were listed
	}
}

// streamEnded leaves everything held for the next stream to reclaim, and gives up on it once its
// locks must have expired. It reports whether there is anything to reclaim.
func (c *QueueConsumer) streamEnded() (holding bool) {
	c.stateMu.Lock()
	defer c.stateMu.Unlock()
	now := time.Now()
	c.settled = slices.DeleteFunc(c.settled, func(m *consumed) bool {
		return m.connected && m.sent && now.Sub(m.settledAt) > breakNoticedWithin
	})
	for _, m := range c.settled {
		m.connected = false
	}
	var disconnected []*consumed
	for _, m := range c.held {
		if m.connected {
			m.connected, m.disconnectedAt = false, now
			disconnected = append(disconnected, m)
		}
	}

	if len(disconnected) > 0 {
		go func() {
			if sleep(c.doneCtx, min(c.lockTTL(), maxLockTTL)) != nil {
				return
			}
			c.stateMu.Lock()
			defer c.stateMu.Unlock()
			for _, m := range disconnected {
				if !m.connected && m.disconnectedAt.Equal(now) {
					c.lose(m.delivery.LockID, "STREAM_LOST")
				}
			}
		}()
	}
	return len(c.held)+len(c.settled) > 0
}

func (c *QueueConsumer) lockTTL() time.Duration {
	if c.options.LockTTL > 0 {
		return c.options.LockTTL
	}
	return 30 * time.Second
}

func (c *QueueConsumer) lockLost(lockID, reason string) {
	c.stateMu.Lock()
	defer c.stateMu.Unlock()
	c.lose(lockID, reason)
}

// lose drops a waiting message, or cancels a running one's handler. One already settled is past
// caring. Call it holding stateMu.
func (c *QueueConsumer) lose(lockID, reason string) {
	m, ok := c.held[lockID]
	if !ok {
		return
	}
	delete(c.held, lockID)
	m.lostReason = reason
	if m.cancel != nil {
		m.cancel()
		return
	}
	c.waiting = slices.DeleteFunc(c.waiting, func(w *consumed) bool { return w == m })
}

// stillToSettle is what the server mustn't return when this consumer stops: messages with a running
// handler, and ones whose settlement it may not have received.
func (c *QueueConsumer) stillToSettle() (lockIDs []string) {
	c.stateMu.Lock()
	defer c.stateMu.Unlock()
	for id, m := range c.held {
		if !m.startedAt.IsZero() {
			lockIDs = append(lockIDs, id)
		}
	}
	for _, m := range c.settled {
		lockIDs = append(lockIDs, m.delivery.LockID)
	}
	return lockIDs
}

// startWaiting starts waiting messages, in order, while there are handlers free. One whose stream
// broke waits to be reclaimed first, as its lock may be gone. Call it holding stateMu.
func (c *QueueConsumer) startWaiting() {
	limit := c.options.MaxConcurrentHandlers
	for len(c.waiting) > 0 && c.waiting[0].connected && c.stopCtx.Err() == nil && (limit <= 0 || c.handling < limit) {
		m := c.waiting[0]
		c.waiting = c.waiting[1:]
		m.startedAt = time.Now()
		var ctx context.Context
		ctx, m.cancel = context.WithCancel(c.handlerCtx)
		c.handling++
		go func() {
			c.handle(ctx, m, m.delivery)
			m.cancel()
			c.stateMu.Lock()
			c.handling--
			c.startWaiting()
			c.stateMu.Unlock()
			c.finishIfIdle()
		}()
	}
}

// finishIfIdle, once stopping, has the stream closed when no handler is running and every settlement
// has been sent. Past the drain timeout it no longer waits for a stream to send them on.
func (c *QueueConsumer) finishIfIdle() {
	c.stateMu.Lock()
	defer c.stateMu.Unlock()
	if c.stopCtx.Err() == nil || c.handling > 0 {
		return
	}
	if c.handlerCtx.Err() != nil || !slices.ContainsFunc(c.settled, func(m *consumed) bool { return !m.sent }) {
		c.finish()
	}
}

// handle runs the handler and settles the message, unless its lock was lost: the message is then no
// longer this consumer's to settle, and nacking it would only pace the others.
func (c *QueueConsumer) handle(ctx context.Context, m *consumed, d *QueueDelivery) {
	lostReason := func() string {
		c.stateMu.Lock()
		defer c.stateMu.Unlock()
		return m.lostReason
	}
	_ = d.Started() // if the stream breaks here, the next one says so
	if lostReason() != "" {
		return
	}

	err := c.handler(ctx, QueueMessage{
		QueueID: c.queueID, LockID: d.LockID, Priority: d.Priority, DeliveryCount: d.DeliveryCount,
		MessageExpiry: d.MessageExpiry, Body: d.Body, ApplicationProperties: d.ApplicationProperties, lostReason: lostReason,
	})
	switch {
	case err == nil:
		c.settle(m, (*QueueDelivery).Ack)
	case c.stopCtx.Err() != nil || lostReason() != "":
		// Left unsettled: returned when the stream closes, or already lost.
	case c.options.OnHandlerError == DeadLetterQueueMessage:
		c.settle(m, (*QueueDelivery).DeadLetter)
	case c.paceNack(ctx) == nil:
		c.settle(m, (*QueueDelivery).Nack)
	}
}

// settle settles the message on its stream, or on the next one if that has broken. It does nothing if
// the lock was lost.
func (c *QueueConsumer) settle(m *consumed, how func(*QueueDelivery) error) {
	c.stateMu.Lock()
	if m.lostReason != "" {
		c.stateMu.Unlock()
		return
	}
	delete(c.held, m.delivery.LockID)
	// It may be kept to send again, which needs only the lock id.
	m.delivery = &QueueDelivery{LockID: m.delivery.LockID, stream: m.delivery.stream}
	m.settle, m.settledAt = how, time.Now()
	c.settled = append(c.settled, m)
	if window := c.stream.PrefetchCount; len(c.settled) > 2*window {
		// Halved now and then rather than trimmed each time, which would copy the slice per message.
		drop := 0
		for drop < len(c.settled)-window && c.settled[drop].sent {
			drop++
		}
		c.settled = slices.Clone(c.settled[drop:])
	}
	connected := m.connected
	c.stateMu.Unlock()

	if connected { // else the next stream sends it
		c.sendSettlement(m)
	}
}

// sendSettlement writes the settlement. If the stream has broken, the next one sends it.
func (c *QueueConsumer) sendSettlement(m *consumed) {
	c.stateMu.Lock()
	d := m.delivery
	c.stateMu.Unlock()
	if m.settle(d) == nil {
		c.stateMu.Lock()
		m.sent = true
		c.stateMu.Unlock()
	}
}

// paceNack waits for this nack's slot: at most MaxRetriableErrorsPerSec nacks a second.
func (c *QueueConsumer) paceNack(ctx context.Context) error {
	if c.options.MaxRetriableErrorsPerSec < 0 {
		return nil
	}
	c.paceMu.Lock()
	now := time.Since(c.epoch)
	slot := max(c.nextNack, now)
	c.nextNack = slot + time.Duration(float64(time.Second)/c.options.MaxRetriableErrorsPerSec)
	c.paceMu.Unlock()
	if wait := slot - now; wait > 0 {
		return c.sleep(ctx, wait)
	}
	return nil
}
