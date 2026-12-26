package com.daprmq.client;

import com.daprmq.client.internal.Json;
import com.daprmq.client.types.DequeueLockedItem;
import com.daprmq.client.types.EnqueueItem;
import com.daprmq.client.types.PayloadStream;
import com.daprmq.client.types.QueueDelivery;
import com.daprmq.grpc.ConsumeDelivered;
import com.daprmq.grpc.ConsumeRequest;
import com.daprmq.grpc.ConsumeResponse;
import com.fasterxml.jackson.databind.JsonNode;
import com.google.protobuf.ByteString;
import io.grpc.stub.StreamObserver;
import org.junit.jupiter.api.AfterEach;
import org.junit.jupiter.api.BeforeEach;
import org.junit.jupiter.api.Test;

import java.net.http.HttpClient;
import java.util.List;
import java.util.concurrent.atomic.AtomicReference;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;
import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertNull;

class TypedPayloadTest {
    private static final byte[] RAW = {1, 2, 3};

    private FakeHttpServer server;
    private DaprMQClient client;

    @BeforeEach
    void setUp() {
        server = new FakeHttpServer();
        client = new DaprMQClient(server.baseUrl(), HttpClient.newHttpClient(), null);
    }

    @AfterEach
    void tearDown() {
        server.close();
    }

    @Test
    void jsonSerializesTheValueIntoText() {
        EnqueueItem item = EnqueueItem.json(java.util.Map.of("orderId", 42));
        assertEquals("{\"orderId\":42}", item.text());
        assertNull(item.bytes());
        assertNull(item.contentType());
    }

    @Test
    void enqueueSendsTextAsPayloadAndBytesAsBase64WithContentType() throws Exception {
        server.respondWith(200, "{\"success\":true,\"message\":\"ok\",\"itemsEnqueued\":2,\"itemsDeduplicated\":0}");

        client.enqueue("q", List.of(EnqueueItem.text("hi", "text/plain"), EnqueueItem.bytes(RAW, "image/png")));

        JsonNode items = Json.MAPPER.readTree(server.lastRequest().body()).get("items");
        assertEquals("hi", items.get(0).get("payload").asText());
        assertEquals("text/plain", items.get(0).get("contentType").asText());
        assertFalse(items.get(0).has("payloadBase64"));
        assertEquals("AQID", items.get(1).get("payloadBase64").asText());
        assertEquals("image/png", items.get(1).get("contentType").asText());
        assertFalse(items.get(1).has("payload"));
    }

    @Test
    void dequeueLockedReturnsEachFormWithItsContentType() {
        server.respondWith(200, "{\"items\":["
                + "{\"payload\":\"hi\",\"contentType\":\"text/plain\",\"priority\":1,\"lockId\":\"L1\",\"lockExpiresAt\":1.0},"
                + "{\"payloadBase64\":\"AQID\",\"contentType\":\"image/png\",\"priority\":1,\"lockId\":\"L2\",\"lockExpiresAt\":1.0}],\"locked\":false}");

        List<DequeueLockedItem> items = client.dequeueLocked("q", 2, 30, null).items();

        assertEquals("hi", items.get(0).text());
        assertNull(items.get(0).bytes());
        assertEquals("text/plain", items.get(0).contentType());
        assertArrayEquals("hi".getBytes(), items.get(0).payload());
        assertNull(items.get(1).text());
        assertArrayEquals(RAW, items.get(1).bytes());
        assertEquals("image/png", items.get(1).contentType());
    }

    @Test
    void decodeJsonReadsEitherForm() {
        record N(int n) {
        }
        server.respondWith(200, "{\"items\":["
                + "{\"payload\":\"{\\\"n\\\":1}\",\"priority\":1,\"lockId\":\"L1\",\"lockExpiresAt\":1.0},"
                + "{\"payloadBase64\":\"eyJuIjoyfQ==\",\"priority\":1,\"lockId\":\"L2\",\"lockExpiresAt\":1.0}],\"locked\":false}");

        List<DequeueLockedItem> items = client.dequeueLocked("q", 2, 30, null).items();

        assertEquals(1, items.get(0).decodeJson(N.class).n());
        assertEquals(2, items.get(1).decodeJson(N.class).n());
        assertEquals("application/json", items.get(0).contentType());
    }

    @Test
    void consumeDeliversPayloadRawAsBytesWithContentType() throws Exception {
        FakeRequestObserver<ConsumeRequest> requestObserver = new FakeRequestObserver<>();
        AtomicReference<StreamObserver<ConsumeResponse>> responses = new AtomicReference<>();
        QueueStream stream = new QueueStream(observer -> {
            responses.set(observer);
            return requestObserver;
        }, "q", ConsumeOptions.defaults());
        responses.get().onNext(ConsumeResponse.newBuilder().setDelivered(ConsumeDelivered.newBuilder()
                .setLockId("L1").setPayloadRaw(ByteString.copyFrom(RAW)).setContentType("image/png")
                .setPriority(1).setLockExpiresAt(1).setDeliveryCount(1)).build());

        QueueDelivery d = stream.iterator().next();

        assertNull(d.text());
        assertArrayEquals(RAW, d.bytes());
        assertEquals("image/png", d.contentType());
        try (PayloadStream opened = d.openPayload().get()) {
            assertArrayEquals(RAW, opened.content().readAllBytes());
            assertEquals("image/png", opened.contentType());
        }
    }

    @Test
    void dequeueLockedSaysWhetherAClaimTokensPayloadWasSentAsText() {
        server.respondWith(200, "{\"items\":["
                + "{\"objectClaimToken\":\"t1\",\"payloadSize\":9,\"payloadIsText\":true,\"contentType\":\"text/plain\",\"priority\":1,\"lockId\":\"L1\",\"lockExpiresAt\":1.0},"
                + "{\"objectClaimToken\":\"t2\",\"payloadSize\":9,\"contentType\":\"image/png\",\"priority\":1,\"lockId\":\"L2\",\"lockExpiresAt\":1.0},"
                + "{\"payload\":\"hi\",\"contentType\":\"text/plain\",\"priority\":1,\"lockId\":\"L3\",\"lockExpiresAt\":1.0}],\"locked\":false}");

        List<DequeueLockedItem> items = client.dequeueLocked("q", 3, 30, null).items();

        assertEquals(Boolean.TRUE, items.get(0).payloadIsText());
        assertEquals(Boolean.FALSE, items.get(1).payloadIsText());
        assertNull(items.get(2).payloadIsText());
    }

    @Test
    void consumeSaysWhetherAClaimTokensPayloadWasSentAsText() {
        FakeRequestObserver<ConsumeRequest> requestObserver = new FakeRequestObserver<>();
        AtomicReference<StreamObserver<ConsumeResponse>> responses = new AtomicReference<>();
        QueueStream stream = new QueueStream(observer -> {
            responses.set(observer);
            return requestObserver;
        }, "q", ConsumeOptions.defaults());
        responses.get().onNext(ConsumeResponse.newBuilder().setDelivered(ConsumeDelivered.newBuilder()
                .setLockId("L1").setContentType("text/plain").setObjectClaimToken("t1").setPayloadSize(9).setPayloadIsText(true)
                .setPriority(1).setLockExpiresAt(1).setDeliveryCount(1)).build());

        QueueDelivery d = stream.iterator().next();

        assertEquals(Boolean.TRUE, d.payloadIsText());
    }
}
