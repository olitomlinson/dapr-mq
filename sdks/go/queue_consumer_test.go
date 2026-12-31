package daprmq

import (
	"context"
	"errors"
	"io"
	"slices"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/olitomlinson/dapr-mq/sdks/go/internal/pb"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// queueStreams answers each Consume call with the next scripted stream; once the script runs
// out, the last one repeats. A stream sends its deliveries, then either breaks or records
// settlements until the client half-closes. Started and Stopping frames are recorded apart.
type queueStreams struct {
	mu      sync.Mutex
	scripts []streamScript
	starts  chan *pb.ConsumeStart
	settled chan *pb.ConsumeRequest
	started chan string
	stopped chan []string // each Stopping frame's running locks
	closed  chan bool     // how each stream ended: true if the client half-closed it
	calls   atomic.Int32
}

type streamScript struct {
	frames []*pb.ConsumeResponse
	broken bool                     // end the stream with an error straight after the frames
	then   chan *pb.ConsumeResponse // frames to send later; closing it breaks the stream
}

func newQueueStreams(scripts ...streamScript) *queueStreams {
	return &queueStreams{scripts: scripts, starts: make(chan *pb.ConsumeStart, 16), settled: make(chan *pb.ConsumeRequest, 64),
		started: make(chan string, 64), stopped: make(chan []string, 16), closed: make(chan bool, 16)}
}

func deliveries(lockIDs ...string) streamScript {
	s := streamScript{}
	for _, l := range lockIDs {
		s.frames = append(s.frames, queueDelivered(l, `{"lock":"`+l+`"}`, 1))
	}
	return s
}

func (q *queueStreams) consume(stream pb.DaprMQ_ConsumeServer) error {
	first, err := stream.Recv()
	if err != nil {
		return err
	}
	q.starts <- first.GetStart()
	q.mu.Lock()
	script := q.scripts[min(int(q.calls.Add(1))-1, len(q.scripts)-1)]
	q.mu.Unlock()
	for _, f := range script.frames {
		if err := stream.Send(f); err != nil {
			return err
		}
	}
	if script.broken {
		return status.Error(codes.Unavailable, "stream broke")
	}
	ended := make(chan struct{})
	go func() {
		defer close(ended)
		for {
			req, err := stream.Recv()
			switch {
			case err != nil:
				q.closed <- errors.Is(err, io.EOF)
				return
			case req.GetStarted() != nil:
				for _, l := range req.GetStarted().LockIds {
					q.started <- l
				}
			case req.GetStopping() != nil:
				q.stopped <- req.GetStopping().RunningLockIds
			default:
				q.settled <- req
			}
		}
	}()
	for {
		select {
		case <-ended:
			return nil
		case f, ok := <-script.then:
			if !ok {
				return status.Error(codes.Unavailable, "stream broke")
			}
			if err := stream.Send(f); err != nil {
				return err
			}
		}
	}
}

func (q *queueStreams) nextSettled(t *testing.T) *pb.ConsumeRequest {
	t.Helper()
	select {
	case req := <-q.settled:
		return req
	case <-time.After(5 * time.Second):
		t.Fatal("no settlement frame")
		return nil
	}
}

func newQueueConsumer(t *testing.T, server *queueStreams, options *QueueConsumerOptions, handler QueueHandler) (*QueueConsumer, *recordedSleeps) {
	t.Helper()
	client := newGRPCClient(t, &fakeServer{consumeQueue: server.consume}, nil)
	consumer := NewQueueConsumer(client, "q", handler, options)
	sleeps := &recordedSleeps{}
	consumer.sleep = sleeps.sleep
	t.Cleanup(func() { _ = consumer.Stop(context.Background()) })
	return consumer, sleeps
}

func TestQueueConsumerOpensTheStreamWithTheDefaults(t *testing.T) {
	server := newQueueStreams(deliveries())
	consumer, _ := newQueueConsumer(t, server, nil, func(context.Context, QueueMessage) error { return nil })
	consumer.Start(bg)

	start := <-server.starts
	if start.QueueId != "q" || start.PrefetchCount != 100 || start.LockTtlSeconds != 30 || !start.AllowCompetingConsumers ||
		start.LockRenewal != pb.ConsumeLockRenewal_RENEW_STARTED || start.MaxRenewalSeconds != 300 || !start.KeepLocksOnBreak {
		t.Fatalf("start = %+v", start)
	}
}

func TestQueueConsumerAcksOnSuccessAndPassesTheDelivery(t *testing.T) {
	server := newQueueStreams(streamScript{frames: []*pb.ConsumeResponse{queueDelivered("L1", `{"n":1}`, 3)}})
	got := make(chan QueueMessage, 1)
	consumer, _ := newQueueConsumer(t, server, nil, func(_ context.Context, msg QueueMessage) error {
		got <- msg
		return nil
	})
	consumer.Start(bg)

	if ack := server.nextSettled(t).GetAck(); ack.GetLockId() != "L1" {
		t.Fatalf("want an ack of L1, got %+v", ack)
	}
	msg := <-got
	if msg.QueueID != "q" || msg.LockID != "L1" || msg.Text != `{"n":1}` || msg.Priority != 1 || msg.DeliveryCount != 3 {
		t.Fatalf("msg = %+v", msg)
	}
}

func TestQueueConsumerNacksAFailedMessageByDefault(t *testing.T) {
	server := newQueueStreams(deliveries("L1"))
	consumer, _ := newQueueConsumer(t, server, nil, func(context.Context, QueueMessage) error { return errors.New("boom") })
	consumer.Start(bg)

	if nack := server.nextSettled(t).GetNack(); nack.GetLockId() != "L1" {
		t.Fatalf("want a nack of L1, got %+v", nack)
	}
}

func TestQueueConsumerDeadLettersAFailedMessageWhenConfigured(t *testing.T) {
	server := newQueueStreams(deliveries("L1"))
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{OnHandlerError: DeadLetterQueueMessage},
		func(context.Context, QueueMessage) error { return errors.New("boom") })
	consumer.Start(bg)

	if dl := server.nextSettled(t).GetDeadLetter(); dl.GetLockId() != "L1" {
		t.Fatalf("want a dead-letter of L1, got %+v", dl)
	}
}

