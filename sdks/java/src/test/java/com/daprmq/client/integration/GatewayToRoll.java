package com.daprmq.client.integration;

import com.daprmq.client.DaprMQClient;

import java.io.IOException;
import java.util.concurrent.TimeUnit;

import static org.junit.jupiter.api.Assertions.assertTrue;

/**
 * A client whose connections go to a gateway of its own, which {@link #roll} terminates as a Kubernetes rollout
 * does, with new connections going to the stack's own API server.
 */
final class GatewayToRoll implements AutoCloseable {
    private final DaprMQServer server;
    private final DaprMQServer.Gateway gateway;
    private final TcpProxy proxy;
    final DaprMQClient client;

    GatewayToRoll(DaprMQServer server) throws IOException {
        this.server = server;
        this.gateway = server.startGateway();
        this.proxy = new TcpProxy(gateway.grpcAddress());
        this.client = DaprMQClient.create(server.httpUrl(), proxy.address());
    }

    /** Checks that it exits without waiting out its 30 s shutdown timeout: at the client's next keepalive ping, up to 10 s later. */
    void roll() {
        proxy.target = server.grpcAddress();
        long began = System.nanoTime();
        gateway.terminate();
        long exitMillis = TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - began);
        assertTrue(exitMillis < 20_000, "the gateway took " + exitMillis + " ms to exit");
    }

    @Override
    public void close() throws IOException {
        client.close();
        proxy.close();
    }
}
