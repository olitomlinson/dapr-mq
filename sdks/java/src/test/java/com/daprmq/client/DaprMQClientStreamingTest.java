package com.daprmq.client;

import com.daprmq.client.errors.DaprMQException;
import com.daprmq.client.errors.DaprMQUnavailableException;
import com.daprmq.client.types.DequeueStreamResult;
import com.daprmq.client.types.EnqueueStreamOptions;
import com.daprmq.client.types.StreamedItem;
import com.sun.net.httpserver.HttpExchange;
import com.sun.net.httpserver.HttpServer;
import org.junit.jupiter.api.AfterEach;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;

import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.http.HttpClient;
import java.nio.charset.StandardCharsets;
import java.time.Duration;
import java.time.Instant;
import java.util.List;
import java.util.Map;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.Consumer;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;
import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTimeoutPreemptively;
import static org.junit.jupiter.api.Assertions.assertTrue;

/** enqueueStream, dequeueStream and openObject against a fake server that controls when bodies are written. */
class DaprMQClientStreamingTest {
    private static final String OK = "{\"success\":true,\"message\":\"ok\",\"itemsEnqueued\":1,\"itemsDeduplicated\":0}";
    private static final RetryOptions FAST = RetryOptions.defaults()
            .withTimeout(Duration.ofSeconds(5))
            .withMinAttemptWindow(Duration.ofMillis(10))
            .withBackoff(Duration.ofMillis(1), Duration.ofMillis(5));

    /** What the fake server saw of one request. */
    record Seen(String method, String path, Map<String, String> headers, byte[] body) {
    }

    private final List<Seen> seen = new CopyOnWriteArrayList<>();
    private HttpServer server;

    @AfterEach
    void stop() {
        if (server != null) {
            server.stop(0);
        }
    }

    /** Answers each request with {@code responder}, after recording it. */
    private DaprMQClient clientFor(Consumer<HttpExchange> responder) throws IOException {
        server = HttpServer.create(new InetSocketAddress("localhost", 0), 0);
        server.createContext("/", exchange -> {
            byte[] body = exchange.getRequestBody().readAllBytes();
            Map<String, String> headers = new java.util.HashMap<>();
            exchange.getRequestHeaders().forEach((k, v) -> headers.put(k.toLowerCase(), v.get(0)));
            seen.add(new Seen(exchange.getRequestMethod(), exchange.getRequestURI().getRawPath(), headers, body));
            responder.accept(exchange);
            exchange.close();
        });
        server.start();
        return new DaprMQClient("http://localhost:" + server.getAddress().getPort(), HttpClient.newHttpClient(), null, null, FAST);
    }

    private static void respond(HttpExchange exchange, int status, String body, Map<String, String> headers) {
        try {
            headers.forEach((k, v) -> exchange.getResponseHeaders().add(k, v));
            byte[] bytes = body.getBytes(StandardCharsets.UTF_8);
            if (bytes.length == 0) {
                exchange.sendResponseHeaders(status, -1);
            } else {
                exchange.sendResponseHeaders(status, bytes.length);
                exchange.getResponseBody().write(bytes);
            }
        } catch (IOException e) {
            throw new RuntimeException(e);
        }
    }

    private static Consumer<HttpExchange> json(int status, String body) {
        return exchange -> respond(exchange, status, body, Map.of("content-type", "application/json"));
    }

