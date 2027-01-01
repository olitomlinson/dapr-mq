package daprmq

import (
	"context"
	"errors"
	"io"
	"slices"
	"strconv"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/olitomlinson/dapr-mq/sdks/go/internal/pb"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// sessionsServer answers each ConsumeSession call with the next scripted session; once the script
// runs out, every call gets NO_SESSIONS_AVAILABLE. A scripted session sends its deliveries,
// records settlements, and drains once every delivery is settled.
type sessionsServer struct {
	mu       sync.Mutex
	sessions [][]*pb.ConsumeSessionResponse
	calls    atomic.Int32
	settled  chan *pb.ConsumeSessionRequest
}

func newSessionsServer(sessions ...[]*pb.ConsumeSessionResponse) *sessionsServer {
	return &sessionsServer{sessions: sessions, settled: make(chan *pb.ConsumeSessionRequest, 64)}
}

func (s *sessionsServer) consume(stream pb.DaprMQ_ConsumeSessionServer) error {
	s.calls.Add(1)
	if _, err := stream.Recv(); err != nil {
		return err
	}
	s.mu.Lock()
	if len(s.sessions) == 0 {
		s.mu.Unlock()
		return stream.Send(sessionError("NO_SESSIONS_AVAILABLE", "none"))
	}
	frames := s.sessions[0]
	s.sessions = s.sessions[1:]
	s.mu.Unlock()

	outstanding := 0
	for _, f := range frames {
		if f.GetDelivered() != nil {
			outstanding++
		}
		if err := stream.Send(f); err != nil {
			return err
		}
	}
	for outstanding > 0 {
		req, err := stream.Recv()
		if err != nil {
			return nil
		}
		if req.GetStopping() != nil {
			continue
		}
		s.settled <- req
		outstanding--
	}
	return stream.Send(drained(""))
}

func session(id string, lockIDs ...string) []*pb.ConsumeSessionResponse {
	frames := []*pb.ConsumeSessionResponse{assigned(id)}
	for _, l := range lockIDs {
		frames = append(frames, delivered(l, `{"lock":"`+l+`"}`))
	}
	return frames
}

type recordedSleeps struct {
	mu     sync.Mutex
	sleeps []time.Duration
}

func (r *recordedSleeps) sleep(ctx context.Context, d time.Duration) error {
	r.mu.Lock()
	r.sleeps = append(r.sleeps, d)
	r.mu.Unlock()
	// Yield briefly so a test that waits on the record isn't racing a spinning loop.
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-time.After(time.Millisecond):
		return nil
	}
}

func (r *recordedSleeps) waitFor(t *testing.T, n int) []time.Duration {
	t.Helper()
	deadline := time.Now().Add(5 * time.Second)
	for time.Now().Before(deadline) {
		r.mu.Lock()
		if len(r.sleeps) >= n {
			got := append([]time.Duration(nil), r.sleeps[:n]...)
			r.mu.Unlock()
			return got
		}
		r.mu.Unlock()
		time.Sleep(5 * time.Millisecond)
	}
	t.Fatalf("fewer than %d backoff sleeps recorded", n)
	return nil
}

func newConsumer(t *testing.T, server *sessionsServer, options *SessionQueueConsumerOptions, handler SessionHandler) (*SessionQueueConsumer, *recordedSleeps) {
	t.Helper()
	client := newGRPCClient(t, &fakeServer{consume: server.consume}, nil)
	consumer, err := NewSessionQueueConsumer(client, "q", handler, options)
	if err != nil {
		t.Fatal(err)
	}
	sleeps := &recordedSleeps{}
	consumer.sleep = sleeps.sleep
	t.Cleanup(func() { _ = consumer.Stop(context.Background()) })
	return consumer, sleeps
}

func oneSlot() *SessionQueueConsumerOptions {
	return &SessionQueueConsumerOptions{MaxConcurrentSessions: 1}
}