func TestQueueConsumerPacesNacksAtMaxRetriableErrorsPerSec(t *testing.T) {
	server := newQueueStreams(deliveries("L1", "L2", "L3"))
	consumer, sleeps := newQueueConsumer(t, server, &QueueConsumerOptions{StrictOrder: true},
		func(context.Context, QueueMessage) error { return errors.New("boom") })
	consumer.Start(bg)
	for range 3 {
		server.nextSettled(t)
	}

	// The first nack goes straight away; each later one waits for its own slot, 100 ms after the
	// previous one (the recorded sleep doesn't pass that time).
	waits := sleeps.waitFor(t, 2)
	if waits[0] < 50*time.Millisecond || waits[0] > 100*time.Millisecond || waits[1] < 150*time.Millisecond || waits[1] > 200*time.Millisecond {
		t.Fatalf("pacing waits = %v", waits)
	}
}

func TestQueueConsumerNeverExceedsMaxConcurrentHandlers(t *testing.T) {
	server := newQueueStreams(deliveries("L1", "L2", "L3", "L4", "L5", "L6"))
	var running, peak atomic.Int32
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{MaxConcurrentHandlers: 2}, func(context.Context, QueueMessage) error {
		n := running.Add(1)
		for {
			p := peak.Load()
			if n <= p || peak.CompareAndSwap(p, n) {
				break
			}
		}
		time.Sleep(30 * time.Millisecond)
		running.Add(-1)
		return nil
	})
	consumer.Start(bg)
	for range 6 {
		server.nextSettled(t)
	}

	if peak.Load() != 2 {
		t.Fatalf("peak concurrent handlers = %d", peak.Load())
	}
}

