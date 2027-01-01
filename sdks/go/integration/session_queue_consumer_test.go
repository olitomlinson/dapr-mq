package integration

import (
	"context"
	"errors"
	"slices"
	"strconv"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	daprmq "github.com/olitomlinson/dapr-mq/sdks/go"
)

const (
	itemsPerSession    = 5
	slowHandlerSeconds = 300 * time.Millisecond
)

func TestK02_MultiSession_Preserves_Per_Session_Order_And_Isolates_Throughput(t *testing.T) {
	client := newClient(t, nil)
	queueID := newQueueID()
	ctx := context.Background()
	for seq := 1; seq <= itemsPerSession; seq++ {
		for _, sessionID := range []string{"fast", "slow"} {
			if _, err := client.Enqueue(ctx, queueID, []daprmq.EnqueueItem{{
				Text: jsonText(map[string]any{"sessionId": sessionID, "seq": seq}), SessionID: sessionID,
			}}, nil); err != nil {
				t.Fatal(err)
			}
		}
	}

	var mu sync.Mutex
	observed := map[string][]int{}
	done := map[string]chan struct{}{"fast": make(chan struct{}), "slow": make(chan struct{})}
	var fastCompletedAfter time.Duration
	started := time.Now()

	handler := func(ctx context.Context, msg daprmq.SessionMessage) error {
		if msg.SessionID == "slow" {
			time.Sleep(slowHandlerSeconds)
		}
		var item struct {
			Seq int `json:"seq"`
		}
		if err := msg.DecodeJSON(&item); err != nil {
			return err
		}
		mu.Lock()
		defer mu.Unlock()
		observed[msg.SessionID] = append(observed[msg.SessionID], item.Seq)
		if len(observed[msg.SessionID]) == itemsPerSession {
			if msg.SessionID == "fast" {
				fastCompletedAfter = time.Since(started)
			}
			close(done[msg.SessionID])
		}
		return nil
	}

	consumer, err := daprmq.NewSessionQueueConsumer(client, queueID, handler, &daprmq.SessionQueueConsumerOptions{
		MaxConcurrentSessions: 2,
		LeaseDuration:         30 * time.Second,
		PrefetchCount:         10,
		MinBackoff:            time.Second,
		MaxBackoff:            2 * time.Second,
	})
	if err != nil {
		t.Fatal(err)
	}
	consumer.Start(ctx)
	defer consumer.Stop(ctx)

	timeout := time.After(30 * time.Second)
	for _, sessionID := range []string{"fast", "slow"} {
		select {
		case <-done[sessionID]:
		case <-timeout:
			t.Fatalf("timed out; observed %v", observed)
		}
	}

	mu.Lock()
	defer mu.Unlock()
	expected := []int{1, 2, 3, 4, 5}
	if !slices.Equal(observed["fast"], expected) || !slices.Equal(observed["slow"], expected) {
		t.Fatalf("observed %v", observed)
	}
	// "slow" needs at least itemsPerSession * 0.3 s (sequential within its own stream); "fast"
	// must finish well inside that, proving the sessions run on independent streams and slots.
	if slowFloor := itemsPerSession * slowHandlerSeconds; fastCompletedAfter >= slowFloor {
		t.Fatalf("fast session took %s, expected well under slow's %s floor", fastCompletedAfter, slowFloor)
	}
}

func TestK09_Stop_Drains_In_Flight_Handlers_And_Releases_Sessions(t *testing.T) {
	client := newClient(t, nil)
	queueID := newQueueID()
	sessionID := "drain-on-stop"
	ctx := context.Background()
	if _, err := client.Enqueue(ctx, queueID, []daprmq.EnqueueItem{{Text: jsonText(map[string]any{"seq": 1}), SessionID: sessionID}}, nil); err != nil {
		t.Fatal(err)
	}

	entered := make(chan struct{})
	var completed, cancelled bool
	consumer, err := daprmq.NewSessionQueueConsumer(client, queueID, func(ctx context.Context, msg daprmq.SessionMessage) error {
		close(entered)
		time.Sleep(2 * time.Second) // Stop lands while this runs; it must not be cancelled
		cancelled = ctx.Err() != nil
		completed = true
		return nil
	}, &daprmq.SessionQueueConsumerOptions{MaxConcurrentSessions: 1})
	if err != nil {
		t.Fatal(err)
	}
	consumer.Start(ctx)
	select {
	case <-entered:
	case <-time.After(30 * time.Second):
		t.Fatal("handler never ran")
	}

	started := time.Now()
	if err := consumer.Stop(ctx); err != nil {
		t.Fatal(err)
	}

	if !completed || cancelled {
		t.Fatalf("completed = %v, cancelled = %v", completed, cancelled)
	}
	if time.Since(started) >= 30*time.Second {
		t.Fatal("Stop ran past DrainTimeout")
	}
	// The session is released by the time Stop returns, and the handler's ack was applied first.
	lease, err := client.AcceptSession(ctx, queueID, &daprmq.AcceptSessionOptions{SessionID: sessionID, LeaseDuration: time.Minute})
	if err != nil || lease == nil {
		t.Fatalf("AcceptSession = %v, %v", lease, err)
	}
	remaining, err := client.DequeueLocked(ctx, queueID+"-session-"+sessionID, &daprmq.DequeueLockedOptions{LeaseID: lease.LeaseID})
	if err != nil {
		t.Fatal(err)
	}
	if len(remaining.Items) != 0 {
		t.Fatalf("remaining = %+v", remaining.Items)
	}
}

