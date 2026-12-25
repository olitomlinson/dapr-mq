package integration

import (
	"bytes"
	"context"
	"io"
	"testing"
	"time"

	daprmq "github.com/olitomlinson/dapr-mq/sdks/go"
)

var png = []byte{0x89, 'P', 'N', 'G', 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF}

type order struct {
	ID     int    `json:"id"`
	Status string `json:"status"`
}

func TestT01_Json_Text_And_Bytes_Round_Trip_Through_DequeueLocked(t *testing.T) {
	client := newClient(t, nil)
	ctx := context.Background()
	queueID := newQueueID()

	jsonItem, err := daprmq.JSONItem(order{42, "shipped"})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := client.Enqueue(ctx, queueID, []daprmq.EnqueueItem{
		jsonItem,
		{Text: "Order 42 shipped", ContentType: "text/plain"},
		{Bytes: png, ContentType: "image/png"},
	}, nil); err != nil {
		t.Fatal(err)
	}

	result, err := client.DequeueLocked(ctx, queueID, &daprmq.DequeueLockedOptions{Count: 3})
	if err != nil || len(result.Items) != 3 {
		t.Fatalf("result = %+v, %v", result, err)
	}
	var got order
	if err := result.Items[0].DecodeJSON(&got); err != nil || got != (order{42, "shipped"}) || result.Items[0].ContentType != "application/json" {
		t.Fatalf("json item = %+v (%v)", result.Items[0], err)
	}
	if text := result.Items[1]; text.Text != "Order 42 shipped" || text.Bytes != nil || text.ContentType != "text/plain" {
		t.Fatalf("text item = %+v", text)
	}
	if raw := result.Items[2]; raw.Text != "" || !bytes.Equal(raw.Bytes, png) || raw.ContentType != "image/png" {
		t.Fatalf("bytes item = %+v", raw)
	}
}

func TestT02_Bytes_Arrive_As_Bytes_Over_Consume(t *testing.T) {
	client := newClient(t, nil)
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	queueID := newQueueID()

	if _, err := client.Enqueue(ctx, queueID, []daprmq.EnqueueItem{{Bytes: png, ContentType: "image/png"}}, nil); err != nil {
		t.Fatal(err)
	}
	stream, err := client.Consume(ctx, queueID, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer stream.Close()

	d, err := stream.Receive()
	if err != nil {
		t.Fatal(err)
	}
	if d.Text != "" || !bytes.Equal(d.Bytes, png) || d.ContentType != "image/png" {
		t.Fatalf("delivery = %+v", d)
	}
	p, err := d.OpenPayload(ctx)
	if err != nil {
		t.Fatal(err)
	}
	defer p.Close()
	if b, _ := io.ReadAll(p.Body); !bytes.Equal(b, png) || p.ContentType != "image/png" {
		t.Fatalf("opened %v %q", b, p.ContentType)
	}
	if err := d.Ack(); err != nil {
		t.Fatal(err)
	}
}

func TestT03_A_Small_EnqueueStream_Body_Is_Delivered_Inline_As_Bytes(t *testing.T) {
	client := newClient(t, nil)
	ctx := context.Background()
	queueID := newQueueID()

	if _, err := client.EnqueueStream(ctx, queueID, bytes.NewReader(png), "image/png", nil); err != nil {
		t.Fatal(err)
	}

	result, err := client.DequeueLocked(ctx, queueID, nil)
	if err != nil || len(result.Items) != 1 {
		t.Fatalf("result = %+v, %v", result, err)
	}
	if item := result.Items[0]; item.ObjectClaimToken != "" || !bytes.Equal(item.Bytes, png) || item.ContentType != "image/png" {
		t.Fatalf("item = %+v", item)
	}
}

func TestT04_A_Claim_Token_Says_Whether_Its_Payload_Was_Sent_As_Text(t *testing.T) {
	client := newClient(t, nil)
	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	defer cancel()
	large := bytes.Repeat([]byte("t"), 5*1024*1024)

	for name, item := range map[string]daprmq.EnqueueItem{
		"text":  {Text: string(large), ContentType: "text/plain"},
		"bytes": {Bytes: large, ContentType: "text/plain"},
	} {
		t.Run(name, func(t *testing.T) {
			queueID := newQueueID()
			// Two copies: one read with DequeueLocked (HTTP), one over Consume (gRPC).
			if _, err := client.Enqueue(ctx, queueID, []daprmq.EnqueueItem{item, item}, nil); err != nil {
				t.Fatal(err)
			}
			result, err := client.DequeueLocked(ctx, queueID, &daprmq.DequeueLockedOptions{AllowCompetingConsumers: true})
			if err != nil || len(result.Items) != 1 {
				t.Fatalf("DequeueLocked: %+v %v", result, err)
			}
			if got := result.Items[0]; got.ObjectClaimToken == "" || got.PayloadIsText != (name == "text") {
				t.Fatalf("DequeueLocked: token %q, PayloadIsText %v", got.ObjectClaimToken, got.PayloadIsText)
			}

			stream, err := client.Consume(ctx, queueID, &daprmq.ConsumeOptions{AllowCompetingConsumers: true})
			if err != nil {
				t.Fatal(err)
			}
			defer stream.Close()
			d, err := stream.Receive()
			if err != nil {
				t.Fatal(err)
			}
			if d.ObjectClaimToken == "" || d.PayloadIsText != (name == "text") {
				t.Fatalf("Consume: token %q, PayloadIsText %v", d.ObjectClaimToken, d.PayloadIsText)
			}
			_ = d.Ack()
		})
	}
}
