package daprmq

import (
	"context"
	"errors"
	"io"
	"sync"
	"time"

	"github.com/olitomlinson/dapr-mq/sdks/go/internal/pb"
)

// closeGrace is how long a closed stream waits for the server to finish the settlements already
// sent and end the stream, before the client tears it down regardless. A var so tests can shorten it.
var closeGrace = 5 * time.Second

// SessionStream is a managed consume loop for exactly one session, from [Client.ConsumeSession]:
// the server claims a session, streams its items, and renews the lease for as long as the stream
// stays open. No lease id is exposed; settle each [SessionDelivery] through its own methods. Closing
// the stream releases the session. If it breaks, or its context is cancelled, the lease is left to run,
// for another stream to resume with [ConsumeSessionOptions.ResumeToken].
//
// Call Receive from one goroutine. Always Close the stream when done.
type SessionStream struct {
	parent context.Context
	call   pb.DaprMQ_ConsumeSessionClient
	cancel context.CancelFunc
	open   func(ctx context.Context, token string) (*PayloadStream, error) // Client.OpenObject

	onAssigned     func(sessionID, resumeToken string)
	onSettleFailed func(lockID string, err error)

	mu        sync.Mutex // guards sends, closed and sessionID
	closed    bool
	sessionID string
	closeOnce sync.Once
	closeErr  error

	held     []*SessionDelivery // from an earlier stream, for Receive to return once the session is resumed
	assigned bool
	draining bool  // the server is shutting down
	drained  bool  // the session is
	finished error // the terminal result Receive keeps returning
}

// SessionDelivery is one delivered, locked item from a [SessionStream].
type SessionDelivery struct {
	SessionID     string
	LockID        string
	Priority      int
	LockExpiresAt time.Time
	MessageExpiry
	// Body is the payload: Text or Bytes, or a claim token when it is too large to deliver inline.
	Body
	// ApplicationProperties are the producer's string key/value pairs, delivered with the item; nil when none.
	ApplicationProperties map[string]string

	stream *SessionStream
}

// ConsumeSession opens a ConsumeSession stream: it claims options.SessionID, or any available
// session. A failed claim surfaces from the first [SessionStream.Receive] (for example
// CodeNoSessionsAvailable or CodeSessionLocked). Cancelling ctx ends the stream at once, without
// releasing the session: use Close for that.
func (c *Client) ConsumeSession(ctx context.Context, queueID string, options *ConsumeSessionOptions) (*SessionStream, error) {
	if options == nil {
		options = &ConsumeSessionOptions{}
	}
	streamCtx, cancel := context.WithCancel(ctx)
	call, err := c.grpc.ConsumeSession(streamCtx)
	if err != nil {
		cancel()
		return nil, err
	}

	start := &pb.ConsumeSessionStart{
		QueueId:                   queueID,
		LeaseSeconds:              int32(wholeSeconds(options.LeaseDuration, 30)),
		PrefetchCount:             int32(max(options.PrefetchCount, 1)),
		SessionIdleTimeoutSeconds: int32(wholeSeconds(options.SessionIdleTimeout, 0)),
		ResumeToken:               options.ResumeToken,
	}
	if options.SessionID != "" {
		start.SessionId = &options.SessionID
	}
	s := &SessionStream{parent: ctx, call: call, cancel: cancel, sessionID: options.SessionID, open: c.OpenObject,
		onAssigned: options.OnAssigned, onSettleFailed: options.OnSettleFailed}
	for _, d := range options.HeldDeliveries {
		start.HeldLockIds = append(start.HeldLockIds, d.LockID)
		delivery := *d
		delivery.stream = s
		s.held = append(s.held, &delivery)
	}
	if err := call.Send(&pb.ConsumeSessionRequest{Payload: &pb.ConsumeSessionRequest_Start{Start: start}}); err != nil && !errors.Is(err, io.EOF) {
		// io.EOF means the stream already ended; Receive reports why.
		cancel()
		return nil, err
	}
	return s, nil
}

// SessionID is the claimed session's id, once the server has assigned it.
func (s *SessionStream) SessionID() string {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.sessionID
}

