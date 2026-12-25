package integration

import (
	"context"
	"errors"
	"testing"
	"time"

	daprmq "github.com/olitomlinson/dapr-mq/sdks/go"
)

// SD-01..SD-02 from sdks/testing/INTEGRATION_TESTS.md: scheduled delivery.

func TestSD01_Scheduled_Item_Is_Delivered_Only_After_It_Is_Due(t *testing.T) {
	client := newClient(t, nil)
	ctx := context.Background()
	queueID := newQueueID()

	result, err := client.Enqueue(ctx, queueID, []daprmq.EnqueueItem{{Text: jsonText(map[string]int{"seq": 1}), DeliverAt: time.Now().Add(3 * time.Second)}}, nil)
	if err != nil || len(result.ScheduleIDs) != 1 {
		t.Fatalf("result=%+v err=%v", result, err)
	}
	early, err := client.DequeueLocked(ctx, queueID, nil)
	if err != nil || len(early.Items) != 0 {
		t.Fatalf("early=%+v err=%v", early, err)
	}

	deadline := time.Now().Add(20 * time.Second)
	for time.Now().Before(deadline) {
		time.Sleep(500 * time.Millisecond)
		delivered, err := client.DequeueLocked(ctx, queueID, nil)
		if err != nil {
			t.Fatal(err)
		}
		if len(delivered.Items) == 1 {
			return
		}
	}
	t.Fatal("scheduled item was never delivered")
}

func TestSD02_Cancelled_Item_Is_Never_Delivered_And_A_Second_Cancel_Is_Not_Found(t *testing.T) {
	client := newClient(t, nil)
	ctx := context.Background()
	queueID := newQueueID()

	result, err := client.Enqueue(ctx, queueID, []daprmq.EnqueueItem{{Text: jsonText(map[string]int{"seq": 1}), DeliverAt: time.Now().Add(2 * time.Second)}}, nil)
	if err != nil || len(result.ScheduleIDs) != 1 {
		t.Fatalf("result=%+v err=%v", result, err)
	}
	scheduleID := result.ScheduleIDs[0]

	if err := client.CancelScheduled(ctx, queueID, scheduleID); err != nil {
		t.Fatal(err)
	}
	var apiErr *daprmq.Error
	if err := client.CancelScheduled(ctx, queueID, scheduleID); !errors.As(err, &apiErr) || apiErr.Code != daprmq.CodeScheduleNotFound {
		t.Fatalf("second cancel err = %v", err)
	}

	time.Sleep(5 * time.Second)
	later, err := client.DequeueLocked(ctx, queueID, nil)
	if err != nil || len(later.Items) != 0 {
		t.Fatalf("later=%+v err=%v", later, err)
	}
}
