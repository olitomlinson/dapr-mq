package integration

import (
	"context"
	"errors"
	"net"
	"slices"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	daprmq "github.com/olitomlinson/dapr-mq/sdks/go"
)

func msgSeq(t *testing.T, msg daprmq.QueueMessage) int {
	t.Helper()
	var v struct{ Seq int }
	if err := msg.DecodeJSON(&v); err != nil {
		t.Error(err)
	}
	return v.Seq
}

func waitUntil(t *testing.T, because string, cond func() bool) {
	t.Helper()
	deadline := time.Now().Add(30 * time.Second)
	for !cond() {
		if time.Now().After(deadline) {
			t.Fatalf("timed out waiting for %s", because)
		}
		time.Sleep(50 * time.Millisecond)
	}
}

func startConsumer(t *testing.T, client *daprmq.Client, queueID string, options *daprmq.QueueConsumerOptions, handler daprmq.QueueHandler) *daprmq.QueueConsumer {
	t.Helper()
	consumer := daprmq.NewQueueConsumer(client, queueID, handler, options)
	consumer.Start(context.Background())
	t.Cleanup(func() { _ = consumer.Stop(context.Background()) })
	return consumer
}

func assertEmpty(t *testing.T, client *daprmq.Client, queueID string) {
	t.Helper()
	left, err := client.DequeueLocked(context.Background(), queueID, &daprmq.DequeueLockedOptions{AllowCompetingConsumers: true})
	if err != nil || len(left.Items) != 0 {
		t.Fatalf("queue should be empty: %+v %v", left, err)
	}
}

func TestQC01_Handler_Success_Acks_And_The_Queue_Ends_Empty(t *testing.T) {
	client := newClient(t, nil)
	queueID := newQueueID()
	enqueueSeqs(t, client, queueID, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10)

	var mu sync.Mutex
	var handled []int
	consumer := startConsumer(t, client, queueID, nil, func(_ context.Context, msg daprmq.QueueMessage) error {
		mu.Lock()
		handled = append(handled, msgSeq(t, msg))
		mu.Unlock()
		return nil
	})
	waitUntil(t, "every message to be handled", func() bool { mu.Lock(); defer mu.Unlock(); return len(handled) == 10 })
	if err := consumer.Stop(context.Background()); err != nil {
		t.Fatal(err)
	}

	slices.Sort(handled)
	if !slices.Equal(handled, []int{1, 2, 3, 4, 5, 6, 7, 8, 9, 10}) {
		t.Fatalf("handled = %v", handled)
	}
	assertEmpty(t, client, queueID)
}

func TestQC02_Handler_Error_Nack_Redelivers_With_Delivery_Count_2(t *testing.T) {
	client := newClient(t, nil)
	queueID := newQueueID()
	enqueueSeqs(t, client, queueID, 1)

	counts := make(chan int, 4)
	consumer := startConsumer(t, client, queueID, nil, func(_ context.Context, msg daprmq.QueueMessage) error {
		counts <- msg.DeliveryCount
		if msg.DeliveryCount == 1 {
			return errors.New("first attempt fails")
		}
		return nil
	})
	waitUntil(t, "the nacked message to be redelivered", func() bool { return len(counts) == 2 })
	if err := consumer.Stop(context.Background()); err != nil {
		t.Fatal(err)
	}

	if first, second := <-counts, <-counts; first != 1 || second != 2 {
		t.Fatalf("delivery counts = %d, %d", first, second)
	}
	assertEmpty(t, client, queueID)
}

func TestQC02_Handler_Error_DeadLetter_Moves_It_To_The_Dead_Letter_Queue(t *testing.T) {
	client := newClient(t, nil)
	queueID := newQueueID()
	enqueueSeqs(t, client, queueID, 7)

	startConsumer(t, client, queueID, &daprmq.QueueConsumerOptions{OnHandlerError: daprmq.DeadLetterQueueMessage},
		func(context.Context, daprmq.QueueMessage) error { return errors.New("poison") })

	var dead daprmq.DequeueLockedResult
	waitUntil(t, "the message to reach the dead-letter queue", func() bool {
		var err error
		dead, err = client.DequeueLocked(context.Background(), queueID+"-deadletter", nil)
		return err == nil && len(dead.Items) == 1
	})
}