func enqueueSession(t *testing.T, client *daprmq.Client, queueID, sessionID string, seqs ...int) {
	t.Helper()
	var items []daprmq.EnqueueItem
	for _, seq := range seqs {
		items = append(items, daprmq.EnqueueItem{Text: jsonText(map[string]any{"seq": seq}), SessionID: sessionID})
	}
	if _, err := client.Enqueue(context.Background(), queueID, items, nil); err != nil {
		t.Fatal(err)
	}
}

// startSessionConsumer consumes one session at a time, passing the handler each message's seq.
func startSessionConsumer(t *testing.T, client *daprmq.Client, queueID string, handler func(ctx context.Context, msg daprmq.SessionMessage, seq int) error) *daprmq.SessionQueueConsumer {
	t.Helper()
	consumer, err := daprmq.NewSessionQueueConsumer(client, queueID, func(ctx context.Context, msg daprmq.SessionMessage) error {
		var item struct{ Seq int }
		if err := msg.DecodeJSON(&item); err != nil {
			t.Error(err)
		}
		return handler(ctx, msg, item.Seq)
	}, &daprmq.SessionQueueConsumerOptions{MaxConcurrentSessions: 1, PrefetchCount: 5, SessionIdleTimeout: 30 * time.Second})
	if err != nil {
		t.Fatal(err)
	}
	consumer.Start(context.Background())
	t.Cleanup(func() { _ = consumer.Stop(context.Background()) })
	return consumer
}

// remainingOnSession claims the session, which must be free, and returns the seq of its first item (0 if none).
func remainingOnSession(t *testing.T, queueID, sessionID string) int {
	t.Helper()
	ctx := context.Background()
	client := newClient(t, nil)
	lease, err := client.AcceptSession(ctx, queueID, &daprmq.AcceptSessionOptions{SessionID: sessionID})
	if err != nil || lease == nil {
		t.Fatalf("AcceptSession = %v, %v", lease, err)
	}
	left, err := client.DequeueLocked(ctx, queueID+"-session-"+sessionID, &daprmq.DequeueLockedOptions{LeaseID: lease.LeaseID})
	if err != nil {
		t.Fatal(err)
	}
	if len(left.Items) == 0 {
		return 0
	}
	var item struct{ Seq int }
	if err := left.Items[0].DecodeJSON(&item); err != nil {
		t.Fatal(err)
	}
	return item.Seq
}

// inOrder is the log's seqs in the order they were handled.
func (h *handledLog) inOrder() []int {
	h.mu.Lock()
	defer h.mu.Unlock()
	return slices.Clone(h.seqs)
}

func TestK12_Broken_Connections_Resume_The_Session_And_Every_Message_Is_Handled_Once_In_Order(t *testing.T) {
	proxy := newTCPProxy(t, grpcAddress)
	client := newProxiedClient(t, proxy)
	queueID := newQueueID()
	enqueueSession(t, client, queueID, "broken", seqRange(1, 40)...)

	var handled handledLog
	consumer := startSessionConsumer(t, client, queueID, func(_ context.Context, _ daprmq.SessionMessage, seq int) error {
		time.Sleep(50 * time.Millisecond)
		handled.add(seq, 1)
		return nil
	})
	for _, soFar := range []int{5, 20} {
		waitUntil(t, "some messages to be handled before the break", func() bool { return handled.len() >= soFar })
		proxy.breakConnections()
	}
	waitUntil(t, "every message to be handled after reconnecting", func() bool { return handled.len() >= 40 })
	if err := consumer.Stop(context.Background()); err != nil {
		t.Fatal(err)
	}

	if got := handled.inOrder(); !slices.Equal(got, seqRange(1, 40)) {
		t.Fatalf("handled = %v", got)
	}
	if left := remainingOnSession(t, queueID, "broken"); left != 0 {
		t.Fatalf("%d is still on the session", left)
	}
}

