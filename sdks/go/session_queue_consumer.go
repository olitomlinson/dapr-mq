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

// SessionHandler handles one session message. Returning nil acks it; returning an error applies
// [SessionQueueConsumerOptions.OnHandlerError]. ctx is cancelled if the session is lost, which
// [SessionMessage.LockLostReason] then explains, or when Stop gives up waiting for in-flight handlers
// (DrainTimeout). Use context.WithoutCancel(ctx) for cleanup that must still run.
type SessionHandler func(ctx context.Context, msg SessionMessage) error

// SessionMessage is one message handed to a [SessionHandler]. It carries no lease id: the server
// tracks the lease and applies it when it settles the message on the consumer's behalf.
type SessionMessage struct {
	QueueID   string
	SessionID string
	LockID    string
	Priority  int
	MessageExpiry
	// Body is the payload: Text or Bytes, or a claim token when it is too large to deliver inline.
	Body
	// ApplicationProperties are the producer's string key/value pairs, delivered with the item; nil when none.
	ApplicationProperties map[string]string

	lostReason func() string
}

// LockLostReason is why the session was lost, or "" while it is held. Once it is set, the handler's
// context is cancelled too: the session may already be with another consumer, and this message won't be
// settled. SESSION_LOST means its lease ran out or was taken, and STREAM_LOST that the consumer couldn't
// reconnect within [SessionQueueConsumerOptions.LeaseDuration].
func (m SessionMessage) LockLostReason() string {
	if m.lostReason == nil {
		return ""
	}
	return m.lostReason()
}

// SessionHandlerFailureAction is what a [SessionQueueConsumer] does when its handler returns an error.
type SessionHandlerFailureAction int

const (
	// DeadLetterMessage dead-letters the message and carries on with the session (the default).
	DeadLetterMessage SessionHandlerFailureAction = iota
	// AbandonSession leaves the message unsettled and releases the session, so the message is
	// redelivered with the session; the slot then claims another session.
	AbandonSession
	// DeadLetterAndAbandonSession dead-letters the message, then abandons the session.
	DeadLetterAndAbandonSession
	// NackMessage returns the message to the front of the session for redelivery. It counts toward
	// the server's max delivery count, past which it is dead-lettered.
	NackMessage
)

// SessionQueueConsumerOptions configures a [SessionQueueConsumer]. Zero fields use the defaults.
type SessionQueueConsumerOptions struct {
	// MaxConcurrentSessions is how many sessions are consumed at once, each on its own stream.
	// Default 4.
	MaxConcurrentSessions int
	// TargetSessionID consumes only that session. Requires MaxConcurrentSessions == 1.
	TargetSessionID string
	// LeaseDuration, PrefetchCount and SessionIdleTimeout are passed to each stream; see
	// [ConsumeSessionOptions]. Session order holds only at the default PrefetchCount of 1 when
	// messages are nacked. LeaseDuration is also how long the consumer has to reconnect after a break
	// before it loses the session, and how long a session waits for another consumer after a crash.
	LeaseDuration      time.Duration
	PrefetchCount      int
	SessionIdleTimeout time.Duration
	// MinBackoff and MaxBackoff bound the wait after a failed claim (no session available): it
	// doubles on each miss and resets once a claim succeeds. Defaults 1 s and 60 s.
	MinBackoff time.Duration
	MaxBackoff time.Duration
	// OnHandlerError defaults to DeadLetterMessage.
	OnHandlerError SessionHandlerFailureAction
	// DrainTimeout is how long Stop waits for in-flight handlers before cancelling them. Default 30 s.
	DrainTimeout time.Duration
}

// SessionQueueConsumer consumes a session-enabled queue with MaxConcurrentSessions independent
// slots. Each slot loops over a [Client.ConsumeSession] stream: claim a session, hand each message
// to the handler, settle it, and repeat until the session drains; then claim another. If the stream
// breaks, or its server shuts down, the handler carries on: the slot resumes the session on another
// stream, and settles the message there. All slots share the one Client and its gRPC connection.
type SessionQueueConsumer struct {
	client  *Client
	queueID string
	handler SessionHandler
	options SessionQueueConsumerOptions

	// sleep is a test seam for the claim backoff.
	sleep func(ctx context.Context, d time.Duration) error

	mu         sync.Mutex
	started    bool
	stopCtx    context.Context // cancelled when stopping begins
	beginStop  context.CancelFunc
	handlerCtx context.Context // cancelled when draining gives up
	hardStop   context.CancelFunc
	slots      sync.WaitGroup
	stopOnce   sync.Once
	done       chan struct{}
	stopErr    error
}