func TestQC03_MaxConcurrentHandlers_Is_Never_Exceeded(t *testing.T) {
	client := newClient(t, nil)
	queueID := newQueueID()
	enqueueSeqs(t, client, queueID, 1, 2, 3, 4, 5, 6, 7, 8)

	var running, peak, handled atomic.Int32
	var mu sync.Mutex
	startConsumer(t, client, queueID, &daprmq.QueueConsumerOptions{MaxConcurrentHandlers: 2}, func(context.Context, daprmq.QueueMessage) error {
		mu.Lock()
		peak.Store(max(peak.Load(), running.Add(1)))
		mu.Unlock()
		time.Sleep(100 * time.Millisecond)
		running.Add(-1)
		handled.Add(1)
		return nil
	})
	waitUntil(t, "every message to be handled", func() bool { return handled.Load() == 8 })

	if peak.Load() != 2 {
		t.Fatalf("peak concurrent handlers = %d", peak.Load())
	}
}

func TestQC04_StrictOrder_Handles_In_Queue_Order_Including_After_A_Nack(t *testing.T) {
	client := newClient(t, nil)
	queueID := newQueueID()
	enqueueSeqs(t, client, queueID, 1, 2, 3, 4, 5)

	var mu sync.Mutex
	var succeeded []int
	failedOnce := false
	startConsumer(t, client, queueID, &daprmq.QueueConsumerOptions{StrictOrder: true}, func(_ context.Context, msg daprmq.QueueMessage) error {
		mu.Lock()
		defer mu.Unlock()
		seq := msgSeq(t, msg)
		if seq == 2 && !failedOnce {
			failedOnce = true
			return errors.New("nack 2 once")
		}
		succeeded = append(succeeded, seq)
		return nil
	})
	waitUntil(t, "every message to be handled", func() bool { mu.Lock(); defer mu.Unlock(); return len(succeeded) == 5 })

	if !slices.Equal(succeeded, []int{1, 2, 3, 4, 5}) {
		t.Fatalf("order = %v", succeeded)
	}
}

func TestQC05_Stop_Drains_Running_Handlers_And_Returns_Unstarted_Messages_Straight_Away(t *testing.T) {
	client := newClient(t, nil)
	queueID := newQueueID()
	enqueueSeqs(t, client, queueID, 1, 2, 3)

	started, finish := make(chan struct{}, 3), make(chan struct{})
	var handled atomic.Int32
	consumer := startConsumer(t, client, queueID,
		&daprmq.QueueConsumerOptions{MaxConcurrentHandlers: 1, MaxActiveMessages: 10, LockTTL: 300 * time.Second},
		func(context.Context, daprmq.QueueMessage) error {
			started <- struct{}{}
			<-finish
			handled.Add(1)
			return nil
		})
	<-started
	time.Sleep(500 * time.Millisecond) // for the other two to be delivered, and wait for the handler
	stopped := make(chan error, 1)
	go func() { stopped <- consumer.Stop(context.Background()) }()

	// Another consumer gets them while the handler is still running, and they don't count as delivered.
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	stream, err := client.Consume(ctx, queueID, &daprmq.ConsumeOptions{AllowCompetingConsumers: true})
	if err != nil {
		t.Fatal(err)
	}
	defer stream.Close()
	for _, want := range []int{2, 3} {
		d, err := stream.Receive()
		if err != nil {
			t.Fatal(err)
		}
		var v struct{ Seq int }
		if err := d.DecodeJSON(&v); err != nil || v.Seq != want || d.DeliveryCount != 1 {
			t.Fatalf("returned %d, delivery count %d, want %d (%v)", v.Seq, d.DeliveryCount, want, err)
		}
		if err := d.Ack(); err != nil {
			t.Fatal(err)
		}
	}
	if len(stopped) != 0 {
		t.Fatal("Stop returned with a handler still running")
	}

	close(finish)
	if err := <-stopped; err != nil {
		t.Fatal(err)
	}
	if handled.Load() != 1 || len(started) != 0 {
		t.Fatalf("handled %d, started after stop %d", handled.Load(), len(started))
	}
}