    @Test
    void enqueueStreamSendsTheBodyAndOptionsAsHeaders() throws IOException {
        DaprMQClient client = clientFor(json(200, OK));
        byte[] bytes = {1, 2, 3, 4};

        assertTrue(client.enqueueStream("my queue", new ByteArrayInputStream(bytes), "image/png",
                EnqueueStreamOptions.defaults().withPriority(0).withIdempotencyKey("k1").withSessionId("s1")
                        .withExpiryTtlSeconds(600).withDeliverAt(Instant.parse("2030-01-02T03:04:05Z"))).success());

        Seen request = seen.get(0);
        assertEquals("POST", request.method());
        assertEquals("/queue/my%20queue/enqueue-stream", request.path());
        assertArrayEquals(bytes, request.body());
        assertEquals("image/png", request.headers().get("content-type"));
        assertEquals("0", request.headers().get("daprmq-priority"));
        assertEquals("k1", request.headers().get("daprmq-idempotency-key"));
        assertEquals("s1", request.headers().get("daprmq-session-id"));
        assertEquals("600", request.headers().get("daprmq-expiry-ttl-seconds"));
        assertEquals("2030-01-02T03:04:05Z", request.headers().get("daprmq-deliver-at"));
    }

    @Test
    void enqueueStreamFromASupplierIsRetriedWithTheWholeBody() throws IOException {
        AtomicInteger answers = new AtomicInteger();
        DaprMQClient client = clientFor(exchange -> {
            if (answers.getAndIncrement() == 0) {
                respond(exchange, 503, "{\"message\":\"down\"}", Map.of("daprmq-delivery", "not-delivered"));
            } else {
                json(200, OK).accept(exchange);
            }
        });
        byte[] bytes = "payload".getBytes(StandardCharsets.UTF_8);
        AtomicInteger opened = new AtomicInteger();

        client.enqueueStream("q", () -> {
            opened.incrementAndGet();
            return new ByteArrayInputStream(bytes);
        }, "text/plain", EnqueueStreamOptions.defaults());

        assertEquals(2, seen.size());
        assertEquals(2, opened.get());
        assertArrayEquals(bytes, seen.get(1).body());
    }

    @Test
    void enqueueStreamFromAnInputStreamIsNotRetried() throws IOException {
        DaprMQClient client = clientFor(exchange ->
                respond(exchange, 503, "{\"message\":\"down\"}", Map.of("daprmq-delivery", "not-delivered")));

        assertThrows(DaprMQUnavailableException.class, () ->
                client.enqueueStream("q", new ByteArrayInputStream(new byte[]{1}), "text/plain"));
        assertEquals(1, seen.size());
    }

    @ParameterizedTest
    @CsvSource({"413,PayloadTooLargeException", "507,ObjectStoreFullException", "400,ValidationException"})
    void enqueueStreamMapsFailures(int status, String expected) throws IOException {
        DaprMQClient client = clientFor(json(status, "{\"message\":\"no\"}"));

        DaprMQException ex = assertThrows(DaprMQException.class, () ->
                client.enqueueStream("q", new ByteArrayInputStream(new byte[]{1}), "text/plain"));
        assertEquals(expected, ex.getClass().getSimpleName());
    }

    @Test
    void dequeueStreamReturnsOnTheHeadersBeforeTheBodyIsSent() throws Exception {
        CountDownLatch releaseBody = new CountDownLatch(1);
        DaprMQClient client = clientFor(exchange -> {
            try {
                exchange.getResponseHeaders().add("content-type", "video/mp4");
                exchange.getResponseHeaders().add("daprmq-lock-id", "l1");
                exchange.getResponseHeaders().add("daprmq-lock-expires-at", "1234.5");
                exchange.getResponseHeaders().add("daprmq-priority", "2");
                exchange.getResponseHeaders().add("daprmq-delivery-count", "3");
                exchange.getResponseHeaders().add("daprmq-expiry-at", "9999.25");
                exchange.sendResponseHeaders(200, 4);
                exchange.getResponseBody().flush();
                releaseBody.await(10, TimeUnit.SECONDS); // the body waits until the client has returned
                exchange.getResponseBody().write(new byte[]{9, 8, 7, 6});
            } catch (IOException | InterruptedException e) {
                throw new RuntimeException(e);
            }
        });

        // Buffering the body would hold this call until the server's 10 s wait ran out.
        DequeueStreamResult result = assertTimeoutPreemptively(Duration.ofSeconds(5),
                () -> client.dequeueStream("q", 90, "lease-1", true));

        try (StreamedItem item = result.item()) {
            assertEquals("video/mp4", item.contentType());
            assertEquals(4L, item.length());
            assertEquals("l1", item.lockId());
            assertEquals(1234.5, item.lockExpiresAt());
            assertEquals(2, item.priority());
            assertEquals(3, item.deliveryCount());
            assertEquals(9999.25, item.expiryAt());
            releaseBody.countDown();
            assertArrayEquals(new byte[]{9, 8, 7, 6}, item.content().readAllBytes());
        }
        Map<String, String> headers = seen.get(0).headers();
        assertEquals("/queue/q/dequeue-stream", seen.get(0).path());
        assertEquals("true", headers.get("daprmq-require-ack"));
        assertEquals("90", headers.get("daprmq-ttl-seconds"));
        assertEquals("lease-1", headers.get("daprmq-lease-id"));
        assertEquals("true", headers.get("daprmq-allow-competing-consumers"));
    }