// Receive blocks for the next delivery. It returns io.EOF when the stream ends cleanly (for
// example, the session drained after SessionIdleTimeout, or the server is shutting down: see Drained), a
// *Error for a failed claim or a lost lease, or the context's error after cancellation. Once it returns an
// error, it keeps returning it.
func (s *SessionStream) Receive() (*SessionDelivery, error) {
	if s.finished != nil {
		return nil, s.finished
	}
	for {
		if s.assigned && len(s.held) > 0 {
			d := s.held[0]
			s.held = s.held[1:]
			return d, nil
		}
		resp, err := s.call.Recv()
		if err != nil {
			if s.parent.Err() != nil {
				err = s.parent.Err()
			} else if s.draining {
				err = io.EOF
			}
			s.cancel() // the stream is over; release it
			return nil, s.finish(err)
		}

		switch p := resp.Payload.(type) {
		case *pb.ConsumeSessionResponse_SessionAssigned:
			s.mu.Lock()
			s.sessionID = p.SessionAssigned.SessionId
			s.mu.Unlock()
			s.assigned = true
			if s.onAssigned != nil {
				s.onAssigned(p.SessionAssigned.SessionId, p.SessionAssigned.ResumeToken)
			}
		case *pb.ConsumeSessionResponse_Delivered:
			if s.draining {
				continue // it can't be settled here: the server returns it when the session is resumed
			}
			d := p.Delivered
			return &SessionDelivery{
				SessionID: s.SessionID(), LockID: d.LockId,
				Priority: int(d.Priority), LockExpiresAt: unixSeconds(d.LockExpiresAt),
				MessageExpiry: messageExpiry(d.ExpiryAt, d.ExpiryTtlSeconds, d.OriginalExpiryTtlSeconds),
				Body:          bodyOf(d.GetPayload(), d.GetPayloadRaw(), d.ContentType, d.ObjectClaimToken, d.PayloadSize, d.PayloadIsText, s.open), stream: s,
				ApplicationProperties: properties(d.ApplicationProperties),
			}, nil
		case *pb.ConsumeSessionResponse_Draining:
			// The server applies the settlements already sent, then ends the stream.
			s.draining = true
			_ = s.Close()
		case *pb.ConsumeSessionResponse_Error:
			if p.Error.LockId != "" {
				if s.onSettleFailed != nil {
					s.onSettleFailed(p.Error.LockId, lockError(p.Error.ErrorCode, p.Error.Message, 0))
				}
				continue
			}
			return nil, s.finish(&Error{Code: Code(p.Error.ErrorCode), Message: p.Error.Message})
		case *pb.ConsumeSessionResponse_SessionLost:
			return nil, s.finish(&Error{Code: CodeSessionLost, Message: p.SessionLost.Message})
		case *pb.ConsumeSessionResponse_SessionDrained:
			s.drained = true
			return nil, s.finish(io.EOF)
		}
	}
}

// Drained reports, once Receive has returned io.EOF, whether the session ran out of messages and was
// released. If it didn't, and you didn't Close the stream, the server is shutting down and still holds the
// session for you: resume it on another stream.
func (s *SessionStream) Drained() bool { return s.drained }

func (s *SessionStream) finish(err error) error {
	s.finished = err
	return err
}

// Close ends the stream gracefully: the server applies every settlement already sent, then
// releases the session. Keep calling Receive until it returns an error to wait for that.
// Calling Close more than once is harmless.
func (s *SessionStream) Close() error {
	s.closeOnce.Do(func() {
		s.mu.Lock()
		s.closed = true
		s.closeErr = s.call.CloseSend()
		s.mu.Unlock()
		time.AfterFunc(closeGrace, s.cancel)
	})
	return s.closeErr
}

// StopDelivering winds the stream down before it is closed: the server delivers nothing more, and at
// once returns every unsettled item except stillToSettle (lock ids), without counting it as a
// delivery. The stream stays open to settle those.
func (s *SessionStream) StopDelivering(stillToSettle []string) error {
	return s.send(&pb.ConsumeSessionRequest{Payload: &pb.ConsumeSessionRequest_Stopping{Stopping: &pb.ConsumeSessionStopping{RunningLockIds: stillToSettle}}})
}

func (s *SessionStream) send(req *pb.ConsumeSessionRequest) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.closed {
		return ErrSessionStreamClosed
	}
	err := s.call.Send(req)
	if errors.Is(err, io.EOF) {
		return ErrSessionStreamClosed
	}
	return err
}

// Ack permanently removes the item. A rejection arrives later through
// [ConsumeSessionOptions.OnSettleFailed]; the error here only covers sending the frame.
func (d *SessionDelivery) Ack() error {
	return d.stream.send(&pb.ConsumeSessionRequest{Payload: &pb.ConsumeSessionRequest_Ack{Ack: &pb.ConsumeSessionAck{LockId: d.LockID}}})
}

// DeadLetter moves the item to "{queueID}-session-{sessionID}-deadletter".
func (d *SessionDelivery) DeadLetter() error {
	return d.stream.send(&pb.ConsumeSessionRequest{Payload: &pb.ConsumeSessionRequest_DeadLetter{DeadLetter: &pb.ConsumeSessionDeadLetter{LockId: d.LockID}}})
}

// Nack returns the item to its original position in the session for redelivery. It counts
// toward the server's max delivery count, past which the item is dead-lettered.
func (d *SessionDelivery) Nack() error {
	return d.stream.send(&pb.ConsumeSessionRequest{Payload: &pb.ConsumeSessionRequest_Nack{Nack: &pb.ConsumeSessionNack{LockId: d.LockID}}})
}