func newProxiedClient(t *testing.T, proxy *tcpProxy) *daprmq.Client {
	t.Helper()
	client, err := daprmq.NewClient(httpURL, proxy.addr(), nil)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = client.Close() })
	return client
}

func seqRange(from, to int) (all []int) {
	for i := from; i <= to; i++ {
		all = append(all, i)
	}
	return all
}

// handledLog records what handlers finished.
type handledLog struct {
	mu     sync.Mutex
	seqs   []int
	counts []int
}

func (h *handledLog) add(seq, deliveryCount int) {
	h.mu.Lock()
	defer h.mu.Unlock()
	h.seqs, h.counts = append(h.seqs, seq), append(h.counts, deliveryCount)
}

func (h *handledLog) len() int {
	h.mu.Lock()
	defer h.mu.Unlock()
	return len(h.seqs)
}

func (h *handledLog) assertOnceEach(t *testing.T, want []int) {
	t.Helper()
	h.mu.Lock()
	defer h.mu.Unlock()
	got := slices.Sorted(slices.Values(h.seqs))
	if !slices.Equal(got, want) {
		t.Fatalf("handled = %v", got)
	}
}

// assertSettled: neither queued nor locked.
func assertSettled(t *testing.T, client *daprmq.Client, queueID string) {
	t.Helper()
	left, err := client.DequeueLocked(context.Background(), queueID, nil)
	if err != nil || len(left.Items) != 0 || left.Locked {
		t.Fatalf("queue should be empty with nothing locked: %+v %v", left, err)
	}
}

func TestQC06_Broken_Stream_Reconnects_And_Every_Message_Is_Handled_Exactly_Once(t *testing.T) {
	proxy := newTCPProxy(t, grpcAddress)
	client := newProxiedClient(t, proxy)
	queueID := newQueueID()
	enqueueSeqs(t, client, queueID, seqRange(1, 40)...)

	var handled handledLog
	consumer := startConsumer(t, client, queueID, &daprmq.QueueConsumerOptions{MaxActiveMessages: 5, MaxConcurrentHandlers: 2, LockTTL: 20 * time.Second},
		func(_ context.Context, msg daprmq.QueueMessage) error {
			time.Sleep(50 * time.Millisecond)
			handled.add(msgSeq(t, msg), msg.DeliveryCount)
			return nil
		})
	for _, soFar := range []int{5, 20} {
		waitUntil(t, "some messages to be handled before the break", func() bool { return handled.len() >= soFar })
		proxy.breakConnections()
	}
	// A message lost on its way here when the connection broke comes back only when its lock expires.
	waitUntil(t, "every message to be handled after reconnecting", func() bool { return handled.len() >= 40 })
	if err := consumer.Stop(context.Background()); err != nil {
		t.Fatal(err)
	}

	handled.assertOnceEach(t, seqRange(1, 40))
	assertSettled(t, client, queueID)
}

func TestQC07_Handler_Past_The_Renewal_Limit_Is_Cancelled_And_The_Message_Is_Redelivered(t *testing.T) {
	client := newClient(t, nil)
	queueID := newQueueID()
	enqueueSeqs(t, client, queueID, 1)

	reasons, counts := make(chan string, 1), make(chan int, 4)
	consumer := startConsumer(t, client, queueID, &daprmq.QueueConsumerOptions{LockTTL: 2 * time.Second, MaxAutoLockRenewalDuration: time.Second},
		func(ctx context.Context, msg daprmq.QueueMessage) error {
			counts <- msg.DeliveryCount
			if msg.DeliveryCount > 1 {
				return nil
			}
			<-ctx.Done()
			reasons <- msg.LockLostReason()
			return ctx.Err()
		})
	waitUntil(t, "the message to be redelivered once its handler was cancelled", func() bool { return len(counts) == 2 })
	if err := consumer.Stop(context.Background()); err != nil {
		t.Fatal(err)
	}

	if reason, first, second := <-reasons, <-counts, <-counts; reason != "RENEWAL_LIMIT" || first != 1 || second != 2 {
		t.Fatalf("reason %s, delivery counts %d, %d", reason, first, second)
	}
	assertSettled(t, client, queueID)
}

