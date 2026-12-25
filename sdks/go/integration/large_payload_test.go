package integration

// Phase 5 of proposals/done/large-payload-offload.md for the Go SDK: streaming enqueue and dequeue
// over the HTTP endpoints, and claim-token payloads on buffered dequeue and Consume. Mirrors the
// .NET SDK's LargePayloadTests.

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"math/rand/v2"
	"strings"
	"testing"
	"time"

	daprmq "github.com/olitomlinson/dapr-mq/sdks/go"
)

const fiveMiB = 5 * 1024 * 1024

func bigJSON() map[string]string { return map[string]string{"data": strings.Repeat("a", fiveMiB)} }

func readAll(t *testing.T, p *daprmq.PayloadStream, err error) []byte {
	t.Helper()
	if err != nil {
		t.Fatal(err)
	}
	defer p.Close()
	b, err := io.ReadAll(p.Body)
	if err != nil {
		t.Fatal(err)
	}
	return b
}

func dataLength(t *testing.T, b []byte) int {
	t.Helper()
	var v struct {
		Data string `json:"data"`
	}
	if err := json.Unmarshal(b, &v); err != nil {
		t.Fatal(err)
	}
	return len(v.Data)
}

func TestLP_EnqueueStream_Then_DequeueStream_Round_Trips_Binary(t *testing.T) {
	ctx := context.Background()
	client := newClient(t, nil)
	queueID := newQueueID()
	payload := make([]byte, fiveMiB)
	r := rand.New(rand.NewPCG(1, 2))
	for i := range payload {
		payload[i] = byte(r.IntN(256))
	}

	enqueued, err := client.EnqueueStream(ctx, queueID, bytes.NewReader(payload), "image/png", &daprmq.EnqueueStreamOptions{Priority: daprmq.Ptr(2)})
	if err != nil || !enqueued.Success {
		t.Fatalf("EnqueueStream: %+v %v", enqueued, err)
	}

	result, err := client.DequeueStream(ctx, queueID, nil)
	if err != nil || result.Item == nil {
		t.Fatalf("DequeueStream: %+v %v", result, err)
	}
	item := result.Item
	if item.ContentType != "image/png" || item.Length != fiveMiB || item.Priority != 2 || item.DeliveryCount != 1 {
		t.Fatalf("item: type %q length %d priority %d count %d", item.ContentType, item.Length, item.Priority, item.DeliveryCount)
	}
	if got := readAll(t, &item.PayloadStream, nil); !bytes.Equal(got, payload) {
		t.Fatal("payload differs")
	}
	if err := client.Acknowledge(ctx, queueID, item.LockID, nil); err != nil {
		t.Fatal(err)
	}
}

func TestLP_DequeueStream_Empty_Queue_Returns_No_Item(t *testing.T) {
	result, err := newClient(t, nil).DequeueStream(context.Background(), newQueueID(), nil)
	if err != nil || result.Item != nil || result.Locked {
		t.Fatalf("got %+v %v", result, err)
	}
}

func TestLP_EnqueueStream_Small_JSON_Is_Delivered_Inline_By_DequeueLocked(t *testing.T) {
	ctx := context.Background()
	client := newClient(t, nil)
	queueID := newQueueID()
	if _, err := client.EnqueueStream(ctx, queueID, strings.NewReader(`{"n":1}`), "application/json", nil); err != nil {
		t.Fatal(err)
	}

	result, err := client.DequeueLocked(ctx, queueID, nil)
	if err != nil || len(result.Items) != 1 {
		t.Fatalf("DequeueLocked: %+v %v", result, err)
	}
	// A stream's body is bytes: the server can't know they are text.
	if string(result.Items[0].Bytes) != `{"n":1}` || result.Items[0].Text != "" || result.Items[0].ObjectClaimToken != "" {
		t.Fatalf("item %+v", result.Items[0])
	}
}

func TestLP_DequeueLocked_Over_The_Delivery_Cap_Returns_A_Claim_Token_And_OpenObject_Reads_It(t *testing.T) {
	ctx := context.Background()
	client := newClient(t, nil)
	queueID := newQueueID()
	if _, err := client.Enqueue(ctx, queueID, []daprmq.EnqueueItem{{Text: jsonText(bigJSON())}}, nil); err != nil {
		t.Fatal(err)
	}

	result, err := client.DequeueLocked(ctx, queueID, nil)
	if err != nil || len(result.Items) != 1 {
		t.Fatalf("DequeueLocked: %+v %v", result, err)
	}
	item := result.Items[0]
	if item.ObjectClaimToken == "" || item.ContentType != "application/json" || item.PayloadSize <= fiveMiB {
		t.Fatalf("token %q type %q size %d", item.ObjectClaimToken, item.ContentType, item.PayloadSize)
	}
	payload, err := client.OpenObject(ctx, item.ObjectClaimToken)
	if n := dataLength(t, readAll(t, payload, err)); n != fiveMiB {
		t.Fatalf("data length %d", n)
	}
}

func TestLP_OpenObject_Invalid_Token_Is_A_Validation_Error(t *testing.T) {
	_, err := newClient(t, nil).OpenObject(context.Background(), "not-a-token")
	var e *daprmq.Error
	if !errors.As(err, &e) || e.Code != daprmq.CodeValidation {
		t.Fatalf("got %v", err)
	}
}

