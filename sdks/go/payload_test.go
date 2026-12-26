package daprmq

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net/http"
	"strings"
	"testing"
	"time"
)

func TestEnqueueStreamSendsTheBodyAndOptionsAsHeaders(t *testing.T) {
	transport := newSequence(okEnqueue)
	at := time.Date(2030, 1, 2, 3, 4, 5, 0, time.UTC)

	_, err := newTestClient(t, transport, fastRetry).EnqueueStream(context.Background(), "my queue", strings.NewReader("abcd"), "image/png",
		&EnqueueStreamOptions{Priority: Ptr(0), IdempotencyKey: "k1", SessionID: "s1", ExpiryTTL: 10 * time.Minute, DeliverAt: at})
	if err != nil {
		t.Fatal(err)
	}

	req := transport.requests[0]
	if req.URL.EscapedPath() != "/queue/my%20queue/enqueue-stream" || transport.bodies[0] != "abcd" {
		t.Fatalf("path %s body %q", req.URL.EscapedPath(), transport.bodies[0])
	}
	for header, want := range map[string]string{
		"Content-Type": "image/png", "daprmq-priority": "0", "daprmq-idempotency-key": "k1", "daprmq-session-id": "s1",
		"daprmq-expiry-ttl-seconds": "600", "daprmq-deliver-at": deliverAt(at),
	} {
		if got := req.Header.Get(header); got != want {
			t.Errorf("%s: got %q, want %q", header, got, want)
		}
	}
}

func TestEnqueueStreamFromASeekerIsRetriedWithTheWholeBody(t *testing.T) {
	transport := newSequence(notDelivered, okEnqueue)

	if _, err := newTestClient(t, transport, fastRetry).EnqueueStream(context.Background(), "q", bytes.NewReader([]byte("payload")), "text/plain", nil); err != nil {
		t.Fatal(err)
	}
	if transport.count() != 2 || transport.bodies[1] != "payload" {
		t.Fatalf("attempts %d, second body %q", transport.count(), transport.bodies[1])
	}
}

func TestEnqueueStreamFromAPlainReaderIsNotRetried(t *testing.T) {
	transport := newSequence(notDelivered, okEnqueue)
	// io.MultiReader hides any Seek method.
	_, err := newTestClient(t, transport, fastRetry).EnqueueStream(context.Background(), "q", io.MultiReader(strings.NewReader("x")), "text/plain", nil)

	var e *Error
	if !errors.As(err, &e) || e.Code != CodeUnavailable || transport.count() != 1 {
		t.Fatalf("err %v, attempts %d", err, transport.count())
	}
}

func TestEnqueueStreamMapsFailures(t *testing.T) {
	for status, want := range map[int]Code{413: CodePayloadTooLarge, 507: CodeObjectStoreFull, 400: CodeValidation} {
		transport := newSequence(respond(status, map[string]any{"message": "no"}, nil))
		_, err := newTestClient(t, transport, fastRetry).EnqueueStream(context.Background(), "q", strings.NewReader("x"), "text/plain", nil)
		var e *Error
		if !errors.As(err, &e) || e.Code != want {
			t.Errorf("%d: got %v, want %s", status, err, want)
		}
	}
}

func TestPublishStreamSendsTheBodyAndOptionsAsHeaders(t *testing.T) {
	transport := newSequence(respond(202, map[string]any{"accepted": true, "publishId": "p1", "sequence": 7}, nil))
	at := time.Date(2030, 1, 2, 3, 4, 5, 0, time.UTC)

	result, err := newTestClient(t, transport, fastRetry).PublishStream(context.Background(), "my topic", strings.NewReader("abcd"), "application/pdf",
		&PublishStreamOptions{Priority: Ptr(0), IdempotencyKey: "k1", ExpiryTTL: 10 * time.Minute, DeliverAt: at,
			ApplicationProperties: map[string]string{"tenant": "a b"}})
	if err != nil {
		t.Fatal(err)
	}

	req := transport.requests[0]
	if req.URL.EscapedPath() != "/topic/my%20topic/publish-stream" || transport.bodies[0] != "abcd" {
		t.Fatalf("path %s body %q", req.URL.EscapedPath(), transport.bodies[0])
	}
	for header, want := range map[string]string{
		"Content-Type": "application/pdf", "daprmq-priority": "0", "daprmq-idempotency-key": "k1",
		"daprmq-expiry-ttl-seconds": "600", "daprmq-deliver-at": deliverAt(at),
	} {
		if got := req.Header.Get(header); got != want {
			t.Errorf("%s: got %q, want %q", header, got, want)
		}
	}
	if got := strings.Join(req.Header["app-property-tenant"], ","); got != "a%20b" {
		t.Errorf("app-property-tenant: got %q", got)
	}
	if req.Header.Get("daprmq-session-id") != "" {
		t.Error("daprmq-session-id sent")
	}
	if result.PublishID != "p1" || result.Sequence != 7 {
		t.Fatalf("result = %+v", result)
	}
}

