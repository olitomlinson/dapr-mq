package integration

// AP-01..AP-03 from sdks/testing/INTEGRATION_TESTS.md: application properties through the Go SDK.

import (
	"context"
	"errors"
	"maps"
	"strings"
	"testing"

	daprmq "github.com/olitomlinson/dapr-mq/sdks/go"
)

var apProps = map[string]string{"tenant": "acme", "greeting": "héllo ✓"}

func TestAP01_Properties_Reach_DequeueLocked_And_Consume(t *testing.T) {
	ctx := context.Background()
	client := newClient(t, nil)
	queueID := newQueueID()
	if _, err := client.Enqueue(ctx, queueID, []daprmq.EnqueueItem{
		{Text: jsonText(map[string]int{"seq": 1}), ApplicationProperties: apProps},
		{Text: jsonText(map[string]int{"seq": 2})},
	}, nil); err != nil {
		t.Fatal(err)
	}

	locked, err := client.DequeueLocked(ctx, queueID, &daprmq.DequeueLockedOptions{Count: 2, AllowCompetingConsumers: true})
	if err != nil {
		t.Fatal(err)
	}
	if !maps.Equal(locked.Items[0].ApplicationProperties, apProps) || len(locked.Items[1].ApplicationProperties) != 0 {
		t.Fatalf("items = %+v", locked.Items)
	}
	for _, item := range locked.Items {
		if _, err := client.Nack(ctx, queueID, item.LockID, nil); err != nil {
			t.Fatal(err)
		}
	}

	stream, err := client.Consume(ctx, queueID, &daprmq.ConsumeOptions{PrefetchCount: 1, AllowCompetingConsumers: true})
	if err != nil {
		t.Fatal(err)
	}
	defer stream.Close()
	delivery, err := stream.Receive()
	if err != nil {
		t.Fatal(err)
	}
	if !maps.Equal(delivery.ApplicationProperties, apProps) {
		t.Fatalf("delivery = %v", delivery.ApplicationProperties)
	}
	if err := delivery.Ack(); err != nil {
		t.Fatal(err)
	}
}

func TestAP02_Properties_Round_Trip_Through_The_Streaming_Calls(t *testing.T) {
	ctx := context.Background()
	client := newClient(t, nil)
	queueID := newQueueID()
	if _, err := client.EnqueueStream(ctx, queueID, strings.NewReader("payload"), "text/plain",
		&daprmq.EnqueueStreamOptions{ApplicationProperties: apProps}); err != nil {
		t.Fatal(err)
	}

	result, err := client.DequeueStream(ctx, queueID, &daprmq.DequeueStreamOptions{AllowCompetingConsumers: true})
	if err != nil || result.Item == nil {
		t.Fatalf("DequeueStream: %+v %v", result, err)
	}
	result.Item.Close()
	if !maps.Equal(result.Item.ApplicationProperties, apProps) {
		t.Fatalf("properties = %v", result.Item.ApplicationProperties)
	}
	if err := client.Acknowledge(ctx, queueID, result.Item.LockID, nil); err != nil {
		t.Fatal(err)
	}
}

func TestAP03_Invalid_Properties_Raise_Validation(t *testing.T) {
	_, err := newClient(t, nil).Enqueue(context.Background(), newQueueID(),
		[]daprmq.EnqueueItem{{Text: jsonText(1), ApplicationProperties: map[string]string{"has space": "v"}}}, nil)

	var e *daprmq.Error
	if !errors.As(err, &e) || e.Code != daprmq.CodeValidation {
		t.Fatalf("err = %v", err)
	}
}