func TestConsumerClaimsDeliversHandlesAndAcksOnTheHappyPath(t *testing.T) {
	server := newSessionsServer(session("s1", "L1"))
	handled := make(chan SessionMessage, 1)
	consumer, _ := newConsumer(t, server, oneSlot(), func(ctx context.Context, msg SessionMessage) error {
		handled <- msg
		return nil
	})

	consumer.Start(bg)

	msg := <-handled
	if msg.QueueID != "q" || msg.SessionID != "s1" || msg.LockID != "L1" || msg.Text != `{"lock":"L1"}` || msg.Priority != 1 {
		t.Fatalf("msg = %+v", msg)
	}
	if got := <-server.settled; got.GetAck().GetLockId() != "L1" {
		t.Fatalf("settled = %+v", got)
	}
}

func TestConsumerBacksOffDoublingOnRepeatedNoSessionsAvailableThenResets(t *testing.T) {
	server := newSessionsServer()
	consumer, sleeps := newConsumer(t, server, &SessionQueueConsumerOptions{
		MaxConcurrentSessions: 1, MinBackoff: time.Second, MaxBackoff: time.Minute,
	}, func(context.Context, SessionMessage) error { return nil })

	consumer.Start(bg)
	got := sleeps.waitFor(t, 3)
	if got[0] != time.Second || got[1] != 2*time.Second || got[2] != 4*time.Second {
		t.Fatalf("sleeps = %v", got)
	}

	server.mu.Lock()
	server.sessions = append(server.sessions, session("s1", "L1"))
	server.mu.Unlock()
	<-server.settled

	// After the successful claim the next miss backs off from the minimum again.
	deadline := time.Now().Add(5 * time.Second)
	for time.Now().Before(deadline) {
		sleeps.mu.Lock()
		all := append([]time.Duration(nil), sleeps.sleeps...)
		sleeps.mu.Unlock()
		for i := 1; i < len(all); i++ {
			if all[i] == time.Second && all[i-1] > time.Second {
				return
			}
		}
		time.Sleep(5 * time.Millisecond)
	}
	t.Fatal("backoff never reset after a successful claim")
}

func TestConsumerCapsBackoffAtMaxBackoff(t *testing.T) {
	consumer, sleeps := newConsumer(t, newSessionsServer(), &SessionQueueConsumerOptions{
		MaxConcurrentSessions: 1, MinBackoff: time.Second, MaxBackoff: 3 * time.Second,
	}, func(context.Context, SessionMessage) error { return nil })

	consumer.Start(bg)

	got := sleeps.waitFor(t, 4)
	if got[2] != 3*time.Second || got[3] != 3*time.Second {
		t.Fatalf("sleeps = %v", got)
	}
}

func TestConsumerDeadLettersTheMessageByDefaultWhenTheHandlerFails(t *testing.T) {
	server := newSessionsServer(session("s1", "L1", "L2"))
	consumer, _ := newConsumer(t, server, oneSlot(), func(ctx context.Context, msg SessionMessage) error {
		if msg.LockID == "L1" {
			return errors.New("boom")
		}
		return nil
	})

	consumer.Start(bg)

	if got := <-server.settled; got.GetDeadLetter().GetLockId() != "L1" {
		t.Fatalf("settled = %+v", got)
	}
	if got := <-server.settled; got.GetAck().GetLockId() != "L2" {
		t.Fatalf("the session continues after a dead-letter: %+v", got)
	}
}

func TestConsumerNackMessageNacksInsteadOfDeadLettering(t *testing.T) {
	server := newSessionsServer(session("s1", "L1"))
	consumer, _ := newConsumer(t, server, &SessionQueueConsumerOptions{MaxConcurrentSessions: 1, OnHandlerError: NackMessage},
		func(context.Context, SessionMessage) error { return errors.New("boom") })

	consumer.Start(bg)

	if got := <-server.settled; got.GetNack().GetLockId() != "L1" {
		t.Fatalf("settled = %+v", got)
	}
}