func TestPublishStreamScheduledReturnsTheScheduleIDs(t *testing.T) {
	transport := newSequence(respond(202, map[string]any{"success": true, "scheduleIds": []string{"s1"}}, nil))

	result, err := newTestClient(t, transport, fastRetry).PublishStream(context.Background(), "t", strings.NewReader("x"), "text/plain",
		&PublishStreamOptions{DeliverAt: time.Now().Add(time.Hour)})
	if err != nil || len(result.ScheduleIDs) != 1 || result.ScheduleIDs[0] != "s1" {
		t.Fatalf("result %+v, err %v", result, err)
	}
}

func TestPublishStreamOutcomeUnknownIsNotRetried(t *testing.T) {
	transport := newSequence(unknown, respond(202, map[string]any{"accepted": true, "publishId": "p1"}, nil))

	_, err := newTestClient(t, transport, fastRetry).PublishStream(context.Background(), "t", bytes.NewReader([]byte("x")), "text/plain", nil)

	requireCode(t, err, CodeDeliveryUnknown)
	if transport.count() != 1 {
		t.Fatalf("attempts %d", transport.count())
	}
}

func TestPublishStreamMapsFailures(t *testing.T) {
	for status, want := range map[int]Code{413: CodePayloadTooLarge, 507: CodeObjectStoreFull, 400: CodeValidation} {
		transport := newSequence(respond(status, map[string]any{"message": "no"}, nil))
		_, err := newTestClient(t, transport, fastRetry).PublishStream(context.Background(), "t", strings.NewReader("x"), "text/plain", nil)
		var e *Error
		if !errors.As(err, &e) || e.Code != want {
			t.Errorf("%d: got %v, want %s", status, err, want)
		}
	}
}

func TestDequeueStreamReturnsOnTheHeadersBeforeTheBodyIsSent(t *testing.T) {
	body, writer := io.Pipe()
	transport := newSequence(func(req *http.Request) (*http.Response, error) {
		h := http.Header{}
		for k, v := range map[string]string{"Content-Type": "video/mp4", "daprmq-lock-id": "l1", "daprmq-lock-expires-at": "1234.5",
			"daprmq-priority": "2", "daprmq-delivery-count": "3", "daprmq-expiry-at": "9999.25"} {
			h.Set(k, v)
		}
		return &http.Response{StatusCode: 200, Header: h, Body: body, ContentLength: 4, Request: req}, nil
	})
	client := newTestClient(t, transport, fastRetry)

	type outcome struct {
		result DequeueStreamResult
		err    error
	}
	done := make(chan outcome, 1)
	go func() {
		r, err := client.DequeueStream(context.Background(), "q", &DequeueStreamOptions{LockTTL: 90 * time.Second, LeaseID: "lease-1", AllowCompetingConsumers: true})
		done <- outcome{r, err}
	}()
	var got outcome
	select {
	case got = <-done:
	case <-time.After(5 * time.Second):
		t.Fatal("DequeueStream waited for the body") // nothing is written until it returns
	}
	if got.err != nil {
		t.Fatal(got.err)
	}

	item := got.result.Item
	if item.ContentType != "video/mp4" || item.Length != 4 || item.LockID != "l1" || item.Priority != 2 || item.DeliveryCount != 3 ||
		!item.LockExpiresAt.Equal(unixSeconds(1234.5)) || !item.ExpiryAt.Equal(unixSeconds(9999.25)) {
		t.Fatalf("item %+v", item)
	}
	go func() { _, _ = writer.Write([]byte{9, 8, 7, 6}); _ = writer.Close() }()
	b, err := io.ReadAll(item.Body)
	if err != nil || !bytes.Equal(b, []byte{9, 8, 7, 6}) {
		t.Fatalf("body %v %v", b, err)
	}
	_ = item.Close()

	req := transport.requests[0]
	for header, want := range map[string]string{"daprmq-require-ack": "true", "daprmq-ttl-seconds": "90", "daprmq-lease-id": "lease-1", "daprmq-allow-competing-consumers": "true"} {
		if got := req.Header.Get(header); got != want {
			t.Errorf("%s: got %q, want %q", header, got, want)
		}
	}
}

