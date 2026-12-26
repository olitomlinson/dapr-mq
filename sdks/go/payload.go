package daprmq

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"time"
)

// PayloadStream is a payload read as a stream, however large. Close it when done: that releases the
// HTTP response behind it.
type PayloadStream struct {
	Body        io.ReadCloser
	ContentType string
	// Length is the payload's length in bytes, or -1 when the server didn't send one.
	Length int64
}

// Close closes Body.
func (p *PayloadStream) Close() error { return p.Body.Close() }

// EnqueueStreamOptions are the options of [Client.EnqueueStream]. They match [EnqueueItem]'s.
type EnqueueStreamOptions struct {
	// Priority defaults to PriorityNormal (1).
	Priority       *int
	IdempotencyKey string
	SessionID      string
	ExpiryTTL      time.Duration
	DeliverAt      time.Time
	// ApplicationProperties are sent as percent-encoded app-property-{key} headers.
	ApplicationProperties map[string]string
}

// PublishStreamOptions are the options of [Client.PublishStream]: [EnqueueStreamOptions] without a
// session, which a topic doesn't have.
type PublishStreamOptions struct {
	// Priority defaults to PriorityNormal (1).
	Priority       *int
	IdempotencyKey string
	ExpiryTTL      time.Duration
	DeliverAt      time.Time
	// ApplicationProperties are sent as percent-encoded app-property-{key} headers.
	ApplicationProperties map[string]string
}

// DequeueStreamOptions are the options of [Client.DequeueStream].
type DequeueStreamOptions struct {
	// LockTTL is the lock's time to live, in whole seconds (default 30). It starts when DequeueStream
	// returns, before the payload is read, so reading counts against it.
	LockTTL                 time.Duration
	LeaseID                 string
	AllowCompetingConsumers bool
}

// StreamedItem is one locked item from [Client.DequeueStream], with its payload as a stream. Read
// the payload, close the item, then settle it by LockID. Closing does not release the lock.
type StreamedItem struct {
	PayloadStream
	Priority      int
	LockID        string
	LockExpiresAt time.Time
	// DeliveryCount is 1 on a first delivery, 2 on the first redelivery, and so on.
	DeliveryCount int
	// ExpiryAt is the message's expiry; zero when it has none.
	ExpiryAt time.Time
	// ApplicationProperties are the producer's string key/value pairs, from dequeue-stream's
	// app-property-{key} headers; nil when none.
	ApplicationProperties map[string]string
}

// DequeueStreamResult is the result of [Client.DequeueStream]. Item is nil when the queue is empty
// or Locked.
type DequeueStreamResult struct {
	Item    *StreamedItem
	Locked  bool
	Message string
}

// EnqueueStream streams one item's payload to the queue, up to the server's object limit (1 GiB by
// default), in any content type. An [io.ReadSeeker] (a *bytes.Reader, an *os.File) is rewound and
// retried after a failed attempt; any other reader is sent once.
func (c *Client) EnqueueStream(ctx context.Context, queueID string, content io.Reader, contentType string, options *EnqueueStreamOptions) (EnqueueResult, error) {
	if options == nil {
		options = &EnqueueStreamOptions{}
	}
	// Fixed before the first attempt, so a retry re-sends the same key.
	key := options.IdempotencyKey
	if key == "" && c.retry.AutoIdempotencyKeys {
		key = newKey()
	}
	headers := streamItemHeaders(options.Priority, key, options.ExpiryTTL, options.DeliverAt, options.ApplicationProperties)
	if options.SessionID != "" {
		headers["daprmq-session-id"] = options.SessionID
	}
	var keys []string
	if key != "" {
		keys = []string{key}
	}

	resp, err := c.send(ctx, request{
		operation: "EnqueueStream", queueID: queueID, path: queuePath(queueID, "enqueue-stream"), headers: headers,
		content: content, contentType: contentType, unknownIsRetryable: key != "", idempotencyKeys: keys,
	})
	if err != nil {
		return EnqueueResult{}, err
	}
	switch {
	case resp.status == http.StatusRequestEntityTooLarge:
		return EnqueueResult{}, &Error{Code: CodePayloadTooLarge, Message: errorMessage(resp.status, resp.body), StatusCode: resp.status}
	case resp.status == http.StatusInsufficientStorage:
		return EnqueueResult{}, &Error{Code: CodeObjectStoreFull, Message: errorMessage(resp.status, resp.body), StatusCode: resp.status}
	case !resp.ok():
		return EnqueueResult{}, genericError(resp)
	}
	var result EnqueueResult
	return result, decode(resp, &result)
}

