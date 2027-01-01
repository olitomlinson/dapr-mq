package com.daprmq.client;

import com.daprmq.client.types.MessageExpiry;
import com.daprmq.client.errors.LockNotFoundException;
import com.daprmq.client.errors.SessionLockedException;
import com.daprmq.client.errors.SessionLostException;
import com.daprmq.client.errors.StreamClosedException;
import com.daprmq.client.types.SessionDelivery;
import com.daprmq.grpc.ConsumeSessionRequest;
import com.daprmq.grpc.ConsumeSessionResponse;
import com.daprmq.grpc.ConsumeSessionDraining;
import com.daprmq.grpc.SessionAssigned;
import com.daprmq.grpc.SessionDelivered;
import com.daprmq.grpc.SessionDrained;
import com.daprmq.grpc.SessionError;
import com.daprmq.grpc.SessionLost;
import io.grpc.Status;
import io.grpc.stub.StreamObserver;
import org.junit.jupiter.api.AfterEach;
import org.junit.jupiter.api.Test;

import java.util.ArrayList;
import java.util.Iterator;
import java.util.List;
import java.util.concurrent.TimeUnit;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

class SessionStreamTest {

    private FakeRequestObserver<ConsumeSessionRequest> requestObserver;
    private StreamObserver<ConsumeSessionResponse> responseObserver;

    private final long originalDrainTimeout = SessionStream.drainTimeoutMillis;

    @AfterEach
    void restoreDrainTimeout() {
        SessionStream.drainTimeoutMillis = originalDrainTimeout;
    }

    private static ConsumeSessionResponse delivered(String lockId) {
        return ConsumeSessionResponse.newBuilder()
                .setDelivered(SessionDelivered.newBuilder().setLockId(lockId).setPayload("{}").setPriority(0).setLockExpiresAt(1).build())
                .build();
    }

    private SessionStream newStream(ConsumeSessionOptions options) {
        requestObserver = new FakeRequestObserver<>();
        SessionStream.StreamFactory factory = observer -> {
            responseObserver = observer;
            return requestObserver;
        };
        return new SessionStream(factory, "my-queue", options);
    }

    @Test
    void sendsStartFrameImmediately() {
        newStream(new ConsumeSessionOptions("order-42", 45, 5));

        assertEquals(1, requestObserver.sent.size());
        var start = requestObserver.sent.get(0).getStart();
        assertEquals("my-queue", start.getQueueId());
        assertEquals("order-42", start.getSessionId());
        assertEquals(45, start.getLeaseSeconds());
        assertEquals(5, start.getPrefetchCount());
    }

    @Test
    void sendsTheSessionIdleTimeoutOnTheStartFrame() {
        newStream(new ConsumeSessionOptions(null, 30, 1, 5));

        assertEquals(5, requestObserver.sent.get(0).getStart().getSessionIdleTimeoutSeconds());
        assertEquals(0, new ConsumeSessionOptions(null, 30, 1).sessionIdleTimeoutSeconds());
    }