func TestConsumerAbandonSessionDoesNotDeadLetterAndKeepsTheSlotAlive(t *testing.T) {
	server := newSessionsServer(session("s1", "L1"), session("s2", "L2"))
	handled := make(chan string, 4)
	consumer, _ := newConsumer(t, server, &SessionQueueConsumerOptions{MaxConcurrentSessions: 1, OnHandlerError: AbandonSession},
		func(ctx context.Context, msg SessionMessage) error {
			handled <- msg.LockID
			if msg.LockID == "L1" {
				return errors.New("boom")
			}
			return nil
		})

	consumer.Start(bg)

	if l := <-handled; l != "L1" {
		t.Fatal(l)
	}
	if l := <-handled; l != "L2" {
		t.Fatalf("the slot claims the next session: %s", l)
	}
	if got := <-server.settled; got.GetAck().GetLockId() != "L2" {
		t.Fatalf("L1 is abandoned, not settled: %+v", got)
	}
}

func TestConsumerBothDeadLettersAndAbandons(t *testing.T) {
	server := newSessionsServer(session("s1", "L1", "L2"), session("s2", "L3"))
	consumer, _ := newConsumer(t, server, &SessionQueueConsumerOptions{MaxConcurrentSessions: 1, OnHandlerError: DeadLetterAndAbandonSession},
		func(ctx context.Context, msg SessionMessage) error {
			if msg.LockID == "L1" {
				return errors.New("boom")
			}
			return nil
		})

	consumer.Start(bg)

	if got := <-server.settled; got.GetDeadLetter().GetLockId() != "L1" {
		t.Fatalf("settled = %+v", got)
	}
	if got := <-server.settled; got.GetAck().GetLockId() != "L3" {
		t.Fatalf("L2 stays with the abandoned session; the slot moves to s2: %+v", got)
	}
}

func TestConsumerStopLetsAnInFlightHandlerFinishAndAck(t *testing.T) {
	server := newSessionsServer(session("s1", "L1"))
	entered := make(chan struct{})
	consumer, _ := newConsumer(t, server, oneSlot(), func(ctx context.Context, msg SessionMessage) error {
		close(entered)
		time.Sleep(100 * time.Millisecond)
		return nil
	})
	consumer.Start(bg)
	<-entered

	if err := consumer.Stop(bg); err != nil {
		t.Fatal(err)
	}

	select {
	case got := <-server.settled:
		if got.GetAck().GetLockId() != "L1" {
			t.Fatalf("settled = %+v", got)
		}
	default:
		t.Fatal("Stop returned before the in-flight message was acked")
	}
}

func TestConsumerStopPastTheDrainTimeoutCancelsTheHandler(t *testing.T) {
	server := newSessionsServer(session("s1", "L1"))
	entered := make(chan struct{})
	cancelled := make(chan struct{})
	consumer, _ := newConsumer(t, server, &SessionQueueConsumerOptions{MaxConcurrentSessions: 1, DrainTimeout: 50 * time.Millisecond},
		func(ctx context.Context, msg SessionMessage) error {
			close(entered)
			<-ctx.Done()
			close(cancelled)
			return ctx.Err()
		})
	consumer.Start(bg)
	<-entered

	started := time.Now()
	err := consumer.Stop(bg)

	if !errors.Is(err, context.DeadlineExceeded) {
		t.Fatalf("want context.DeadlineExceeded, got %v", err)
	}
	if time.Since(started) > 2*time.Second {
		t.Fatal("Stop overran the drain timeout")
	}
	select {
	case <-cancelled:
	case <-time.After(2 * time.Second):
		t.Fatal("handler context was never cancelled")
	}
}

func TestConsumerStopsWhenTheStartContextIsCancelled(t *testing.T) {
	server := newSessionsServer()
	consumer, sleeps := newConsumer(t, server, oneSlot(), func(context.Context, SessionMessage) error { return nil })
	ctx, cancel := context.WithCancel(bg)

	consumer.Start(ctx)
	sleeps.waitFor(t, 1)
	cancel()

	select {
	case <-consumer.Done():
	case <-time.After(5 * time.Second):
		t.Fatal("consumer did not stop")
	}
}

func TestConsumerTargetSessionIDRequiresOneSlot(t *testing.T) {
	_, err := NewSessionQueueConsumer(&Client{}, "q", func(context.Context, SessionMessage) error { return nil },
		&SessionQueueConsumerOptions{TargetSessionID: "s1", MaxConcurrentSessions: 2})

	if err == nil {
		t.Fatal("want an error")
	}
}