func TestDequeueStreamEmptyAndLocked(t *testing.T) {
	empty, err := newTestClient(t, newSequence(respond(204, nil, nil)), fastRetry).DequeueStream(context.Background(), "q", nil)
	if err != nil || empty.Item != nil || empty.Locked {
		t.Fatalf("empty: %+v %v", empty, err)
	}
	locked, err := newTestClient(t, newSequence(respond(423, map[string]any{"message": "locked"}, nil)), fastRetry).DequeueStream(context.Background(), "q", nil)
	if err != nil || !locked.Locked || locked.Message != "locked" {
		t.Fatalf("locked: %+v %v", locked, err)
	}
}

func TestOpenObjectEscapesTheTokenAndMapsFailures(t *testing.T) {
	transport := newSequence(respond(200, map[string]any{"a": 1}, map[string]string{"Content-Type": "application/json"}))
	payload, err := newTestClient(t, transport, fastRetry).OpenObject(context.Background(), "a/b c")
	if err != nil {
		t.Fatal(err)
	}
	b, _ := io.ReadAll(payload.Body)
	_ = payload.Close()
	if string(b) != `{"a":1}` || payload.ContentType != "application/json" || transport.requests[0].Method != http.MethodGet ||
		transport.requests[0].URL.EscapedPath() != "/object/a%2Fb%20c" {
		t.Fatalf("body %s type %q %s %s", b, payload.ContentType, transport.requests[0].Method, transport.requests[0].URL.EscapedPath())
	}

	for status, want := range map[int]Code{400: CodeValidation, 410: CodeObjectClaimExpired, 404: CodeObjectNotFound} {
		_, err := newTestClient(t, newSequence(respond(status, map[string]any{"message": "no"}, nil)), fastRetry).OpenObject(context.Background(), "tok")
		var e *Error
		if !errors.As(err, &e) || e.Code != want {
			t.Errorf("%d: got %v, want %s", status, err, want)
		}
	}
}

func TestOpenPayloadReadsInlineJSONOrFetchesByToken(t *testing.T) {
	inline := QueueDelivery{Body: bodyOf(`{"n":1}`, nil, "", "", 0, false, nil)}
	p, err := inline.OpenPayload(context.Background())
	if err != nil {
		t.Fatal(err)
	}
	if b, _ := io.ReadAll(p.Body); string(b) != `{"n":1}` || p.ContentType != "application/json" {
		t.Fatalf("inline: %s %q", b, p.ContentType)
	}

	var opened string
	big := QueueDelivery{Body: bodyOf("", nil, "application/json", "tok", 10, false, func(_ context.Context, token string) (*PayloadStream, error) {
		opened = token
		return &PayloadStream{Body: io.NopCloser(strings.NewReader("{}")), ContentType: "application/json"}, nil
	})}
	if _, err := big.OpenPayload(context.Background()); err != nil || opened != "tok" {
		t.Fatalf("token: opened %q, %v", opened, err)
	}
}

func TestEnqueueMapsTooLargeWithTheServersAdvice(t *testing.T) {
	transport := newSequence(respond(413, map[string]any{"message": "raise dapr.maxBodySize"}, nil))
	_, err := newTestClient(t, transport, fastRetry).Enqueue(context.Background(), "q", []EnqueueItem{{Text: jsonText(1)}}, nil)

	var e *Error
	if !errors.As(err, &e) || e.Code != CodePayloadTooLarge || !strings.Contains(e.Message, "raise dapr.maxBodySize") {
		t.Fatalf("got %v", err)
	}
}