func TestQueueConsumerStrictOrderUsesAWindowOfOneWithoutCompetingConsumers(t *testing.T) {
	server := newQueueStreams(deliveries("L1", "L2", "L3"))
	var running, peak atomic.Int32
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{StrictOrder: true}, func(context.Context, QueueMessage) error {
		peak.Store(max(peak.Load(), running.Add(1)))
		time.Sleep(10 * time.Millisecond)
		running.Add(-1)
		return nil
	})
	consumer.Start(bg)

	start := <-server.starts
	var order []string
	for range 3 {
		order = append(order, server.nextSettled(t).GetAck().GetLockId())
	}
	if start.PrefetchCount != 1 || start.AllowCompetingConsumers || peak.Load() != 1 || !slices.Equal(order, []string{"L1", "L2", "L3"}) {
		t.Fatalf("start = %+v, peak = %d, order = %v", start, peak.Load(), order)
	}
}

func TestQueueConsumerStopLetsARunningHandlerAckAndStartsNoMore(t *testing.T) {
	server := newQueueStreams(deliveries("L1", "L2"))
	entered := make(chan string, 2)
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{MaxConcurrentHandlers: 1}, func(_ context.Context, msg QueueMessage) error {
		entered <- msg.LockID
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
		t.Fatal("Stop returned before the running message was acked")
	}
	if len(entered) != 0 || len(server.settled) != 0 {
		t.Fatal("a prefetched message was started after Stop")
	}
}

func TestQueueConsumerStopPastTheDrainTimeoutCancelsTheHandler(t *testing.T) {
	server := newQueueStreams(deliveries("L1"))
	entered := make(chan struct{})
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{DrainTimeout: 50 * time.Millisecond},
		func(ctx context.Context, _ QueueMessage) error {
			close(entered)
			<-ctx.Done()
			return ctx.Err()
		})
	consumer.Start(bg)
	<-entered

	if err := consumer.Stop(bg); !errors.Is(err, context.DeadlineExceeded) {
		t.Fatalf("want context.DeadlineExceeded, got %v", err)
	}
}

func TestQueueConsumerReopensABrokenStreamBackingOffUntilADeliveryResetsIt(t *testing.T) {
	broken := streamScript{broken: true}
	deliveringThenBroken := deliveries("L1")
	deliveringThenBroken.broken = true
	server := newQueueStreams(broken, broken, deliveringThenBroken, broken, deliveries())
	consumer, sleeps := newQueueConsumer(t, server, &QueueConsumerOptions{MinBackoff: time.Second, MaxBackoff: time.Minute},
		func(context.Context, QueueMessage) error { return nil })
	consumer.Start(bg)

	got := sleeps.waitFor(t, 4)
	// A stream that delivered is reopened at once, but for a short random delay.
	if got[0] != time.Second || got[1] != 2*time.Second || got[2] > 500*time.Millisecond || got[3] != time.Second {
		t.Fatalf("backoff = %v", got)
	}
}

func TestQueueConsumerWindowDefaultsToTheHandlerCount(t *testing.T) {
	server := newQueueStreams(deliveries())
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{MaxConcurrentHandlers: 7}, func(context.Context, QueueMessage) error { return nil })
	consumer.Start(bg)

	if start := <-server.starts; start.PrefetchCount != 7 { // nothing waits locked, unrenewed
		t.Fatalf("prefetch = %d", start.PrefetchCount)
	}
}

func lockLost(lockID, reason string) *pb.ConsumeResponse {
	return &pb.ConsumeResponse{Payload: &pb.ConsumeResponse_LockLost{LockLost: &pb.ConsumeLockLost{LockId: lockID, Reason: reason}}}
}

func recv[T any](t *testing.T, ch <-chan T, what string) T {
	t.Helper()
	select {
	case v := <-ch:
		return v
	case <-time.After(5 * time.Second):
		t.Fatalf("timed out waiting for %s", what)
		panic("unreachable")
	}
}