func TestConsumerRunsMaxConcurrentSessionsSlots(t *testing.T) {
	server := newSessionsServer(session("s1", "L1"), session("s2", "L2"), session("s3", "L3"))
	var inHandler, peak atomic.Int32
	release := make(chan struct{})
	consumer, _ := newConsumer(t, server, &SessionQueueConsumerOptions{MaxConcurrentSessions: 2},
		func(context.Context, SessionMessage) error {
			n := inHandler.Add(1)
			for {
				p := peak.Load()
				if n <= p || peak.CompareAndSwap(p, n) {
					break
				}
			}
			<-release
			inHandler.Add(-1)
			return nil
		})

	consumer.Start(bg)
	deadline := time.Now().Add(5 * time.Second)
	for peak.Load() < 2 && time.Now().Before(deadline) {
		time.Sleep(5 * time.Millisecond)
	}
	time.Sleep(50 * time.Millisecond)
	close(release)

	if p := peak.Load(); p != 2 {
		t.Fatalf("peak concurrent handlers = %d, want 2", p)
	}
}

func TestConsumerIdleStopHalfClosesTheStreamAndReturnsPromptly(t *testing.T) {
	ended := make(chan error, 1)
	client := newGRPCClient(t, &fakeServer{consume: func(stream pb.DaprMQ_ConsumeSessionServer) error {
		if _, err := stream.Recv(); err != nil {
			return err
		}
		_ = stream.Send(assigned("s1"))
		_, err := stream.Recv()
		ended <- err // io.EOF on a half-close; a cancellation error otherwise
		return nil
	}}, nil)
	consumer, err := NewSessionQueueConsumer(client, "q", func(context.Context, SessionMessage) error { return nil }, oneSlot())
	if err != nil {
		t.Fatal(err)
	}
	consumer.Start(bg)
	time.Sleep(50 * time.Millisecond)

	started := time.Now()
	if err := consumer.Stop(bg); err != nil {
		t.Fatal(err)
	}

	if time.Since(started) > time.Second {
		t.Fatal("idle Stop was not prompt")
	}
	if got := <-ended; !errors.Is(got, io.EOF) {
		t.Fatalf("stream ended with %v, want a half-close", got)
	}
}

func TestConsumerStopDoesNotStartAPrefetchedMessage(t *testing.T) {
	server := newSessionsServer(session("s1", "L1", "L2"))
	entered := make(chan struct{})
	var handled atomic.Int32
	consumer, _ := newConsumer(t, server, &SessionQueueConsumerOptions{MaxConcurrentSessions: 1, PrefetchCount: 2},
		func(context.Context, SessionMessage) error {
			if handled.Add(1) == 1 {
				close(entered)
				time.Sleep(100 * time.Millisecond)
			}
			return nil
		})
	consumer.Start(bg)
	<-entered

	if err := consumer.Stop(bg); err != nil {
		t.Fatal(err)
	}

	if n := handled.Load(); n != 1 {
		t.Fatalf("handled %d messages, want 1", n)
	}
	if got := <-server.settled; got.GetAck().GetLockId() != "L1" {
		t.Fatalf("settled = %+v", got)
	}
}