func TestQC08_Connection_Lost_Under_A_Handler_It_Carries_On_And_Its_Message_Is_Acked_Once(t *testing.T) {
	for name, lose := range map[string]func(*tcpProxy){
		"broken": (*tcpProxy).breakConnections,
		"silent": (*tcpProxy).goSilent, // nothing is told: only the client's keepalive pings notice
	} {
		t.Run(name, func(t *testing.T) {
			t.Parallel()
			proxy := newTCPProxy(t, grpcAddress)
			client := newProxiedClient(t, proxy)
			queueID := newQueueID()
			enqueueSeqs(t, client, queueID, 1)

			started, finish := make(chan struct{}), make(chan struct{})
			var handled handledLog
			var lostReason atomic.Value
			consumer := startConsumer(t, client, queueID, &daprmq.QueueConsumerOptions{LockTTL: time.Minute}, func(ctx context.Context, msg daprmq.QueueMessage) error {
				if seq := msgSeq(t, msg); seq == 1 {
					close(started)
					select {
					case <-finish:
					case <-ctx.Done():
					}
					lostReason.Store(msg.LockLostReason())
				}
				handled.add(msgSeq(t, msg), msg.DeliveryCount)
				return ctx.Err()
			})
			<-started
			lose(proxy)
			waitUntil(t, "the consumer to reconnect under the running handler", func() bool { return proxy.accepted.Load() == 2 })

			// Another message arrives over the new stream while the first is still being handled.
			enqueueSeqs(t, client, queueID, 2)
			waitUntil(t, "the new stream to deliver", func() bool { return handled.len() == 1 })
			close(finish)
			if err := consumer.Stop(context.Background()); err != nil {
				t.Fatal(err)
			}

			if lostReason.Load() != "" {
				t.Fatalf("lost reason = %v", lostReason.Load())
			}
			handled.assertOnceEach(t, []int{1, 2})
			assertSettled(t, client, queueID)
		})
	}
}

// gatewayToRoll starts a gateway and a client whose connections go to it. roll terminates it as a
// Kubernetes rollout does, with new connections going to the stack's own API server, and returns how
// long it took to exit.
func gatewayToRoll(t *testing.T) (client *daprmq.Client, roll func() time.Duration) {
	t.Helper()
	gateway, address, err := startGateway(context.Background())
	if err != nil {
		t.Fatal(err)
	}
	proxy := newTCPProxy(t, address)
	return newProxiedClient(t, proxy), func() time.Duration {
		proxy.target.Store(grpcAddress)
		began := time.Now()
		if err := gateway.Stop(context.Background(), daprmq.Ptr(45*time.Second)); err != nil {
			t.Fatal(err)
		}
		return time.Since(began)
	}
}