func heldIDs(start *pb.ConsumeStart) (ids []string) {
	for _, l := range start.HeldLocks {
		ids = append(ids, l.LockId)
	}
	return ids
}

func TestQueueConsumerLockLostCancelsOnlyThatHandlerAndDropsAWaitingMessage(t *testing.T) {
	script := deliveries("L1", "L2", "L3")
	script.then = make(chan *pb.ConsumeResponse)
	server := newQueueStreams(script)
	reasons := make(chan string, 1)
	finish := make(chan struct{})
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{MaxConcurrentHandlers: 1, MaxActiveMessages: 3}, func(ctx context.Context, msg QueueMessage) error {
		if msg.LockID != "L1" {
			return nil
		}
		if msg.LockLostReason() != "" {
			t.Error("the lock is still held")
		}
		<-ctx.Done()
		reasons <- msg.LockLostReason()
		<-finish
		return ctx.Err()
	})
	consumer.Start(bg)
	if got := recv(t, server.started, "L1 to be reported started"); got != "L1" {
		t.Fatalf("started = %s", got)
	}

	script.then <- lockLost("L2", "NOT_STARTED") // read even though the only handler is busy
	script.then <- lockLost("L1", "RENEWAL_LIMIT")
	if got := recv(t, reasons, "the handler to be cancelled"); got != "RENEWAL_LIMIT" {
		t.Fatalf("reason = %q", got)
	}
	close(finish)

	// Neither L1 (lost, so not nacked) nor L2 (never started) is settled.
	if got := server.nextSettled(t); got.GetAck().GetLockId() != "L3" {
		t.Fatalf("settled = %+v", got)
	}
}

func TestQueueConsumerReclaimsItsLocksUnderARunningHandlerWhenTheStreamBreaks(t *testing.T) {
	first := deliveries("L1", "L2")
	first.then = make(chan *pb.ConsumeResponse)
	server := newQueueStreams(first, deliveries())
	var mu sync.Mutex
	var handled []string
	finish := make(chan struct{})
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{MaxConcurrentHandlers: 1, MaxActiveMessages: 2}, func(ctx context.Context, msg QueueMessage) error {
		mu.Lock()
		handled = append(handled, msg.LockID)
		mu.Unlock()
		select {
		case <-finish:
			return nil
		case <-ctx.Done():
			return ctx.Err()
		}
	})
	consumer.Start(bg)
	<-server.starts
	recv(t, server.started, "L1 to start")
	time.Sleep(50 * time.Millisecond) // for L2 to arrive and wait
	close(first.then)

	second := recv(t, server.starts, "the stream to reopen under the running handler")
	if got := heldIDs(second); !slices.Equal(got, []string{"L1", "L2"}) || second.HeldLocks[0].StartedSecondsAgo == nil || second.HeldLocks[1].StartedSecondsAgo != nil {
		t.Fatalf("held = %+v", second.HeldLocks)
	}
	close(finish)
	if a, b := server.nextSettled(t).GetAck().GetLockId(), server.nextSettled(t).GetAck().GetLockId(); a != "L1" || b != "L2" {
		t.Fatalf("acked %s, %s", a, b)
	}
	mu.Lock()
	defer mu.Unlock()
	if !slices.Equal(handled, []string{"L1", "L2"}) { // neither ran twice
		t.Fatalf("handled = %v", handled)
	}
}

// heldSleep makes the consumer's reconnect wait last until the test releases it.
func heldSleep(consumer *QueueConsumer) (waiting chan struct{}, release chan struct{}) {
	waiting, release = make(chan struct{}, 16), make(chan struct{})
	consumer.sleep = func(ctx context.Context, _ time.Duration) error {
		waiting <- struct{}{}
		select {
		case <-release:
			return nil
		case <-ctx.Done():
			return ctx.Err()
		}
	}
	return waiting, release
}