func TestConsumerCancelsTheHandlerWhenItsSessionIsLost(t *testing.T) {
	running := make(chan struct{})
	settled := make(chan *pb.ConsumeSessionRequest, 4)
	var calls atomic.Int32
	client := newGRPCClient(t, &fakeServer{consume: func(stream pb.DaprMQ_ConsumeSessionServer) error {
		if _, err := stream.Recv(); err != nil {
			return err
		}
		if calls.Add(1) > 1 {
			return stream.Send(sessionError("NO_SESSIONS_AVAILABLE", "none"))
		}
		for _, f := range session("s1", "L1", "L2") {
			if err := stream.Send(f); err != nil {
				return err
			}
		}
		<-running
		if err := stream.Send(sessionLost("lease expired")); err != nil {
			return err
		}
		for {
			req, err := stream.Recv()
			if err != nil {
				return nil
			}
			settled <- req
		}
	}}, nil)
	handled := make(chan [2]string, 2)
	consumer, err := NewSessionQueueConsumer(client, "q", func(ctx context.Context, msg SessionMessage) error {
		close(running)
		select {
		case <-ctx.Done():
		case <-time.After(5 * time.Second):
		}
		handled <- [2]string{msg.LockID, msg.LockLostReason()}
		return ctx.Err()
	}, &SessionQueueConsumerOptions{MaxConcurrentSessions: 1, PrefetchCount: 2})
	if err != nil {
		t.Fatal(err)
	}
	consumer.Start(bg)

	if got := recv(t, handled, "the handler to be cancelled"); got != [2]string{"L1", "SESSION_LOST"} {
		t.Fatalf("handled = %v", got)
	}
	if err := consumer.Stop(bg); err != nil {
		t.Fatal(err)
	}
	if len(handled) != 0 || len(settled) != 0 {
		t.Fatal("a message of a lost session was handled or settled")
	}
}

// --- Resuming a session on another stream ---

// sessionStreams scripts a server's ConsumeSession streams in turn, each claiming or resuming session s1.
// Once they run out, there are no sessions to claim. Settlements are recorded by stream.
type sessionStreams struct {
	scripts []func(stream pb.DaprMQ_ConsumeSessionServer) error

	mu       sync.Mutex
	starts   []*pb.ConsumeSessionStart
	settles  []string
	stopping [][]string
}

func (s *sessionStreams) consume(stream pb.DaprMQ_ConsumeSessionServer) error {
	first, err := stream.Recv()
	if err != nil {
		return err
	}
	s.mu.Lock()
	s.starts = append(s.starts, first.GetStart())
	n := len(s.starts)
	s.mu.Unlock()
	if n > len(s.scripts) {
		return stream.Send(sessionError("NO_SESSIONS_AVAILABLE", "none"))
	}

	closed := make(chan struct{})
	go func() {
		defer close(closed)
		for {
			req, err := stream.Recv()
			if err != nil {
				return
			}
			s.mu.Lock()
			on := " on " + strconv.Itoa(n)
			switch p := req.Payload.(type) {
			case *pb.ConsumeSessionRequest_Ack:
				s.settles = append(s.settles, "ack "+p.Ack.LockId+on)
			case *pb.ConsumeSessionRequest_Nack:
				s.settles = append(s.settles, "nack "+p.Nack.LockId+on)
			case *pb.ConsumeSessionRequest_DeadLetter:
				s.settles = append(s.settles, "dead-letter "+p.DeadLetter.LockId+on)
			case *pb.ConsumeSessionRequest_Stopping:
				s.stopping = append(s.stopping, p.Stopping.RunningLockIds)
			}
			s.mu.Unlock()
		}
	}()
	script := make(chan error, 1)
	go func() { script <- s.scripts[n-1](stream) }()
	select {
	case err := <-script:
		return err
	case <-closed:
		return nil
	}
}

func (s *sessionStreams) started() []*pb.ConsumeSessionStart {
	s.mu.Lock()
	defer s.mu.Unlock()
	return slices.Clone(s.starts)
}

func (s *sessionStreams) settled() []string {
	s.mu.Lock()
	defer s.mu.Unlock()
	return slices.Clone(s.settles)
}

func (s *sessionStreams) requireSettled(t *testing.T, want ...string) {
	t.Helper()
	eventually(t, "the settlements", func() bool { return len(s.settled()) >= len(want) })
	if got := s.settled(); !slices.Equal(got, want) {
		t.Fatalf("settled %v, want %v", got, want)
	}
}

func eventually(t *testing.T, what string, done func() bool) {
	t.Helper()
	for deadline := time.Now().Add(5 * time.Second); !done(); time.Sleep(2 * time.Millisecond) {
		if time.Now().After(deadline) {
			t.Fatalf("timed out waiting for %s", what)
		}
	}
}

