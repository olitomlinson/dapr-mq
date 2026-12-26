package com.daprmq.client.types;

import java.io.IOException;
import java.io.InputStream;
import java.io.UncheckedIOException;

/**
 * A payload read as a stream, however large. Close it when done: that releases the HTTP response
 * behind it. Closing a {@link StreamedItem} does not release its lock - settle it by lock id.
 */
public class PayloadStream implements AutoCloseable {
    private final InputStream content;
    private final String contentType;
    private final Long length;

    public PayloadStream(InputStream content, String contentType, Long length) {
        this.content = content;
        this.contentType = contentType;
        this.length = length;
    }

    /** An inline payload as a stream, so a consumer reads inline and offloaded payloads one way. */
    public static PayloadStream inline(byte[] data, String contentType) {
        return new PayloadStream(new java.io.ByteArrayInputStream(data), contentType == null || contentType.isEmpty() ? "application/json" : contentType, (long) data.length);
    }

    public InputStream content() {
        return content;
    }

    public String contentType() {
        return contentType;
    }

    /** The payload's length in bytes, when the server sent one. */
    public Long length() {
        return length;
    }

    @Override
    public void close() {
        try {
            content.close();
        } catch (IOException e) {
            throw new UncheckedIOException(e);
        }
    }
}
