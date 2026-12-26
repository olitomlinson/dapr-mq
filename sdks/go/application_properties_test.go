package daprmq

import (
	"context"
	"maps"
	"strings"
	"testing"

	"github.com/olitomlinson/dapr-mq/sdks/go/internal/pb"
)

// Application properties (proposals/done/pubsub-application-properties.md): set on enqueue and
// publish, delivered with the item on every path.

var wantProps = map[string]string{"tenant": "acme", "greeting": "héllo ✓"}

func TestEnqueueSendsApplicationPropertiesOnlyWhenSet(t *testing.T) {
	transport := newSequence(okEnqueue)

	if _, err := newTestClient(t, transport, fastRetry).Enqueue(bg, "q", []EnqueueItem{
		{Text: jsonText(1), ApplicationProperties: wantProps},
		{Text: jsonText(2)},
	}, nil); err != nil {
		t.Fatal(err)
	}

	items := sentItems(t, transport.bodies[0])
	got, _ := items[0]["applicationProperties"].(map[string]any)
	if got["tenant"] != "acme" || got["greeting"] != "héllo ✓" {
		t.Fatalf("first = %v", items[0])
	}
	if _, ok := items[1]["applicationProperties"]; ok {
		t.Fatalf("second = %v", items[1])
	}
}

func TestPublishSendsApplicationProperties(t *testing.T) {
	transport := newSequence(respond(202, map[string]any{"accepted": true, "publishId": "p1", "sequence": 0}, nil))

	if _, err := newTestClient(t, transport, fastRetry).Publish(bg, "t", []EnqueueItem{{Text: jsonText(1), ApplicationProperties: wantProps}}, nil); err != nil {
		t.Fatal(err)
	}

	if items := sentItems(t, transport.bodies[0]); items[0]["applicationProperties"] == nil {
		t.Fatalf("item = %v", items[0])
	}
}

func TestDequeueLockedReturnsEachItemsApplicationProperties(t *testing.T) {
	transport := newSequence(ok(map[string]any{
		"items": []any{
			map[string]any{"payload": "1", "priority": 1, "lockId": "L1", "lockExpiresAt": 1.0, "applicationProperties": wantProps},
			map[string]any{"payload": "2", "priority": 1, "lockId": "L2", "lockExpiresAt": 1.0},
		},
	}))

	result, err := newTestClient(t, transport, fastRetry).DequeueLocked(bg, "q", &DequeueLockedOptions{Count: 2})
	if err != nil {
		t.Fatal(err)
	}

	if !maps.Equal(result.Items[0].ApplicationProperties, wantProps) || len(result.Items[1].ApplicationProperties) != 0 {
		t.Fatalf("items = %+v", result.Items)
	}
}

func TestEnqueueStreamSendsAPercentEncodedHeaderPerProperty(t *testing.T) {
	transport := newSequence(okEnqueue)

	if _, err := newTestClient(t, transport, fastRetry).EnqueueStream(bg, "q", strings.NewReader("x"), "text/plain",
		&EnqueueStreamOptions{ApplicationProperties: map[string]string{"tenant": "acme", "greeting": "héllo ✓", "symbols": "a+b/c=d"}}); err != nil {
		t.Fatal(err)
	}

	h := transport.requests[0].Header
	get := func(name string) string { return strings.Join(h[name], ",") }
	if get("app-property-tenant") != "acme" || get("app-property-greeting") != "h%C3%A9llo%20%E2%9C%93" ||
		get("app-property-symbols") != "a%2Bb%2Fc%3Dd" {
		t.Fatalf("headers = %v", h)
	}
}

func TestDequeueStreamReadsThePropertyHeaders(t *testing.T) {
	transport := newSequence(respond(200, "x", map[string]string{
		"daprmq-lock-id": "l1", "app-property-tenant": "acme", "app-property-greeting": "h%C3%A9llo%20%E2%9C%93",
	}))

	result, err := newTestClient(t, transport, fastRetry).DequeueStream(bg, "q", nil)
	if err != nil {
		t.Fatal(err)
	}
	defer result.Item.Close()

	if !maps.Equal(result.Item.ApplicationProperties, wantProps) {
		t.Fatalf("properties = %v", result.Item.ApplicationProperties)
	}
}

func TestConsumeDeliveriesCarryTheirApplicationProperties(t *testing.T) {
	script := newQueueScript()
	withProps := queueDelivered("L1", `{}`, 1)
	withProps.GetDelivered().ApplicationProperties = wantProps
	client := newGRPCClient(t, &fakeServer{consumeQueue: script.serve(withProps, queueDelivered("L2", `{}`, 1))}, nil)

	stream, err := client.Consume(bg, "q", nil)
	if err != nil {
		t.Fatal(err)
	}
	defer stream.Close()

	d1, _ := stream.Receive()
	d2, _ := stream.Receive()
	if !maps.Equal(d1.ApplicationProperties, wantProps) || len(d2.ApplicationProperties) != 0 {
		t.Fatalf("first = %v, second = %v", d1.ApplicationProperties, d2.ApplicationProperties)
	}
}

func TestSessionConsumerPassesTheApplicationProperties(t *testing.T) {
	frame := delivered("L1", `{}`)
	frame.GetDelivered().ApplicationProperties = wantProps
	server := newSessionsServer([]*pb.ConsumeSessionResponse{assigned("s1"), frame})
	handled := make(chan SessionMessage, 1)
	consumer, _ := newConsumer(t, server, oneSlot(), func(_ context.Context, msg SessionMessage) error {
		handled <- msg
		return nil
	})
	consumer.Start(bg)

	if msg := <-handled; !maps.Equal(msg.ApplicationProperties, wantProps) {
		t.Fatalf("msg = %v", msg.ApplicationProperties)
	}
}

func TestQueueConsumerPassesTheApplicationProperties(t *testing.T) {
	frame := queueDelivered("L1", `{}`, 1)
	frame.GetDelivered().ApplicationProperties = wantProps
	server := newQueueStreams(streamScript{frames: []*pb.ConsumeResponse{frame}})
	got := make(chan QueueMessage, 1)
	consumer, _ := newQueueConsumer(t, server, nil, func(_ context.Context, msg QueueMessage) error {
		got <- msg
		return nil
	})
	consumer.Start(bg)

	if msg := <-got; !maps.Equal(msg.ApplicationProperties, wantProps) {
		t.Fatalf("msg = %v", msg.ApplicationProperties)
	}
}