// deliverThen assigns s1, delivers the items, and then ends the stream with err once told to.
func deliverThen(end <-chan struct{}, err error, lockIDs ...string) func(pb.DaprMQ_ConsumeSessionServer) error {
	return func(stream pb.DaprMQ_ConsumeSessionServer) error {
		for _, f := range session("s1", lockIDs...) {
			if err := stream.Send(f); err != nil {
				return err
			}
		}
		select {
		case <-end:
			return err
		case <-stream.Context().Done():
			return nil
		}
	}
}

// drainThen is a server that shuts down once told to: it says so, and waits for the client to close the stream.
func drainThen(end <-chan struct{}, lockIDs ...string) func(pb.DaprMQ_ConsumeSessionServer) error {
	return func(stream pb.DaprMQ_ConsumeSessionServer) error {
		if err := deliverThen(end, nil, lockIDs...)(stream); err != nil {
			return err
		}
		_ = stream.Send(&pb.ConsumeSessionResponse{Payload: &pb.ConsumeSessionResponse_Draining{Draining: &pb.ConsumeSessionDraining{}}})
		// Lost on the way, as far as the client is concerned: the server returns it.
		_ = stream.Send(delivered("LATE", `{}`))
		<-stream.Context().Done()
		return nil
	}
}

func staysOpen(lockIDs ...string) func(pb.DaprMQ_ConsumeSessionServer) error {
	return deliverThen(nil, nil, lockIDs...)
}

var errBroken = status.Error(codes.Unavailable, "connection reset")

func startSessionConsumer(t *testing.T, server *sessionStreams, options SessionQueueConsumerOptions, sleep func(context.Context, time.Duration) error, handler SessionHandler) *SessionQueueConsumer {
	t.Helper()
	options.MaxConcurrentSessions, options.PrefetchCount = 1, 2
	client := newGRPCClient(t, &fakeServer{consume: server.consume}, nil)
	consumer, err := NewSessionQueueConsumer(client, "q", handler, &options)
	if err != nil {
		t.Fatal(err)
	}
	if sleep == nil {
		sleep = (&recordedSleeps{}).sleep
	}
	consumer.sleep = sleep
	t.Cleanup(func() {
		ctx, cancel := context.WithTimeout(bg, 5*time.Second)
		defer cancel()
		_ = consumer.Stop(ctx)
	})
	consumer.Start(bg)
	return consumer
}

func TestConsumerStreamEndsUnderAHandlerItCarriesOnAndSettlesOnTheStreamThatResumedTheSession(t *testing.T) {
	for name, first := range map[string]func(end <-chan struct{}, lockIDs ...string) func(pb.DaprMQ_ConsumeSessionServer) error{
		"broken": func(end <-chan struct{}, lockIDs ...string) func(pb.DaprMQ_ConsumeSessionServer) error {
			return deliverThen(end, errBroken, lockIDs...)
		},
		"server shutting down": drainThen,
	} {
		t.Run(name, func(t *testing.T) {
			end, finish := make(chan struct{}), make(chan struct{})
			server := &sessionStreams{scripts: []func(pb.DaprMQ_ConsumeSessionServer) error{first(end, "L1", "L2"), staysOpen("L3")}}
			handled, reasons := make(chan string, 8), make(chan string, 8)
			startSessionConsumer(t, server, SessionQueueConsumerOptions{}, nil, func(ctx context.Context, msg SessionMessage) error {
				handled <- msg.LockID
				if msg.LockID == "L1" {
					<-finish
				}
				reasons <- msg.LockLostReason()
				return ctx.Err()
			})
			if got := recv(t, handled, "L1"); got != "L1" {
				t.Fatal(got)
			}

			close(end)
			eventually(t, "the session to be resumed", func() bool { return len(server.started()) == 2 })
			close(finish)

			server.requireSettled(t, "ack L1 on 2", "ack L2 on 2", "ack L3 on 2")
			starts := server.started()
			if starts[0].ResumeToken != "" {
				t.Fatalf("first start = %+v", starts[0])
			}
			if s := starts[1]; s.GetSessionId() != "s1" || s.ResumeToken != "T" || !slices.Equal(s.HeldLockIds, []string{"L1", "L2"}) {
				t.Fatalf("resuming start = %+v", s)
			}
			if a, b := recv(t, handled, "L2"), recv(t, handled, "L3"); a != "L2" || b != "L3" || len(handled) != 0 {
				t.Fatalf("handled %s, %s and %d more", a, b, len(handled))
			}
			for range 3 {
				if r := recv(t, reasons, "a reason"); r != "" {
					t.Fatalf("lost reason = %s", r)
				}
			}
		})
	}
}

