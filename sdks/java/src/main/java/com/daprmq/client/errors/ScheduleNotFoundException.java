package com.daprmq.client.errors;

/** The scheduled item was delivered, already cancelled, or never existed. */
public class ScheduleNotFoundException extends DaprMQException {
    public ScheduleNotFoundException(String message) {
        super(message, "SCHEDULE_NOT_FOUND");
    }
}
