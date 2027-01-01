package com.daprmq.client.integration;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * Forwards a local port to the server so a test can break or silence every open connection, or move new ones to
 * another server, without restarting a container, which would re-map its host ports.
 */
final class TcpProxy implements AutoCloseable {
    private final ServerSocket listener = new ServerSocket(0, 50, InetAddress.getLoopbackAddress());
    private final Set<Socket> open = ConcurrentHashMap.newKeySet();
    final AtomicInteger accepted = new AtomicInteger();
    /** Where new connections go. */
    volatile String target;
    private volatile int silentTo; // connections up to this one are silent

    TcpProxy(String target) throws IOException {
        this.target = target;
        Thread accept = new Thread(() -> {
            while (!listener.isClosed()) {
                try {
                    Socket in = listener.accept();
                    String to = this.target;
                    Socket out = new Socket(to.substring(0, to.lastIndexOf(':')), Integer.parseInt(to.substring(to.lastIndexOf(':') + 1)));
                    int number = accepted.incrementAndGet();
                    open.add(in);
                    open.add(out);
                    pipe(in, out, number);
                    pipe(out, in, number);
                } catch (IOException e) {
                    return;
                }
            }
        });
        accept.setDaemon(true);
        accept.start();
    }

    String address() {
        return "127.0.0.1:" + listener.getLocalPort();
    }

    /** Drops every connection open now; new ones are still accepted. */
    void breakConnections() {
        for (Socket s : open) {
            try {
                s.setSoLinger(true, 0); // reset, not a clean close
                s.close();
            } catch (IOException e) {
                // already closed
            }
        }
        open.clear();
    }

    /**
     * Discards everything sent either way on the connections open now and closes nothing, as when a node or its
     * network disappears: neither end is told. New connections work.
     */
    void goSilent() {
        silentTo = accepted.get();
    }

    private void pipe(Socket from, Socket to, int number) {
        Thread t = new Thread(() -> {
            try {
                InputStream in = from.getInputStream();
                OutputStream out = to.getOutputStream();
                byte[] buffer = new byte[64 * 1024];
                for (int read; (read = in.read(buffer)) >= 0; ) {
                    if (number > silentTo) {
                        out.write(buffer, 0, read);
                    }
                }
            } catch (IOException e) {
                // connection dropped
            }
            if (number <= silentTo) {
                return; // the other end isn't told
            }
            try {
                from.close();
                to.close();
            } catch (IOException e) {
                // already closed
            }
        });
        t.setDaemon(true);
        t.start();
    }

    @Override
    public void close() throws IOException {
        listener.close();
        breakConnections();
    }
}