func TestConsumerHandlerFinishesWhileDisconnectedItsAckIsSentOnTheNextStreamAndNothingElseStartsUntilThen(t *testing.T) {
	end, finish, reconnect := make(chan struct{}), make(chan struct{}), make(chan struct{})
	server := &sessionStreams{scripts: []func(pb.DaprMQ_ConsumeSessionServer) error{deliverThen(end, errBroken, "L1", "L2"), staysOpen()}}
	waiting := make(chan struct{}, 8)
	sleep := func(ctx context.Context, _ time.Duration) error {
		waiting <- struct{}{}
		select {
		case <-reconnect:
			return nil
		case <-ctx.Done():
			return ctx.Err()
		}
	}
	handled := make(chan string, 8)
	startSessionConsumer(t, server, SessionQueueConsumerOptions{}, sleep, func(_ context.Context, msg SessionMessage) error {
		handled <- msg.LockID
		<-finish
		return nil
	})
	recv(t, handled, "L1")
	close(end)
	recv(t, waiting, "the stream to break")

	close(finish)
	time.Sleep(100 * time.Millisecond)
	if len(handled) != 0 || len(server.settled()) != 0 {
		t.Fatalf("handled %d more, settled %v while disconnected", len(handled), server.settled())
	}

	close(reconnect)
	server.requireSettled(t, "ack L1 on 2", "ack L2 on 2")
}

func TestConsumerAckSentJustBeforeTheBreakIsSentAgainAsItMayNotHaveArrived(t *testing.T) {
	end := make(chan struct{})
	rejected := make(chan struct{})
	server := &sessionStreams{scripts: []func(pb.DaprMQ_ConsumeSessionServer) error{
		deliverThen(end, errBroken, "L1"),
		func(stream pb.DaprMQ_ConsumeSessionServer) error {
			_ = stream.Send(assigned("s1"))
			<-rejected
			_ = stream.Send(settleRejected("L1", "LOCK_NOT_FOUND")) // it had arrived after all
			<-stream.Context().Done()
			return nil
		}}}
	startSessionConsumer(t, server, SessionQueueConsumerOptions{}, nil, func(context.Context, SessionMessage) error { return nil })
	server.requireSettled(t, "ack L1 on 1")

	close(end)

	server.requireSettled(t, "ack L1 on 1", "ack L1 on 2")
	close(rejected)
	time.Sleep(50 * time.Millisecond)
	if n := len(server.started()); n != 2 {
		t.Fatalf("opened %d streams: that's no reason to let the session go", n)
	}
}

func TestConsumerNotReconnectedWithinTheLeaseCancelsTheHandlerAndClaimsAnew(t *testing.T) {
	now := make(chan struct{})
	close(now)
	refused := func(pb.DaprMQ_ConsumeSessionServer) error { return errBroken }
	server := &sessionStreams{scripts: []func(pb.DaprMQ_ConsumeSessionServer) error{deliverThen(now, errBroken, "L1")}}
	for range 400 {
		server.scripts = append(server.scripts, refused)
	}
	sleep := func(ctx context.Context, _ time.Duration) error { return sleep(ctx, 20*time.Millisecond) }
	lost := make(chan string, 1)
	startSessionConsumer(t, server, SessionQueueConsumerOptions{LeaseDuration: time.Second}, sleep, func(ctx context.Context, msg SessionMessage) error {
		<-ctx.Done()
		lost <- msg.LockLostReason()
		return ctx.Err()
	})

	if got := recv(t, lost, "the handler to be cancelled"); got != "STREAM_LOST" {
		t.Fatalf("lost reason = %q", got)
	}
	eventually(t, "a new claim", func() bool {
		starts := server.started()
		last := starts[len(starts)-1]
		return last.SessionId == nil && last.ResumeToken == ""
	})
	if s := server.started(); len(s) < 3 || s[1].ResumeToken != "T" || s[2].ResumeToken != "T" {
		t.Fatalf("it should have kept trying to resume: %v", s)
	}
}