func TestLP_Consume_Large_Item_Carries_A_Token_And_OpenPayload_Reads_Either(t *testing.T) {
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	client := newClient(t, nil)
	queueID := newQueueID()
	if _, err := client.Enqueue(ctx, queueID, []daprmq.EnqueueItem{{Text: jsonText(bigJSON())}, {Text: jsonText(map[string]int{"n": 2})}}, nil); err != nil {
		t.Fatal(err)
	}

	stream, err := client.Consume(ctx, queueID, &daprmq.ConsumeOptions{PrefetchCount: 2})
	if err != nil {
		t.Fatal(err)
	}
	defer stream.Close()
	big, err := stream.Receive()
	if err != nil {
		t.Fatal(err)
	}
	small, err := stream.Receive()
	if err != nil {
		t.Fatal(err)
	}

	if big.ObjectClaimToken == "" || big.ContentType != "application/json" {
		t.Fatalf("big: token %q type %q", big.ObjectClaimToken, big.ContentType)
	}
	payload, err := big.OpenPayload(ctx)
	if n := dataLength(t, readAll(t, payload, err)); n != fiveMiB {
		t.Fatalf("data length %d", n)
	}
	if small.ObjectClaimToken != "" {
		t.Fatalf("small has a token")
	}
	payload, err = small.OpenPayload(ctx)
	if got := string(readAll(t, payload, err)); got != `{"n":2}` {
		t.Fatalf("small payload %s", got)
	}
}

func TestLP_ConsumeSession_Large_Item_Carries_A_Token_And_OpenPayload_Reads_It(t *testing.T) {
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	client := newClient(t, nil)
	queueID := newQueueID()
	if _, err := client.Enqueue(ctx, queueID, []daprmq.EnqueueItem{{Text: jsonText(bigJSON()), SessionID: "s1"}}, nil); err != nil {
		t.Fatal(err)
	}

	stream, err := client.ConsumeSession(ctx, queueID, &daprmq.ConsumeSessionOptions{SessionID: "s1", PrefetchCount: 1})
	if err != nil {
		t.Fatal(err)
	}
	defer stream.Close()
	d, err := stream.Receive()
	if err != nil {
		t.Fatal(err)
	}
	if d.ObjectClaimToken == "" {
		t.Fatal("no token")
	}
	payload, err := d.OpenPayload(ctx)
	if n := dataLength(t, readAll(t, payload, err)); n != fiveMiB {
		t.Fatalf("data length %d", n)
	}
	if err := d.Ack(); err != nil {
		t.Fatal(err)
	}
}

func TestLP_QueueConsumer_Handler_Opens_A_Large_Payload(t *testing.T) {
	client := newClient(t, nil)
	queueID := newQueueID()
	if _, err := client.Enqueue(context.Background(), queueID, []daprmq.EnqueueItem{{Text: jsonText(bigJSON())}}, nil); err != nil {
		t.Fatal(err)
	}

	received := make(chan int, 1)
	startConsumer(t, client, queueID, nil, func(ctx context.Context, msg daprmq.QueueMessage) error {
		payload, err := msg.OpenPayload(ctx)
		if err != nil {
			return err
		}
		defer payload.Close()
		b, err := io.ReadAll(payload.Body)
		if err != nil {
			return err
		}
		var v struct {
			Data string `json:"data"`
		}
		if err := json.Unmarshal(b, &v); err != nil {
			return err
		}
		select {
		case received <- len(v.Data):
		default:
		}
		return nil
	})

	select {
	case n := <-received:
		if n != fiveMiB {
			t.Fatalf("data length %d", n)
		}
	case <-time.After(30 * time.Second):
		t.Fatal("no message handled")
	}
}

func TestLP_PublishStream_Reaches_Every_Subscriber_With_The_Same_Bytes(t *testing.T) {
	ctx := context.Background()
	client := newClient(t, nil)
	topicID := "topic-" + newQueueID()
	for _, subscriber := range []string{"a", "b"} {
		if _, err := client.Subscribe(ctx, topicID, subscriber, nil); err != nil {
			t.Fatal(err)
		}
	}
	payload := make([]byte, fiveMiB)
	r := rand.New(rand.NewPCG(3, 4))
	for i := range payload {
		payload[i] = byte(r.IntN(256))
	}

	published, err := client.PublishStream(ctx, topicID, bytes.NewReader(payload), "application/pdf",
		&daprmq.PublishStreamOptions{Priority: daprmq.Ptr(2), ApplicationProperties: map[string]string{"tenant": "acme"}})
	if err != nil || published.PublishID == "" {
		t.Fatalf("PublishStream: %+v %v", published, err)
	}

	for _, subscriber := range []string{"a", "b"} {
		queueID := daprmq.TopicSubscriberQueueID(topicID, subscriber)
		deadline := time.Now().Add(30 * time.Second)
		var item *daprmq.StreamedItem
		for item == nil {
			result, err := client.DequeueStream(ctx, queueID, nil)
			if err != nil {
				t.Fatal(err)
			}
			if item = result.Item; item == nil {
				if time.Now().After(deadline) {
					t.Fatalf("%s never received the publish", subscriber)
				}
				time.Sleep(250 * time.Millisecond)
			}
		}
		if item.ContentType != "application/pdf" || item.Length != fiveMiB || item.Priority != 2 || item.ApplicationProperties["tenant"] != "acme" {
			t.Fatalf("%s: type %q length %d priority %d properties %v", subscriber, item.ContentType, item.Length, item.Priority, item.ApplicationProperties)
		}
		if got := readAll(t, &item.PayloadStream, nil); !bytes.Equal(got, payload) {
			t.Fatalf("%s: payload differs", subscriber)
		}
		if err := client.Acknowledge(ctx, queueID, item.LockID, nil); err != nil {
			t.Fatal(err)
		}
	}
}