    @Test
    void dequeueStreamEmptyQueueReturnsNull() throws IOException {
        assertNull(clientFor(json(204, "")).dequeueStream("q"));
    }

    @Test
    void dequeueStreamLockedReportsLocked() throws IOException {
        DequeueStreamResult result = clientFor(json(423, "{\"message\":\"locked\"}")).dequeueStream("q");

        assertTrue(result.locked());
        assertNull(result.item());
        assertEquals("locked", result.message());
    }

    @Test
    void openObjectEscapesTheTokenAndStreamsThePayload() throws IOException {
        DaprMQClient client = clientFor(exchange -> respond(exchange, 200, "{\"a\":1}", Map.of("content-type", "application/json")));

        try (var payload = client.openObject("a/b+c")) {
            assertEquals("application/json", payload.contentType());
            assertEquals("{\"a\":1}", new String(payload.content().readAllBytes(), StandardCharsets.UTF_8));
        }
        assertEquals("GET", seen.get(0).method());
        assertEquals("/object/a%2Fb%2Bc", seen.get(0).path());
    }

    @ParameterizedTest
    @CsvSource({"400,ValidationException", "410,ObjectClaimExpiredException", "404,ObjectNotFoundException"})
    void openObjectMapsFailures(int status, String expected) throws IOException {
        DaprMQClient client = clientFor(json(status, "{\"message\":\"no\"}"));

        DaprMQException ex = assertThrows(DaprMQException.class, () -> client.openObject("tok"));
        assertEquals(expected, ex.getClass().getSimpleName());
    }

    @Test
    void enqueueStreamSendsEachApplicationPropertyAsAPercentEncodedHeader() throws IOException {
        DaprMQClient client = clientFor(json(200, OK));

        client.enqueueStream("q", new ByteArrayInputStream(new byte[]{1}), "text/plain",
                EnqueueStreamOptions.defaults().withApplicationProperties(Map.of("tenant", "acme", "greeting", "h\u00e9llo \u2713")));

        Map<String, String> headers = seen.get(0).headers();
        assertEquals("acme", headers.get("app-property-tenant"));
        assertEquals("h%C3%A9llo%20%E2%9C%93", headers.get("app-property-greeting"));
    }

    @Test
    void dequeueStreamDecodesApplicationPropertyHeaders() throws IOException {
        DaprMQClient client = clientFor(exchange -> respond(exchange, 200, "x", Map.of(
                "content-type", "text/plain", "daprmq-lock-id", "L1",
                "app-property-tenant", "acme", "app-property-greeting", "h%C3%A9llo%20%E2%9C%93")));

        DequeueStreamResult result = client.dequeueStream("q");

        assertEquals(Map.of("tenant", "acme", "greeting", "h\u00e9llo \u2713"), result.item().applicationProperties());
        result.item().close();
    }
}