func TestConsumerSessionLostWhileResumingTellsTheHandlerAndClaimsAnew(t *testing.T) {
	now := make(chan struct{})
	close(now)
	server := &sessionStreams{scripts: []func(pb.DaprMQ_ConsumeSessionServer) error{
		deliverThen(now, errBroken, "L1"),
		func(stream pb.DaprMQ_ConsumeSessionServer) error { return stream.Send(sessionLost("lease ran out")) },
	}}
	lost := make(chan string, 1)
	startSessionConsumer(t, server, SessionQueueConsumerOptions{}, nil, func(ctx context.Context, msg SessionMessage) error {
		<-ctx.Done()
		lost <- msg.LockLostReason()
		return nil
	})

	if got := recv(t, lost, "the handler to be cancelled"); got != "SESSION_LOST" {
		t.Fatalf("lost reason = %q", got)
	}
	eventually(t, "a new claim", func() bool { return len(server.started()) > 2 })
	if s := server.started()[2]; s.SessionId != nil || s.ResumeToken != "" {
		t.Fatalf("claimed anew with %+v", s)
	}
	if got := server.settled(); len(got) != 0 {
		t.Fatalf("settled %v", got)
	}
}

func TestConsumerStoppedWhileDisconnectedStillAcksThroughTheNextStream(t *testing.T) {
	end, finish := make(chan struct{}), make(chan struct{})
	server := &sessionStreams{scripts: []func(pb.DaprMQ_ConsumeSessionServer) error{deliverThen(end, errBroken, "L1", "L2"), staysOpen()}}
	started := make(chan string, 8)
	consumer := startSessionConsumer(t, server, SessionQueueConsumerOptions{}, nil, func(_ context.Context, msg SessionMessage) error {
		started <- msg.LockID
		<-finish
		return nil
	})
	recv(t, started, "L1")

	stopped := make(chan error, 1)
	go func() { stopped <- consumer.Stop(bg) }()
	stopping := func() [][]string {
		server.mu.Lock()
		defer server.mu.Unlock()
		return slices.Clone(server.stopping)
	}
	eventually(t, "the server to be told", func() bool { return len(stopping()) == 1 })
	close(end)
	eventually(t, "the next stream to be told", func() bool { return len(stopping()) == 2 })
	for _, running := range stopping() {
		if !slices.Equal(running, []string{"L1"}) { // L2 is the server's to return
			t.Fatalf("running = %v", running)
		}
	}
	close(finish)

	if err := recv(t, stopped, "Stop"); err != nil {
		t.Fatal(err)
	}
	server.requireSettled(t, "ack L1 on 2")
	if len(started) != 0 {
		t.Fatal("L2 was started after Stop")
	}
}

func TestConsumerSettleRejectedLetsTheSessionGoSoTheItemIsDeliveredAgainInOrder(t *testing.T) {
	settled := make(chan struct{})
	server := &sessionStreams{scripts: []func(pb.DaprMQ_ConsumeSessionServer) error{
		func(stream pb.DaprMQ_ConsumeSessionServer) error {
			_ = stream.Send(assigned("s1"))
			_ = stream.Send(delivered("L1", `{}`))
			<-settled
			_ = stream.Send(settleRejected("L1", "DLQ_ENQUEUE_FAILED"))
			<-stream.Context().Done()
			return nil
		}}}
	startSessionConsumer(t, server, SessionQueueConsumerOptions{}, nil, func(context.Context, SessionMessage) error { return errors.New("boom") })
	server.requireSettled(t, "dead-letter L1 on 1")

	close(settled)

	eventually(t, "a new claim", func() bool { return len(server.started()) > 1 })
	if s := server.started()[1]; s.ResumeToken != "" || s.SessionId != nil {
		t.Fatalf("it should have let the session go: %+v", s)
	}
}
