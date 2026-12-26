package daprmq

import (
	"errors"
	"testing"
	"time"
)

// Scheduled delivery (proposals/open/scheduled-delivery.md): DeliverAt on enqueue and publish,
// schedule ids on the result, and CancelScheduled.

func TestEnqueueSendsDeliverAtAsUTCOnlyWhenSet(t *testing.T) {
	transport := newSequence(ok(map[string]any{"success": true, "message": "ok", "itemsEnqueued": 0, "itemsScheduled": 2, "scheduleIds": []string{"a", "b"}}))
	due := time.Date(2026, 11, 9, 11, 5, 0, 0, time.FixedZone("CET", 3600))

	if _, err := newTestClient(t, transport, fastRetry).Enqueue(bg, "q", []EnqueueItem{{Text: jsonText(1), DeliverAt: due}, {Text: jsonText(2)}}, nil); err != nil {
		t.Fatal(err)
	}

	items := sentItems(t, transport.bodies[0])
	if items[0]["deliverAt"] != "2026-11-09T10:05:00Z" {
		t.Fatalf("deliverAt = %v", items[0]["deliverAt"])
	}
	if _, has := items[1]["deliverAt"]; has {
		t.Fatalf("an item without DeliverAt sends none: %v", items[1])
	}
}

func TestEnqueueMapsScheduleIDs(t *testing.T) {
	transport := newSequence(ok(map[string]any{"success": true, "message": "ok", "itemsEnqueued": 0, "itemsScheduled": 2, "scheduleIds": []string{"a", "b"}}))

	result, err := newTestClient(t, transport, fastRetry).Enqueue(bg, "q", []EnqueueItem{{Text: jsonText(1), DeliverAt: time.Now()}, {Text: jsonText(2)}}, nil)
	if err != nil {
		t.Fatal(err)
	}

	if result.ItemsScheduled != 2 || len(result.ScheduleIDs) != 2 || result.ScheduleIDs[0] != "a" || result.ScheduleIDs[1] != "b" {
		t.Fatalf("result = %+v", result)
	}
}

func TestAnImmediateEnqueueHasNoScheduleIDs(t *testing.T) {
	transport := newSequence(ok(map[string]any{"success": true, "message": "ok", "itemsEnqueued": 1, "itemsDeduplicated": 0}))

	result, err := newTestClient(t, transport, fastRetry).Enqueue(bg, "q", []EnqueueItem{{Text: jsonText(1)}}, nil)
	if err != nil {
		t.Fatal(err)
	}

	if result.ItemsScheduled != 0 || result.ScheduleIDs != nil {
		t.Fatalf("result = %+v", result)
	}
}

func TestPublishSendsDeliverAt_AndMapsAScheduledPublishsIDs(t *testing.T) {
	transport := newSequence(respond(202, map[string]any{"accepted": true, "scheduleIds": []string{"s1"}}, nil))

	result, err := newTestClient(t, transport, fastRetry).Publish(bg, "prices", []EnqueueItem{{Text: jsonText(1), DeliverAt: time.Date(2026, 11, 9, 10, 5, 0, 0, time.UTC)}}, nil)
	if err != nil {
		t.Fatal(err)
	}

	if sentItems(t, transport.bodies[0])[0]["deliverAt"] != "2026-11-09T10:05:00Z" {
		t.Fatalf("body = %s", transport.bodies[0])
	}
	if result.PublishID != "" || len(result.ScheduleIDs) != 1 || result.ScheduleIDs[0] != "s1" {
		t.Fatalf("result = %+v", result)
	}
}

func TestCancelScheduledSendsDeleteToTheScheduledPath(t *testing.T) {
	transport := newSequence(ok(map[string]any{"success": true}))

	if err := newTestClient(t, transport, fastRetry).CancelScheduled(bg, "my queue", "1794218700.0.k3Jq9xZ2LmA.b3JkZXItNDI"); err != nil {
		t.Fatal(err)
	}

	req := transport.requests[0]
	if req.Method != "DELETE" || req.URL.EscapedPath() != "/queue/my%20queue/scheduled/1794218700.0.k3Jq9xZ2LmA.b3JkZXItNDI" {
		t.Fatalf("%s %s", req.Method, req.URL.EscapedPath())
	}
}

func TestCancelScheduled404IsScheduleNotFound(t *testing.T) {
	transport := newSequence(respond(404, map[string]any{"message": "Scheduled item not found", "success": false, "errorCode": "SCHEDULE_NOT_FOUND"}, nil))

	err := newTestClient(t, transport, fastRetry).CancelScheduled(bg, "q", "1.0.x")

	var mqErr *Error
	if !errors.As(err, &mqErr) || mqErr.Code != CodeScheduleNotFound {
		t.Fatalf("err = %v", err)
	}
}

func TestCancelScheduled400IsValidation(t *testing.T) {
	transport := newSequence(respond(400, map[string]any{"message": "Malformed scheduleId", "success": false}, nil))

	err := newTestClient(t, transport, fastRetry).CancelScheduled(bg, "q", "garbage")

	var mqErr *Error
	if !errors.As(err, &mqErr) || mqErr.Code != CodeValidation {
		t.Fatalf("err = %v", err)
	}
}