// NewSessionQueueConsumer creates a consumer; call Start to begin consuming.
func NewSessionQueueConsumer(client *Client, queueID string, handler SessionHandler, options *SessionQueueConsumerOptions) (*SessionQueueConsumer, error) {
	o := SessionQueueConsumerOptions{}
	if options != nil {
		o = *options
	}
	if o.MaxConcurrentSessions <= 0 {
		o.MaxConcurrentSessions = 4
	}
	if o.TargetSessionID != "" && o.MaxConcurrentSessions != 1 {
		return nil, errors.New("daprmq: TargetSessionID requires MaxConcurrentSessions == 1")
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

	c := &SessionQueueConsumer{client: client, queueID: queueID, handler: handler, options: o, sleep: sleep, done: make(chan struct{})}
	c.stopCtx, c.beginStop = context.WithCancel(context.Background())
	c.handlerCtx, c.hardStop = context.WithCancel(context.Background())
	return c, nil
}

// Start begins consuming in the background. Cancelling ctx stops the consumer as Stop does;
// handlers get a context carrying ctx's values that is not cancelled with it. Start after the
// first call, or after Stop, does nothing.
func (c *SessionQueueConsumer) Start(ctx context.Context) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.started || c.stopCtx.Err() != nil {
		return
	}
	c.started = true
	c.handlerCtx, c.hardStop = context.WithCancel(context.WithoutCancel(ctx))

	c.slots.Add(c.options.MaxConcurrentSessions)
	for range c.options.MaxConcurrentSessions {
		go c.runSlot()
	}
	go func() {
		select {
		case <-ctx.Done():
			c.stop()
		case <-c.stopCtx.Done():
		}
	}()
}

