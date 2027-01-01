package com.daprmq.client;

import io.grpc.stub.ClientCallStreamObserver;

import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;

/** Records what {@link SessionStream} or {@link QueueStream} writes onto the (fake) request stream. */
class FakeRequestObserver<T> extends ClientCallStreamObserver<T> {
    /** Written by the consumer's slot thread, read by the test thread. */
    final List<T> sent = new CopyOnWriteArrayList<>();
    volatile boolean cancelled;
    volatile boolean completed;
    /** Runs when the client half-closes - e.g. a fake server ending the response stream. */
    volatile Runnable onHalfClose = () -> { };
    /** Runs when the client sends anything after Start. */
    volatile Runnable onSettle = () -> { };

    @Override
    public void cancel(String message, Throwable cause) {
        cancelled = true;
    }

    @Override
    public void onNext(T value) {
        sent.add(value);
        if (sent.size() > 1) {
            onSettle.run();
        }
    }

    @Override
    public void onError(Throwable t) {
    }

    @Override
    public void onCompleted() {
        completed = true;
        onHalfClose.run();
    }

    @Override
    public boolean isReady() {
        return true;
    }

    @Override
    public void setOnReadyHandler(Runnable onReadyHandler) {
    }

    @Override
    public void disableAutoInboundFlowControl() {
    }

    @Override
    public void request(int count) {
    }

    @Override
    public void setMessageCompression(boolean enable) {
    }
}