func TestQueueConsumerSendsAnAckMadeWhileDisconnectedOnTheNextStreamEvenWhenStopping(t *testing.T) {
	first := deliveries("L1")
	first.then = make(chan *pb.ConsumeResponse)
	server := newQueueStreams(first, deliveries())
	finish := make(chan struct{})
	consumer, _ := newQueueConsumer(t, server, nil, func(context.Context, QueueMessage) error { <-finish; return nil })
	waiting, release := heldSleep(consumer)
	consumer.Start(bg)
	<-server.starts
	recv(t, server.started, "L1 to start")
	close(first.then)
	recv(t, waiting, "the consumer to notice the break")

	stopped := make(chan error, 1)
	go func() { stopped <- consumer.Stop(bg) }()
	close(finish)
	time.Sleep(50 * time.Millisecond)
	close(release)

	if err := recv(t, stopped, "Stop"); err != nil {
		t.Fatal(err)
	}
	if got := heldIDs(<-server.starts); !slices.Equal(got, []string{"L1"}) {
		t.Fatalf("held = %v", got)
	}
	// The server mustn't return the message before its ack arrives.
	if got := recv(t, server.stopped, "Stopping on the new stream"); !slices.Equal(got, []string{"L1"}) {
		t.Fatalf("still to settle = %v", got)
	}
	if got := server.nextSettled(t).GetAck().GetLockId(); got != "L1" {
		t.Fatalf("acked %s", got)
	}
}

func TestQueueConsumerResendsOnlyTheAcksTheServerMayHaveMissed(t *testing.T) {
	first := deliveries("L1", "L2", "L3")
	first.then = make(chan *pb.ConsumeResponse)
	server := newQueueStreams(first, deliveries())
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{MaxConcurrentHandlers: 1, MaxActiveMessages: 2}, func(context.Context, QueueMessage) error { return nil })
	consumer.Start(bg)
	<-server.starts
	for range 3 {
		server.nextSettled(t)
	}
	time.Sleep(50 * time.Millisecond)
	close(first.then)

	// L3 was delivered to a window of 2, so L1 had been settled by then.
	if got := heldIDs(recv(t, server.starts, "the stream to reopen")); !slices.Equal(got, []string{"L2", "L3"}) {
		t.Fatalf("held = %v", got)
	}
	if a, b := server.nextSettled(t).GetAck().GetLockId(), server.nextSettled(t).GetAck().GetLockId(); a != "L2" || b != "L3" {
		t.Fatalf("resent %s, %s", a, b)
	}
}

func TestQueueConsumerGivesUpOnItsLocksWhenItCantReconnectWithinTheLockTTL(t *testing.T) {
	first := deliveries("L1")
	first.then = make(chan *pb.ConsumeResponse)
	server := newQueueStreams(first, deliveries())
	reasons := make(chan string, 1)
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{LockTTL: 200 * time.Millisecond}, func(ctx context.Context, msg QueueMessage) error {
		<-ctx.Done()
		reasons <- msg.LockLostReason()
		return ctx.Err()
	})
	_, release := heldSleep(consumer)
	consumer.Start(bg)
	<-server.starts
	recv(t, server.started, "L1 to start")
	close(first.then)

	if got := recv(t, reasons, "the handler to be cancelled"); got != "STREAM_LOST" {
		t.Fatalf("reason = %q", got)
	}
	close(release)
	if got := heldIDs(recv(t, server.starts, "the stream to reopen")); len(got) != 0 {
		t.Fatalf("held = %v", got)
	}
}