func TestQC09_Gateway_Rollout_No_Handler_Notices_And_Every_Message_Is_Handled_Once(t *testing.T) {
	client, roll := gatewayToRoll(t)
	queueID := newQueueID()
	enqueueSeqs(t, client, queueID, seqRange(1, 60)...)

	finishFirst := make(chan struct{})
	var handled handledLog
	consumer := startConsumer(t, client, queueID, &daprmq.QueueConsumerOptions{MaxConcurrentHandlers: 3, MaxActiveMessages: 6},
		func(ctx context.Context, msg daprmq.QueueMessage) error {
			seq := msgSeq(t, msg)
			if seq == 1 {
				select {
				case <-finishFirst:
				case <-ctx.Done():
					return ctx.Err()
				}
			} else {
				time.Sleep(100 * time.Millisecond)
			}
			handled.add(seq, msg.DeliveryCount)
			return nil
		})
	waitUntil(t, "handling to be under way", func() bool { return handled.len() >= 10 })
	exit := roll()
	waitUntil(t, "the rest to be handled through the other gateway", func() bool { return handled.len() == 59 })
	close(finishFirst) // its handler ran right through the rollout
	waitUntil(t, "the message whose handler spanned the rollout", func() bool { return handled.len() == 60 })
	if err := consumer.Stop(context.Background()); err != nil {
		t.Fatal(err)
	}

	handled.assertOnceEach(t, seqRange(1, 60))
	if slices.Max(handled.counts) != 1 {
		t.Fatalf("delivery counts = %v", handled.counts)
	}
	assertSettled(t, client, queueID)
	if exit > 10*time.Second { // it didn't wait out its 30 s shutdown timeout
		t.Fatalf("the gateway took %s to exit", exit)
	}
}

func TestQC10_Consumer_Stops_During_A_Gateway_Rollout_Its_Handler_Still_Acks(t *testing.T) {
	client, roll := gatewayToRoll(t)
	queueID := newQueueID()
	enqueueSeqs(t, client, queueID, 1)

	started, finish := make(chan struct{}), make(chan struct{})
	consumer := startConsumer(t, client, queueID, nil, func(context.Context, daprmq.QueueMessage) error {
		close(started)
		<-finish
		return nil
	})
	<-started
	stopped := make(chan error, 1)
	go func() { stopped <- consumer.Stop(context.Background()) }()
	roll()
	if len(stopped) != 0 {
		t.Fatal("Stop returned with a handler still running")
	}
	close(finish)
	if err := <-stopped; err != nil {
		t.Fatal(err)
	}

	assertSettled(t, client, queueID) // acked through the other gateway
}

// tcpProxy forwards a local port to the server so a test can break or silently cut every open
// connection without restarting a container, which would re-map its host ports.
type tcpProxy struct {
	listener net.Listener
	mu       sync.Mutex
	open     []net.Conn
	target   atomic.Value // where new connections go
	accepted atomic.Int32
	silentTo atomic.Int32 // connections up to this one have gone silent
}

func newTCPProxy(t *testing.T, target string) *tcpProxy {
	t.Helper()
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	p := &tcpProxy{listener: l}
	p.target.Store(target)
	go func() {
		for {
			in, err := l.Accept()
			if err != nil {
				return
			}
			out, err := net.Dial("tcp", p.target.Load().(string))
			if err != nil {
				_ = in.Close()
				continue
			}
			p.mu.Lock()
			p.open = append(p.open, in, out)
			p.mu.Unlock()
			n := p.accepted.Add(1)
			go p.pipe(n, in, out)
			go p.pipe(n, out, in)
		}
	}()
	t.Cleanup(func() {
		_ = l.Close()
		p.breakConnections()
	})
	return p
}

func (p *tcpProxy) addr() string { return p.listener.Addr().String() }

// breakConnections drops every connection open now; new ones are still accepted.
func (p *tcpProxy) breakConnections() {
	p.mu.Lock()
	defer p.mu.Unlock()
	for _, c := range p.open {
		if tcp, ok := c.(*net.TCPConn); ok {
			_ = tcp.SetLinger(0) // reset, not a clean close
		}
		_ = c.Close()
	}
	p.open = nil
}

// goSilent discards everything sent either way on the connections open now and closes nothing, as when
// a node or its network disappears: neither end is told. New connections work.
func (p *tcpProxy) goSilent() { p.silentTo.Store(p.accepted.Load()) }

func (p *tcpProxy) pipe(n int32, from, to net.Conn) {
	defer from.Close()
	defer to.Close()
	buf := make([]byte, 64*1024)
	for {
		read, err := from.Read(buf)
		if n > p.silentTo.Load() {
			if _, werr := to.Write(buf[:read]); werr != nil {
				return
			}
		}
		if err != nil {
			return
		}
	}
}