// PublishStream streams one item's payload to a topic, for relay to every subscriber's queue, up to
// the server's object limit (1 GiB by default), in any content type. The server stores it once and
// every subscriber's copy shares it. A nil error means accepted, not delivered, as for [Client.Publish].
// An [io.ReadSeeker] is rewound and retried after an attempt that certainly wasn't performed; an
// outcome that is unknown is not retried, as the topic doesn't de-duplicate.
func (c *Client) PublishStream(ctx context.Context, topicID string, content io.Reader, contentType string, options *PublishStreamOptions) (PublishResult, error) {
	if options == nil {
		options = &PublishStreamOptions{}
	}
	headers := streamItemHeaders(options.Priority, options.IdempotencyKey, options.ExpiryTTL, options.DeliverAt, options.ApplicationProperties)

	resp, err := c.send(ctx, request{
		operation: "PublishStream", path: topicPath(topicID, "publish-stream"), headers: headers,
		content: content, contentType: contentType,
	})
	if err != nil {
		return PublishResult{}, err
	}
	switch {
	case resp.status == http.StatusRequestEntityTooLarge:
		return PublishResult{}, &Error{Code: CodePayloadTooLarge, Message: errorMessage(resp.status, resp.body), StatusCode: resp.status}
	case resp.status == http.StatusInsufficientStorage:
		return PublishResult{}, &Error{Code: CodeObjectStoreFull, Message: errorMessage(resp.status, resp.body), StatusCode: resp.status}
	case !resp.ok():
		return PublishResult{}, genericError(resp)
	}
	var result PublishResult
	return result, decode(resp, &result)
}

// streamItemHeaders are a streamed item's fields as the headers enqueue-stream and publish-stream take.
func streamItemHeaders(priority *int, idempotencyKey string, expiryTTL time.Duration, at time.Time, properties map[string]string) map[string]string {
	p := PriorityNormal
	if priority != nil {
		p = *priority
	}
	headers := map[string]string{"daprmq-priority": strconv.Itoa(p)}
	if idempotencyKey != "" {
		headers["daprmq-idempotency-key"] = idempotencyKey
	}
	if ttl := expiryTTLSeconds(expiryTTL); ttl != nil {
		headers["daprmq-expiry-ttl-seconds"] = strconv.Itoa(*ttl)
	}
	if v := deliverAt(at); v != "" {
		headers["daprmq-deliver-at"] = v
	}
	for name, value := range properties {
		headers[propertyHeaderPrefix+name] = percentEncode(value)
	}
	return headers
}

// DequeueStream locks one item and returns its payload as a stream, however large. It returns once
// the headers arrive. Item is nil when the queue is empty or Locked.
func (c *Client) DequeueStream(ctx context.Context, queueID string, options *DequeueStreamOptions) (DequeueStreamResult, error) {
	if options == nil {
		options = &DequeueStreamOptions{}
	}
	headers := map[string]string{"daprmq-require-ack": "true", "daprmq-ttl-seconds": strconv.Itoa(wholeSeconds(options.LockTTL, 30))}
	if options.LeaseID != "" {
		headers["daprmq-lease-id"] = options.LeaseID
	}
	if options.AllowCompetingConsumers {
		headers["daprmq-allow-competing-consumers"] = "true"
	}

	// The body is the payload: returned unread, as it arrives.
	resp, err := c.send(ctx, request{operation: "DequeueStream", queueID: queueID, path: queuePath(queueID, "dequeue-stream"), headers: headers, stream: true})
	if err != nil {
		return DequeueStreamResult{}, err
	}
	if !resp.ok() || resp.status == http.StatusNoContent {
		drainStream(resp)
	}
	switch {
	case resp.status == http.StatusNoContent:
		return DequeueStreamResult{}, nil
	case resp.status == http.StatusLocked:
		return DequeueStreamResult{Locked: true, Message: parseErrorBody(resp.body).Message}, nil
	case resp.status == http.StatusGone:
		return DequeueStreamResult{}, &Error{Code: CodeSessionLeaseExpired, Message: errorMessage(resp.status, resp.body), StatusCode: resp.status}
	case !resp.ok():
		return DequeueStreamResult{}, &Error{Code: CodeValidation, Message: errorMessage(resp.status, resp.body), StatusCode: resp.status}
	}

	h := resp.header
	lockID := h.Get("daprmq-lock-id")
	if lockID == "" {
		resp.stream.Close()
		return DequeueStreamResult{}, errors.New("daprmq: dequeue-stream returned no daprmq-lock-id")
	}
	item := &StreamedItem{
		PayloadStream: PayloadStream{Body: resp.stream, ContentType: h.Get("Content-Type"), Length: resp.length},
		Priority:      headerInt(h, "daprmq-priority", 0),
		LockID:        lockID,
		LockExpiresAt: unixSeconds(headerFloat(h, "daprmq-lock-expires-at")),
		DeliveryCount: headerInt(h, "daprmq-delivery-count", 1),
	}
	if at := headerFloat(h, "daprmq-expiry-at"); at != 0 {
		item.ExpiryAt = unixSeconds(at)
	}
	item.ApplicationProperties = propertiesFromHeaders(h)
	return DequeueStreamResult{Item: item}, nil
}

const propertyHeaderPrefix = "app-property-"