// Stop stops claiming sessions, lets in-flight handlers finish and settle for up to DrainTimeout,
// reconnecting if it has to, then closes the streams, which releases their sessions. Prefetched messages
// no handler has started return at once, without counting as deliveries. It returns
// context.DeadlineExceeded if handlers had to be cancelled, or ctx's error if ctx ends first. Calling Stop more than once is harmless.
func (c *SessionQueueConsumer) Stop(ctx context.Context) error {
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
func (c *SessionQueueConsumer) Done() <-chan struct{} { return c.done }

func (c *SessionQueueConsumer) stop() {
	c.stopOnce.Do(func() {
		c.mu.Lock()
		c.beginStop()
		hardStop := c.hardStop
		c.mu.Unlock()

		go func() {
			slotsDone := make(chan struct{})
			go func() {
				c.slots.Wait()
				close(slotsDone)
			}()
			timer := time.NewTimer(c.options.DrainTimeout)
			defer timer.Stop()
			select {
			case <-slotsDone:
			case <-timer.C:
				c.stopErr = context.DeadlineExceeded
				hardStop()
				<-slotsDone
			}
			hardStop()
			close(c.done)
		}()
	})
}

func (c *SessionQueueConsumer) runSlot() {
	defer c.slots.Done()
	backoff := c.options.MinBackoff
	for c.stopCtx.Err() == nil {
		if newClaimedSession(c).run() {
			backoff = c.options.MinBackoff
			continue
		}
		if c.stopCtx.Err() != nil || c.sleep(c.stopCtx, backoff) != nil {
			return
		}
		backoff = min(backoff*2, c.options.MaxBackoff)
	}
}

// sessionMessage is one message, from its delivery until it is settled. It outlives the stream that
// delivered it. Everything is guarded by its session's mu.
type sessionMessage struct {
	delivery  *SessionDelivery // settles on the latest stream, which is open only while connected
	connected bool

	settle    func(*SessionDelivery) error // how it was settled; nil until then
	sent      bool                         // whether that has been written to a stream
	settledAt time.Time
}

// claimedSession is one session, from its claim until it is drained, lost or given up. It outlives its
// streams: if one breaks, or its server shuts down, a running handler carries on while another stream
// resumes the session.
type claimedSession struct {
	c *SessionQueueConsumer

	ctx      context.Context // the handlers': cancelled once the session is lost
	cancel   context.CancelFunc
	closeCtx context.Context // closes the stream, and ends the session with it
	close    context.CancelFunc

	handlers sync.WaitGroup

	// Guards everything below.
	mu           sync.Mutex
	lostReason   string
	waiting      []*sessionMessage // for the handler, in order
	running      *sessionMessage   // until its settlement is recorded
	busy         bool              // from a handler's start until its message's settlement is sent
	settled      []*sessionMessage // oldest first, until the server must have received it
	abandoned    bool
	reconnecting *time.Timer // set while there is no stream

	// Written from the stream's Receive, which only run calls.
	sessionID   string
	resumeToken string
}

func newClaimedSession(c *SessionQueueConsumer) *claimedSession {
	s := &claimedSession{c: c, sessionID: c.options.TargetSessionID}
	s.ctx, s.cancel = context.WithCancel(c.handlerCtx)
	s.closeCtx, s.close = context.WithCancel(context.Background())
	return s
}

func (s *claimedSession) window() int { return max(s.c.options.PrefetchCount, 1) }

// run returns once the session is over and its handler has finished. It reports whether a session was
// claimed at all (so the slot retries at once rather than backing off).
func (s *claimedSession) run() (claimed bool) {
	defer s.close()
	defer s.cancel()
	// On stop the stream stays open until the running message is settled on it, then closes: closing
	// it under a handler would lose that message's ack.
	defer context.AfterFunc(s.c.stopCtx, s.closeIfDone)()
	defer context.AfterFunc(s.c.handlerCtx, s.closeIfDone)()

	backoff := time.Second
	for s.closeCtx.Err() == nil {
		openedAt := time.Now()
		worked, over := s.serveStream()
		claimed = claimed || worked || s.resumeToken != ""
		if over || s.resumeToken == "" || s.closeCtx.Err() != nil {
			break
		}
		s.streamEnded()

		// A stream that worked is reopened at once, but for a short random delay, so that a gateway's
		// consumers don't all reconnect together when it goes away.
		wait := backoff
		if worked || time.Since(openedAt) >= streamWorkedAfter {
			wait, backoff = rand.N(maxReconnectJitter), time.Second
		} else {
			backoff = min(backoff*2, maxBackoffHoldingLocks)
		}
		if s.c.sleep(s.closeCtx, wait) != nil {
			break
		}
	}

	s.mu.Lock()
	s.abandoned = true // start nothing more
	s.stopReconnectTimer()
	s.mu.Unlock()
	s.handlers.Wait()
	return claimed
}

// serveStream runs one stream until it breaks, or the server ends it, or the session is to be closed. It
// reports whether the stream worked (it delivered something, or the server ended it), and whether the
// session is over with it.
func (s *claimedSession) serveStream() (worked, over bool) {
	reclaiming, held := s.takeReclaimable()

	// Not handlerCtx: cancelling that must close the stream, not break it, or its lease would be kept.
	ctx, cancel := context.WithCancel(context.WithoutCancel(s.c.handlerCtx))
	defer cancel()
	opened := context.AfterFunc(s.closeCtx, cancel) // stop waiting for a connection
	stream, err := s.c.client.ConsumeSession(ctx, s.c.queueID, &ConsumeSessionOptions{
		SessionID:          s.sessionID,
		LeaseDuration:      s.c.options.LeaseDuration,
		PrefetchCount:      s.c.options.PrefetchCount,
		SessionIdleTimeout: s.c.options.SessionIdleTimeout,
		ResumeToken:        s.resumeToken,
		HeldDeliveries:     held,
		OnAssigned:         s.assigned,
		OnSettleFailed:     s.settleFailed,
	})
	opened()
	if err != nil {
		return false, false
	}

	ended, closerDone := make(chan struct{}), make(chan struct{})
	defer func() {
		close(ended)
		cancel() // in case it's blocked sending
		<-closerDone
	}()
	go func() {
		defer close(closerDone)
		select {
		case <-s.c.stopCtx.Done():
			s.closeIfDone()
			if s.closeCtx.Err() == nil {
				_ = stream.StopDelivering(s.stillToSettle())
			}
		case <-s.closeCtx.Done():
		case <-ended:
			return
		}
		select {
		case <-s.closeCtx.Done():
			_ = stream.Close()
		case <-ended:
		}
	}()

	// The stream is always read, even while a handler runs, so a lost session is seen at once. Once it
	// is closed, this waits for the server to end it, so the session is released when the slot moves on.
	for {
		d, err := stream.Receive()
		switch {
		case err == nil:
		case errors.Is(err, io.EOF):
			return true, stream.Drained()
		case isSessionLost(err):
			s.lose("SESSION_LOST")
			return true, true
		default:
			return worked, false
		}

		if m, ok := reclaiming[d.LockID]; ok {
			delete(reclaiming, d.LockID)
			s.reclaimed(m, d)
			continue
		}
		worked = true
		s.mu.Lock()
		// Once stopping, it's never started: the server returns it.
		s.waiting = append(s.waiting, &sessionMessage{delivery: d, connected: true})
		s.startNext()
		s.mu.Unlock()
	}
}

func isSessionLost(err error) bool {
	var mqErr *Error
	return errors.As(err, &mqErr) && mqErr.Code == CodeSessionLost
}

func (s *claimedSession) assigned(sessionID, resumeToken string) {
	s.sessionID, s.resumeToken = sessionID, resumeToken
	s.mu.Lock()
	defer s.mu.Unlock()
	s.stopReconnectTimer()
}

// stopReconnectTimer: call it holding mu.
func (s *claimedSession) stopReconnectTimer() {
	if s.reconnecting != nil {
		s.reconnecting.Stop()
		s.reconnecting = nil
	}
}

// streamEnded leaves the session for the next stream to resume, and gives it up once its lease must
// have run out.
func (s *claimedSession) streamEnded() {
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	s.settled = slices.DeleteFunc(s.settled, func(m *sessionMessage) bool {
		return m.connected && m.sent && now.Sub(m.settledAt) > breakNoticedWithin
	})
	for _, m := range slices.Concat(s.settled, s.held()) {
		m.connected = false
	}

	if s.reconnecting == nil {
		lease := s.c.options.LeaseDuration
		if lease <= 0 {
			lease = 30 * time.Second
		}
		var timer *time.Timer
		timer = time.AfterFunc(min(lease, maxLockTTL), func() {
			s.mu.Lock()
			reconnected := s.reconnecting != timer
			s.mu.Unlock()
			if !reconnected {
				s.lose("STREAM_LOST")
				s.close()
			}
		})
		s.reconnecting = timer
	}
}

// held is the messages not yet settled, in order. Call it holding mu.
func (s *claimedSession) held() []*sessionMessage {
	if s.running == nil {
		return slices.Clone(s.waiting)
	}
	return append([]*sessionMessage{s.running}, s.waiting...)
}

// takeReclaimable is what the next stream reclaims: every message still held, every settlement not
// sent yet, and the last ones sent, which the server may not have received. It never delivers past
// the window, so each delivery shows that earlier settlements arrived: at most a window of messages
// is in doubt.
func (s *claimedSession) takeReclaimable() (map[string]*sessionMessage, []*SessionDelivery) {
	s.mu.Lock()
	defer s.mu.Unlock()
	held := s.held()
	inDoubt := s.window() - len(held)
	for _, m := range s.settled {
		if !m.sent {
			inDoubt--
		}
	}
	var keep []*sessionMessage
	for _, m := range slices.Backward(s.settled) {
		if m.sent {
			if inDoubt <= 0 {
				continue
			}
			inDoubt--
		}
		keep = append(keep, m)
	}
	slices.Reverse(keep)
	s.settled = keep

	reclaiming := map[string]*sessionMessage{}
	var deliveries []*SessionDelivery
	for _, m := range slices.Concat(keep, held) {
		reclaiming[m.delivery.LockID] = m
		deliveries = append(deliveries, m.delivery)
	}
	return reclaiming, deliveries
}

// reclaimed: a message from an earlier stream is on this one, so carry on from wherever it had got to.
func (s *claimedSession) reclaimed(m *sessionMessage, d *SessionDelivery) {
	s.mu.Lock()
	m.delivery, m.connected, m.sent = d, true, false
	settled := m.settle != nil
	s.startNext()
	s.mu.Unlock()

	if settled {
		s.sendSettlement(m)
		s.closeIfDone()
	}
}

// stillToSettle is what the server mustn't return when this consumer stops: the message with a running
// handler, and ones whose settlement it may not have received.
func (s *claimedSession) stillToSettle() (lockIDs []string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	for _, m := range s.settled {
		lockIDs = append(lockIDs, m.delivery.LockID)
	}
	if s.running != nil {
		lockIDs = append(lockIDs, s.running.delivery.LockID)
	}
	return lockIDs
}

func (s *claimedSession) settleFailed(_ string, err error) {
	var mqErr *Error
	if errors.As(err, &mqErr) && mqErr.Code == CodeLockNotFound {
		return // settled already: a settlement is sent again when the first may not have arrived
	}
	// The item stays locked for as long as the session is held, so let the session go: it is then
	// delivered again, in order.
	s.mu.Lock()
	s.abandoned = true
	s.mu.Unlock()
	s.closeIfDone()
}

// lose records why the session was lost, and cancels its handler. Only the first reason counts.
func (s *claimedSession) lose(reason string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.lostReason == "" {
		s.lostReason = reason
		s.cancel()
	}
}

func (s *claimedSession) lost() string {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.lostReason
}

// startNext starts the next message if no handler is running. One whose stream broke waits to be
// reclaimed first, as the session may be gone. Call it holding mu.
func (s *claimedSession) startNext() {
	if s.busy || s.abandoned || s.c.stopCtx.Err() != nil || s.lostReason != "" || len(s.waiting) == 0 || !s.waiting[0].connected {
		return
	}
	m := s.waiting[0]
	s.waiting = s.waiting[1:]
	s.running, s.busy = m, true
	d := m.delivery
	s.handlers.Add(1)
	go func() {
		defer s.handlers.Done()
		s.handle(m, d)
	}()
}

func (s *claimedSession) handle(m *sessionMessage, d *SessionDelivery) {
	settle, abandon := s.runHandler(d)
	s.mu.Lock()
	s.running = nil
	s.abandoned = s.abandoned || abandon
	send := false
	if settle != nil {
		// It may be kept to send again, which needs only the lock id.
		m.delivery = &SessionDelivery{LockID: d.LockID, stream: m.delivery.stream}
		m.settle, m.settledAt = settle, time.Now()
		s.settled = append(s.settled, m)
		for len(s.settled) > s.window() && s.settled[0].sent {
			s.settled = s.settled[1:]
		}
		send = m.connected // else the next stream sends it
	}
	s.mu.Unlock()
	if send {
		s.sendSettlement(m)
	}

	s.mu.Lock()
	s.busy = false
	s.startNext()
	s.mu.Unlock()
	s.closeIfDone()
}

// sendSettlement writes the settlement. If the stream has broken, the next one sends it.
func (s *claimedSession) sendSettlement(m *sessionMessage) {
	s.mu.Lock()
	d := m.delivery
	s.mu.Unlock()
	if m.settle(d) != nil {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if m.delivery == d {
		m.sent = true
	}
}

// closeIfDone, once stopping or giving the session up, has the stream closed when no handler is running
// and every settlement has been sent. Past the drain timeout it no longer waits for a stream to send
// them on.
func (s *claimedSession) closeIfDone() {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.busy || (!s.abandoned && s.c.stopCtx.Err() == nil) {
		return
	}
	if s.c.handlerCtx.Err() != nil || !slices.ContainsFunc(s.settled, func(m *sessionMessage) bool { return !m.sent }) {
		s.close()
	}
}

// runHandler returns how to settle the message (nil to leave it: it returns, or has returned, with the
// session), and whether to give the session up.
func (s *claimedSession) runHandler(d *SessionDelivery) (settle func(*SessionDelivery) error, abandon bool) {
	err := s.c.handler(s.ctx, SessionMessage{
		QueueID: s.c.queueID, SessionID: d.SessionID, LockID: d.LockID, Priority: d.Priority,
		MessageExpiry: d.MessageExpiry, Body: d.Body, ApplicationProperties: d.ApplicationProperties, lostReason: s.lost,
	})
	switch {
	case s.lost() != "":
		return nil, true // no longer this consumer's to settle
	case err == nil:
		return (*SessionDelivery).Ack, false
	case s.c.stopCtx.Err() != nil:
		return nil, true // stopping: leave it to return with the session
	}

	switch s.c.options.OnHandlerError {
	case NackMessage:
		return (*SessionDelivery).Nack, false
	case AbandonSession:
		return nil, true
	case DeadLetterAndAbandonSession:
		return (*SessionDelivery).DeadLetter, true
	default:
		return (*SessionDelivery).DeadLetter, false
	}
}
