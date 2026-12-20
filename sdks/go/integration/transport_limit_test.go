package integration

// The SDK must receive a Consume delivery larger than gRPC's default 4 MB message limit. The largest
// payload delivered inline is 4 MiB (DAPRMQ_INLINE_DELIVERY_MAX_BYTES); with its frame around it, the
// message passes 4 MB. Mirrors the .NET SDK's TransportLimitTests.

import (
	"context"
	"encoding/json"
	"strings"
	"testing"
	"time"

	daprmq "github.com/olitomlinson/dapr-mq/sdks/go"
)

func TestTL01_Consume_Delivers_An_Item_At_The_Delivery_Cap(t *testing.T) {
	// {"data":"..."} adds 11 bytes, so the payload is exactly the delivery cap.
	const dataLength = 4*1024*1024 - 11
	client := newClient(t, nil) // the SDK's own connection, with no dial options from the test
	queueID := newQueueID()
	if _, err := client.Enqueue(context.Background(), queueID, []daprmq.EnqueueItem{{Item: map[string]string{"data": strings.Repeat("a", dataLength)}}}, nil); err != nil {
		t.Fatal(err)
	}

	received := make(chan int, 1)
	startConsumer(t, client, queueID, nil, func(_ context.Context, msg daprmq.QueueMessage) error {
		var v struct {
			Data string `json:"data"`
		}
		if err := json.Unmarshal(msg.Item, &v); err != nil {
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
		if n != dataLength {
			t.Fatalf("data length %d", n)
		}
	case <-time.After(30 * time.Second):
		t.Fatal("no message handled")
	}
}