// percentEncode writes every byte but RFC 3986's unreserved characters as %XX, which is what the
// server accepts in an app-property-{key} header.
func percentEncode(s string) string {
	const hex = "0123456789ABCDEF"
	var b strings.Builder
	for i := 0; i < len(s); i++ {
		c := s[i]
		if 'a' <= c && c <= 'z' || 'A' <= c && c <= 'Z' || '0' <= c && c <= '9' || c == '-' || c == '.' || c == '_' || c == '~' {
			b.WriteByte(c)
		} else {
			b.WriteByte('%')
			b.WriteByte(hex[c>>4])
			b.WriteByte(hex[c&15])
		}
	}
	return b.String()
}

// propertiesFromHeaders is dequeue-stream's app-property-{key} headers, percent-decoded; nil when none.
// Go canonicalises header names, so keys are read in lowercase, as HTTP/2 sends them.
func propertiesFromHeaders(h http.Header) map[string]string {
	var props map[string]string
	for name, values := range h {
		lower := strings.ToLower(name)
		if !strings.HasPrefix(lower, propertyHeaderPrefix) || len(values) == 0 {
			continue
		}
		value, err := url.PathUnescape(values[0])
		if err != nil {
			value = values[0]
		}
		if props == nil {
			props = map[string]string{}
		}
		props[lower[len(propertyHeaderPrefix):]] = value
	}
	return props
}

// OpenObject opens the payload behind a claim token from a buffered delivery, as a stream.
func (c *Client) OpenObject(ctx context.Context, objectClaimToken string) (*PayloadStream, error) {
	// A read: repeating one whose outcome is unknown is safe.
	resp, err := c.send(ctx, request{
		method: http.MethodGet, operation: "OpenObject", path: "/object/" + url.PathEscape(objectClaimToken),
		stream: true, unknownIsRetryable: true,
	})
	if err != nil {
		return nil, err
	}
	if !resp.ok() {
		drainStream(resp)
		code := Code("")
		switch resp.status {
		case http.StatusBadRequest:
			code = CodeValidation
		case http.StatusGone:
			code = CodeObjectClaimExpired
		case http.StatusNotFound:
			code = CodeObjectNotFound
		}
		return nil, &Error{Code: code, Message: errorMessage(resp.status, resp.body), StatusCode: resp.status}
	}
	return &PayloadStream{Body: resp.stream, ContentType: resp.header.Get("Content-Type"), Length: resp.length}, nil
}

// Body is a delivered item's payload, in the form it was sent: Text for text, Bytes for bytes, with
// its ContentType (application/json by default). A payload too large to deliver inline has neither:
// ObjectClaimToken is set, with PayloadSize, and OpenPayload fetches it.
type Body struct {
	Text             string
	Bytes            []byte
	ContentType      string
	ObjectClaimToken string
	PayloadSize      int64
	// PayloadIsText says, with a claim token, whether the payload was sent as text rather than bytes,
	// so the fetched bytes can be handed on in their form.
	PayloadIsText bool

	open func(ctx context.Context, token string) (*PayloadStream, error)
}

// Payload is the payload's bytes, whichever form it was sent in; nil for a claim token.
func (b Body) Payload() []byte {
	if b.Bytes != nil {
		return b.Bytes
	}
	if b.Text == "" {
		return nil
	}
	return []byte(b.Text)
}

// DecodeJSON unmarshals the payload, in either form, into v.
func (b Body) DecodeJSON(v any) error { return json.Unmarshal(b.Payload(), v) }

// OpenPayload opens the payload as a stream with its content type: fetched by its claim token, or
// the inline payload.
func (b Body) OpenPayload(ctx context.Context) (*PayloadStream, error) {
	if b.ObjectClaimToken == "" {
		payload := b.Payload()
		return &PayloadStream{Body: io.NopCloser(bytes.NewReader(payload)), ContentType: b.ContentType, Length: int64(len(payload))}, nil
	}
	if b.open == nil {
		return nil, errors.New("daprmq: no client to open the object claim token with")
	}
	return b.open(ctx, b.ObjectClaimToken)
}

// bodyOf is a delivery's Body: its inline payload, or its claim token.
func bodyOf(text string, payloadBytes []byte, contentType, token string, size int64, isText bool, open func(context.Context, string) (*PayloadStream, error)) Body {
	if contentType == "" {
		contentType = "application/json"
	}
	b := Body{Text: text, Bytes: payloadBytes, ContentType: contentType}
	if token != "" {
		b.ObjectClaimToken, b.PayloadSize, b.PayloadIsText, b.open = token, size, isText, open
	}
	return b
}

// drainStream reads a streamed response's body into resp.body and closes it, for an error or an
// empty answer.
func drainStream(resp *response) {
	if resp.stream != nil {
		resp.body, _ = io.ReadAll(resp.stream)
		resp.stream.Close()
		resp.stream = nil
	}
}

func headerInt(h http.Header, name string, def int) int {
	if v, err := strconv.Atoi(h.Get(name)); err == nil {
		return v
	}
	return def
}

func headerFloat(h http.Header, name string) float64 {
	v, _ := strconv.ParseFloat(h.Get(name), 64)
	return v
}