func TestQueueConsumerMovesToAnotherServerWhenItsOwnIsDraining(t *testing.T) {
	first := deliveries("L1")
	first.then = make(chan *pb.ConsumeResponse, 1)
	server := newQueueStreams(first, deliveries())
	finish := make(chan struct{})
	consumer, _ := newQueueConsumer(t, server, nil, func(context.Context, QueueMessage) error { <-finish; return nil })
	consumer.Start(bg)
	<-server.starts
	recv(t, server.started, "L1 to start")
	first.then <- &pb.ConsumeResponse{Payload: &pb.ConsumeResponse_Draining{Draining: &pb.ConsumeDraining{}}}

	if !recv(t, server.closed, "the draining stream to end") {
		t.Fatal("the draining stream should be closed, not broken")
	}
	if got := heldIDs(recv(t, server.starts, "the next stream")); !slices.Equal(got, []string{"L1"}) {
		t.Fatalf("held = %v", got)
	}
	close(finish)
	if got := server.nextSettled(t).GetAck().GetLockId(); got != "L1" {
		t.Fatalf("acked %s", got)
	}
}

func TestQueueConsumerStopTellsTheServerWhatIsStillRunning(t *testing.T) {
	server := newQueueStreams(deliveries("L1", "L2"))
	finish := make(chan struct{})
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{MaxConcurrentHandlers: 1, MaxActiveMessages: 2}, func(context.Context, QueueMessage) error { <-finish; return nil })
	consumer.Start(bg)
	recv(t, server.started, "L1 to start")
	time.Sleep(50 * time.Millisecond)
	stopped := make(chan error, 1)
	go func() { stopped <- consumer.Stop(bg) }()

	if got := recv(t, server.stopped, "Stopping"); !slices.Equal(got, []string{"L1"}) {
		t.Fatalf("still to settle = %v", got)
	}
	close(finish)
	if err := recv(t, stopped, "Stop"); err != nil {
		t.Fatal(err)
	}
	if got := server.nextSettled(t).GetAck().GetLockId(); got != "L1" {
		t.Fatalf("acked %s", got)
	}
}

func TestQueueConsumerStopWithNothingRunningSaysStoppingBeforeItCloses(t *testing.T) {
	for range 20 { // the two are easy to send in either order
		server := newQueueStreams(deliveries())
		consumer, _ := newQueueConsumer(t, server, nil, func(context.Context, QueueMessage) error { return nil })
		consumer.Start(bg)
		<-server.starts
		if err := consumer.Stop(bg); err != nil {
			t.Fatal(err)
		}
		if len(server.stopped) != 1 {
			t.Fatal("closed without Stopping: messages on their way would count as delivered")
		}
	}
}

func TestQueueConsumerPastTheDrainTimeoutClosesTheStreamRatherThanBreakingIt(t *testing.T) {
	server := newQueueStreams(deliveries("L1"))
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{DrainTimeout: 50 * time.Millisecond}, func(ctx context.Context, _ QueueMessage) error {
		<-ctx.Done()
		return ctx.Err()
	})
	consumer.Start(bg)
	recv(t, server.started, "L1 to start")
	_ = consumer.Stop(bg)

	if !recv(t, server.closed, "the stream to end") {
		t.Fatal("a broken stream keeps its locks, so the message would wait for its lock to expire")
	}
}

func TestQueueConsumerStopGivesUpReconnectingAtTheDrainTimeout(t *testing.T) {
	first := deliveries("L1")
	first.then = make(chan *pb.ConsumeResponse)
	server := newQueueStreams(first)
	finish := make(chan struct{})
	consumer, _ := newQueueConsumer(t, server, &QueueConsumerOptions{DrainTimeout: 100 * time.Millisecond}, func(context.Context, QueueMessage) error { <-finish; return nil })
	waiting, _ := heldSleep(consumer)
	consumer.Start(bg)
	recv(t, server.started, "L1 to start")
	close(first.then)
	recv(t, waiting, "the consumer to notice the break")
	close(finish)

	stopped := make(chan error, 1)
	go func() { stopped <- consumer.Stop(bg) }()
	if err := recv(t, stopped, "Stop"); !errors.Is(err, context.DeadlineExceeded) {
		t.Fatalf("err = %v", err)
	}
}