func TestK13_Connection_Lost_Under_A_Handler_It_Carries_On_And_The_Session_Stays_Its_Own(t *testing.T) {
	for name, lose := range map[string]func(*tcpProxy){
		"broken": (*tcpProxy).breakConnections,
		"silent": (*tcpProxy).goSilent, // nothing is told: only the client's keepalive pings notice
	} {
		t.Run(name, func(t *testing.T) {
			t.Parallel()
			proxy := newTCPProxy(t, grpcAddress)
			client := newProxiedClient(t, proxy)
			queueID := newQueueID()
			enqueueSession(t, client, queueID, "held", 1, 2)

			started, finish := make(chan struct{}), make(chan struct{})
			var handled handledLog
			var lostReason atomic.Value
			consumer := startSessionConsumer(t, client, queueID, func(ctx context.Context, msg daprmq.SessionMessage, seq int) error {
				if seq == 1 {
					close(started)
					select {
					case <-finish:
					case <-ctx.Done():
					}
					lostReason.Store(msg.LockLostReason())
				}
				handled.add(seq, 1)
				return ctx.Err()
			})
			<-started
			lose(proxy)
			waitUntil(t, "the consumer to reconnect under the running handler", func() bool { return proxy.accepted.Load() == 2 })

			_, err := newClient(t, nil).AcceptSession(context.Background(), queueID, &daprmq.AcceptSessionOptions{SessionID: "held"})
			var mqErr *daprmq.Error
			if !errors.As(err, &mqErr) || mqErr.Code != daprmq.CodeSessionLocked {
				t.Fatalf("another consumer claiming the session: %v", err)
			}
			close(finish)
			waitUntil(t, "the next message over the new stream", func() bool { return handled.len() == 2 })
			if err := consumer.Stop(context.Background()); err != nil {
				t.Fatal(err)
			}

			if lostReason.Load() != "" {
				t.Fatalf("lost reason = %v", lostReason.Load())
			}
			if got := handled.inOrder(); !slices.Equal(got, []int{1, 2}) {
				t.Fatalf("handled = %v", got)
			}
			if left := remainingOnSession(t, queueID, "held"); left != 0 {
				t.Fatalf("%d is still on the session", left)
			}
		})
	}
}

func TestK14_Gateway_Rollout_The_Session_Moves_To_The_Other_Gateway_Under_Its_Running_Handler(t *testing.T) {
	for _, stopping := range []bool{false, true} { // whether the consumer is stopped during the rollout too
		t.Run("consumer stopping "+strconv.FormatBool(stopping), func(t *testing.T) {
			client, roll := gatewayToRoll(t)
			queueID := newQueueID()
			enqueueSession(t, client, queueID, "s1", seqRange(1, 20)...)

			started, finish := make(chan struct{}), make(chan struct{})
			var handled handledLog
			consumer := startSessionConsumer(t, client, queueID, func(ctx context.Context, msg daprmq.SessionMessage, seq int) error {
				if seq == 1 {
					close(started)
					<-finish
				}
				if ctx.Err() != nil || msg.LockLostReason() != "" {
					t.Errorf("message %d lost its session: %s", seq, msg.LockLostReason())
				}
				handled.add(seq, 1)
				return nil
			})
			<-started
			stopped := make(chan error, 1)
			if stopping {
				go func() { stopped <- consumer.Stop(context.Background()) }()
			}
			exit := roll()
			if len(stopped) != 0 {
				t.Fatal("Stop returned with a handler still running")
			}
			close(finish)
			expected, next := 20, 0
			if stopping {
				expected, next = 1, 2 // the rest return to the session, still in order
			}
			waitUntil(t, "the session to be handled through the other gateway", func() bool { return handled.len() == expected })
			if !stopping {
				stopped <- consumer.Stop(context.Background())
			}
			if err := <-stopped; err != nil {
				t.Fatal(err)
			}

			if got := handled.inOrder(); !slices.Equal(got, seqRange(1, expected)) {
				t.Fatalf("handled = %v", got)
			}
			if left := remainingOnSession(t, queueID, "s1"); left != next {
				t.Fatalf("next on the session = %d, want %d", left, next)
			}
			if exit > 10*time.Second { // it didn't wait out its 30 s shutdown timeout
				t.Fatalf("the gateway took %s to exit", exit)
			}
		})
	}
}