    @Test
    void deliversItemsAfterSessionAssignedAndAcksWriteToTheStream() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());

        responseObserver.onNext(ConsumeSessionResponse.newBuilder()
                .setSessionAssigned(SessionAssigned.newBuilder().setSessionId("s1").setLeaseExpiresAt(100).build())
                .build());
        responseObserver.onNext(ConsumeSessionResponse.newBuilder()
                .setDelivered(SessionDelivered.newBuilder()
                        .setLockId("L1")
                        .setPayload("{\"task\":\"x\"}")
                        .setPriority(0)
                        .setLockExpiresAt(123.0)
                        .build())
                .build());

        Iterator<SessionDelivery> it = stream.iterator();
        assertTrue(it.hasNext());
        SessionDelivery delivery = it.next();
        assertEquals("s1", delivery.sessionId());
        assertEquals("L1", delivery.lockId());
        assertEquals("x", delivery.json().get("task").asText());

        delivery.ack().run();
        assertEquals("L1", requestObserver.sent.get(1).getAck().getLockId());

        responseObserver.onCompleted();
        assertFalse(it.hasNext());
    }

    @Test
    void deliveriesCarryTheirExpiry() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());
        responseObserver.onNext(ConsumeSessionResponse.newBuilder()
                .setDelivered(SessionDelivered.newBuilder().setLockId("L1").setPayload("{}").setPriority(0).setLockExpiresAt(1)
                        .setExpiryAt(1800003600.0).setExpiryTtlSeconds(3600).setOriginalExpiryTtlSeconds(600).build())
                .build());
        responseObserver.onNext(delivered("L2"));
        responseObserver.onCompleted();

        var it = stream.iterator();

        assertEquals(new MessageExpiry(1800003600.0, 3600, 600), it.next().expiry());
        assertEquals(MessageExpiry.NONE, it.next().expiry());
    }

    @Test
    void deadLetterWritesToTheStream() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());
        responseObserver.onNext(ConsumeSessionResponse.newBuilder()
                .setDelivered(SessionDelivered.newBuilder().setLockId("L2").setPayload("{}").setPriority(1).setLockExpiresAt(1).build())
                .build());

        SessionDelivery delivery = stream.iterator().next();
        delivery.deadLetter().run();

        assertEquals("L2", requestObserver.sent.get(1).getDeadLetter().getLockId());
    }

    @Test
    void nackWritesToTheStream() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());
        responseObserver.onNext(ConsumeSessionResponse.newBuilder()
                .setDelivered(SessionDelivered.newBuilder().setLockId("L3").setPayload("{}").setPriority(1).setLockExpiresAt(1).build())
                .build());

        SessionDelivery delivery = stream.iterator().next();
        delivery.nack().run();

        assertEquals("L3", requestObserver.sent.get(1).getNack().getLockId());
    }

    @Test
    void errorFrameThrowsMappedException() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());
        responseObserver.onNext(ConsumeSessionResponse.newBuilder()
                .setError(SessionError.newBuilder().setErrorCode("SESSION_LOCKED").setMessage("locked").build())
                .build());

        Iterator<SessionDelivery> it = stream.iterator();
        assertThrows(SessionLockedException.class, it::hasNext);
    }

    @Test
    void sessionLostFrameThrowsSessionLostException() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());
        responseObserver.onNext(ConsumeSessionResponse.newBuilder()
                .setSessionLost(SessionLost.newBuilder().setMessage("lost the lease").build())
                .build());

        Iterator<SessionDelivery> it = stream.iterator();
        assertThrows(SessionLostException.class, it::hasNext);
    }

    @Test
    void cancelInvokesTheUnderlyingClientCallCancel() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());

        stream.cancel();

        assertTrue(requestObserver.cancelled);
    }

    @Test
    void closeCompletesTheRequestStream() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());

        stream.close();

        assertTrue(requestObserver.completed);
    }

    @Test
    void closeAfterAckingHalfClosesAndLeavesTheCallToTheServer() throws InterruptedException {
        SessionStream.drainTimeoutMillis = 100;
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());
        responseObserver.onNext(delivered("L1"));
        Iterator<SessionDelivery> it = stream.iterator();
        it.next().ack().run();

        stream.close();
        responseObserver.onCompleted(); // the server applies the ack, then ends the stream

        assertFalse(it.hasNext());
        Thread.sleep(300); // past the drain timeout
        assertEquals("L1", requestObserver.sent.get(1).getAck().getLockId());
        assertTrue(requestObserver.completed);
        assertFalse(requestObserver.cancelled, "the call must not be cancelled once the server has ended it");
    }

    @Test
    void closeCancelsTheCallIfTheServerNeverEndsIt() throws InterruptedException {
        SessionStream.drainTimeoutMillis = 100;
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());

        stream.close();

        long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2);
        while (!requestObserver.cancelled && System.nanoTime() < deadline) {
            Thread.sleep(10);
        }
        assertTrue(requestObserver.completed);
        assertTrue(requestObserver.cancelled);
    }

    @Test
    void afterCloseNothingMoreIsHandedOut() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());
        responseObserver.onNext(delivered("L1"));
        Iterator<SessionDelivery> it = stream.iterator();
        assertEquals("L1", it.next().lockId());

        stream.close();
        responseObserver.onNext(delivered("L2"));
        responseObserver.onCompleted();

        assertFalse(it.hasNext());
    }

    @Test
    void settlingAfterCloseThrowsWithoutWriting() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());
        responseObserver.onNext(delivered("L1"));
        SessionDelivery delivery = stream.iterator().next();

        stream.close();

        assertThrows(StreamClosedException.class, () -> delivery.ack().run());
        assertEquals(1, requestObserver.sent.size()); // just the Start frame
    }

    @Test
    void deliveriesCarryTheirApplicationProperties() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());
        responseObserver.onNext(ConsumeSessionResponse.newBuilder()
                .setDelivered(SessionDelivered.newBuilder().setLockId("L1").setPayload("{}").setPriority(0).setLockExpiresAt(1)
                        .putApplicationProperties("tenant", "acme").build())
                .build());
        responseObserver.onNext(delivered("L2"));
        responseObserver.onCompleted();

        var it = stream.iterator();

        assertEquals(java.util.Map.of("tenant", "acme"), it.next().applicationProperties());
        assertEquals(java.util.Map.of(), it.next().applicationProperties());
    }

    private static ConsumeSessionResponse assigned() {
        return ConsumeSessionResponse.newBuilder()
                .setSessionAssigned(SessionAssigned.newBuilder().setSessionId("s1").setLeaseExpiresAt(1).setResumeToken("T")).build();
    }

    /** L1, delivered by a stream that has since gone. */
    private SessionDelivery heldFromABrokenStream() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());
        responseObserver.onNext(assigned());
        responseObserver.onNext(delivered("L1"));
        SessionDelivery held = stream.iterator().next();
        responseObserver.onError(Status.UNAVAILABLE.asRuntimeException());
        return held;
    }

    @Test
    void resumingSendsTheTokenAndHeldLocks_AndHandsThoseOutAgainToSettleOnThisStream() {
        SessionDelivery held = heldFromABrokenStream();
        assertThrows(StreamClosedException.class, () -> held.ack().run()); // that stream has gone

        List<String> claimed = new ArrayList<>();
        SessionStream stream = newStream(new ConsumeSessionOptions("s1", 30, 1).withResume("T", List.of(held))
                .withOnAssigned((sessionId, token) -> claimed.add(sessionId + " " + token)));
        responseObserver.onNext(assigned());
        responseObserver.onNext(delivered("L2"));

        Iterator<SessionDelivery> it = stream.iterator();
        for (String lockId : List.of("L1", "L2")) {
            SessionDelivery delivery = it.next();
            assertEquals(lockId, delivery.lockId());
            assertEquals("{}", delivery.text());
            delivery.ack().run();
        }

        assertEquals(List.of("s1 T"), claimed);
        var start = requestObserver.sent.get(0).getStart();
        assertEquals("s1", start.getSessionId());
        assertEquals("T", start.getResumeToken());
        assertEquals(List.of("L1"), List.copyOf(start.getHeldLockIdsList()));
        assertEquals(List.of("L1", "L2"), requestObserver.sent.stream().skip(1).map(r -> r.getAck().getLockId()).toList());
    }

    @Test
    void handsOutNothingHeldWhenTheSessionWasLost() {
        SessionStream stream = newStream(new ConsumeSessionOptions("s1", 30, 1).withResume("T", List.of(heldFromABrokenStream())));
        responseObserver.onNext(ConsumeSessionResponse.newBuilder().setSessionLost(SessionLost.newBuilder().setMessage("lease ran out")).build());

        assertThrows(SessionLostException.class, stream.iterator()::hasNext);
    }

    @Test
    void serverDrainingEndsTheStream_WithoutSayingTheSessionIsDrained() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());
        responseObserver.onNext(assigned());
        responseObserver.onNext(ConsumeSessionResponse.newBuilder().setDraining(ConsumeSessionDraining.getDefaultInstance()).build());
        responseObserver.onNext(delivered("L1"));
        responseObserver.onError(Status.UNAVAILABLE.asRuntimeException()); // the server has gone

        assertFalse(stream.iterator().hasNext());
        assertTrue(requestObserver.completed);
        assertFalse(stream.drained());
    }

    @Test
    void aRejectedSettlementIsReported_AndTheStreamCarriesOnUntilTheSessionDrains() {
        List<String> rejected = new ArrayList<>();
        SessionStream stream = newStream(ConsumeSessionOptions.defaults()
                .withOnSettleFailed((lockId, error) -> rejected.add(lockId + " " + error.getClass().getSimpleName())));
        responseObserver.onNext(assigned());
        responseObserver.onNext(ConsumeSessionResponse.newBuilder()
                .setError(SessionError.newBuilder().setErrorCode("LOCK_NOT_FOUND").setMessage("gone").setLockId("L0")).build());
        responseObserver.onNext(delivered("L1"));
        responseObserver.onNext(ConsumeSessionResponse.newBuilder().setSessionDrained(SessionDrained.newBuilder().setSessionId("s1")).build());
        responseObserver.onCompleted();

        Iterator<SessionDelivery> it = stream.iterator();
        assertEquals("L1", it.next().lockId());
        assertFalse(it.hasNext());

        assertEquals(List.of("L0 " + LockNotFoundException.class.getSimpleName()), rejected);
        assertTrue(stream.drained());
    }

    @Test
    void stoppingTellsTheServerWhatIsStillToSettle() {
        SessionStream stream = newStream(ConsumeSessionOptions.defaults());

        stream.stopping(List.of("L1"));

        assertEquals(List.of("L1"), List.copyOf(requestObserver.sent.get(1).getStopping().getRunningLockIdsList()));
    }
}
