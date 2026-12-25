package daprmq

import (
	"bytes"
	"encoding/json"
	"testing"

	"github.com/olitomlinson/dapr-mq/sdks/go/internal/pb"
)

func TestJSONItemMarshalsIntoText(t *testing.T) {
	item, err := JSONItem(map[string]int{"orderId": 42})
	if err != nil {
		t.Fatal(err)
	}
	if item.Text != `{"orderId":42}` || item.Bytes != nil || item.ContentType != "" {
		t.Fatalf("item = %+v", item)
	}
}

func TestEnqueueSendsTextAsPayloadAndBytesAsBase64WithContentType(t *testing.T) {
	transport := newSequence(ok(map[string]any{"success": true, "message": "ok", "itemsEnqueued": 2}))

	if _, err := newTestClient(t, transport, fastRetry).Enqueue(bg, "q", []EnqueueItem{
		{Text: "hi", ContentType: "text/plain"},
		{Bytes: []byte{1, 2, 3}, ContentType: "image/png"},
	}, nil); err != nil {
		t.Fatal(err)
	}

	var body struct {
		Items []map[string]any `json:"items"`
	}
	if err := json.Unmarshal([]byte(transport.bodies[0]), &body); err != nil {
		t.Fatal(err)
	}
	text, raw := body.Items[0], body.Items[1]
	if text["payload"] != "hi" || text["contentType"] != "text/plain" || text["payloadBase64"] != nil {
		t.Fatalf("text item = %v", text)
	}
	if raw["payloadBase64"] != "AQID" || raw["contentType"] != "image/png" || raw["payload"] != nil {
		t.Fatalf("bytes item = %v", raw)
	}
}

func TestDequeueLockedReturnsEachFormWithItsContentType(t *testing.T) {
	transport := newSequence(ok(map[string]any{"items": []any{
		map[string]any{"payload": "hi", "contentType": "text/plain", "priority": 1, "lockId": "L1", "lockExpiresAt": 1.0},
		map[string]any{"payloadBase64": "AQID", "contentType": "image/png", "priority": 1, "lockId": "L2", "lockExpiresAt": 1.0},
	}}))

	result, err := newTestClient(t, transport, fastRetry).DequeueLocked(bg, "q", &DequeueLockedOptions{Count: 2})
	if err != nil {
		t.Fatal(err)
	}
	text, raw := result.Items[0], result.Items[1]
	if text.Text != "hi" || text.Bytes != nil || text.ContentType != "text/plain" || string(text.Payload()) != "hi" {
		t.Fatalf("text = %+v", text)
	}
	if raw.Text != "" || !bytes.Equal(raw.Bytes, []byte{1, 2, 3}) || raw.ContentType != "image/png" || !bytes.Equal(raw.Payload(), []byte{1, 2, 3}) {
		t.Fatalf("bytes = %+v", raw)
	}
}

func TestDecodeJSONReadsEitherForm(t *testing.T) {
	var fromText, fromBytes struct{ N int }
	if err := (Body{Text: `{"n":1}`}).DecodeJSON(&fromText); err != nil || fromText.N != 1 {
		t.Fatalf("text: %v %+v", err, fromText)
	}
	if err := (Body{Bytes: []byte(`{"n":2}`)}).DecodeJSON(&fromBytes); err != nil || fromBytes.N != 2 {
		t.Fatalf("bytes: %v %+v", err, fromBytes)
	}
}

func TestConsumeDeliversPayloadBytesWithContentType(t *testing.T) {
	script := newQueueScript()
	client := newGRPCClient(t, &fakeServer{consumeQueue: script.serve(&pb.ConsumeResponse{Payload: &pb.ConsumeResponse_Delivered{
		Delivered: &pb.ConsumeDelivered{LockId: "L1", Body: &pb.ConsumeDelivered_PayloadBytes{PayloadBytes: []byte{1, 2, 3}}, ContentType: "image/png", Priority: 1},
	}})}, nil)

	stream, err := client.Consume(bg, "q", nil)
	if err != nil {
		t.Fatal(err)
	}
	defer stream.Close()
	<-script.start

	d, err := stream.Receive()
	if err != nil {
		t.Fatal(err)
	}
	if d.Text != "" || !bytes.Equal(d.Bytes, []byte{1, 2, 3}) || d.ContentType != "image/png" {
		t.Fatalf("delivery = %+v", d)
	}
}
