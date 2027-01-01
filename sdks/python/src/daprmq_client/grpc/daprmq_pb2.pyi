import datetime

from google.protobuf import timestamp_pb2 as _timestamp_pb2
from google.protobuf.internal import containers as _containers
from google.protobuf.internal import enum_type_wrapper as _enum_type_wrapper
from google.protobuf import descriptor as _descriptor
from google.protobuf import message as _message
from collections.abc import Iterable as _Iterable, Mapping as _Mapping
from typing import ClassVar as _ClassVar, Optional as _Optional, Union as _Union

DESCRIPTOR: _descriptor.FileDescriptor

class ConsumeLockRenewal(int, metaclass=_enum_type_wrapper.EnumTypeWrapper):
    __slots__ = ()
    RENEW_DELIVERED: _ClassVar[ConsumeLockRenewal]
    RENEW_STARTED: _ClassVar[ConsumeLockRenewal]
RENEW_DELIVERED: ConsumeLockRenewal
RENEW_STARTED: ConsumeLockRenewal

class ApplicationProperties(_message.Message):
    __slots__ = ("values",)
    class ValuesEntry(_message.Message):
        __slots__ = ("key", "value")
        KEY_FIELD_NUMBER: _ClassVar[int]
        VALUE_FIELD_NUMBER: _ClassVar[int]
        key: str
        value: str
        def __init__(self, key: _Optional[str] = ..., value: _Optional[str] = ...) -> None: ...
    VALUES_FIELD_NUMBER: _ClassVar[int]
    values: _containers.ScalarMap[str, str]
    def __init__(self, values: _Optional[_Mapping[str, str]] = ...) -> None: ...

class ItemPayload(_message.Message):
    __slots__ = ("payload", "payload_raw")
    PAYLOAD_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_RAW_FIELD_NUMBER: _ClassVar[int]
    payload: str
    payload_raw: bytes
    def __init__(self, payload: _Optional[str] = ..., payload_raw: _Optional[bytes] = ...) -> None: ...

class EnqueueItem(_message.Message):
    __slots__ = ("payload", "payload_raw", "content_type", "priority", "idempotency_key", "session_id", "expiry_ttl_seconds", "deliver_at", "application_properties")
    class ApplicationPropertiesEntry(_message.Message):
        __slots__ = ("key", "value")
        KEY_FIELD_NUMBER: _ClassVar[int]
        VALUE_FIELD_NUMBER: _ClassVar[int]
        key: str
        value: str
        def __init__(self, key: _Optional[str] = ..., value: _Optional[str] = ...) -> None: ...
    PAYLOAD_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_RAW_FIELD_NUMBER: _ClassVar[int]
    CONTENT_TYPE_FIELD_NUMBER: _ClassVar[int]
    PRIORITY_FIELD_NUMBER: _ClassVar[int]
    IDEMPOTENCY_KEY_FIELD_NUMBER: _ClassVar[int]
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    EXPIRY_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    DELIVER_AT_FIELD_NUMBER: _ClassVar[int]
    APPLICATION_PROPERTIES_FIELD_NUMBER: _ClassVar[int]
    payload: str
    payload_raw: bytes
    content_type: str
    priority: int
    idempotency_key: str
    session_id: str
    expiry_ttl_seconds: int
    deliver_at: _timestamp_pb2.Timestamp
    application_properties: _containers.ScalarMap[str, str]
    def __init__(self, payload: _Optional[str] = ..., payload_raw: _Optional[bytes] = ..., content_type: _Optional[str] = ..., priority: _Optional[int] = ..., idempotency_key: _Optional[str] = ..., session_id: _Optional[str] = ..., expiry_ttl_seconds: _Optional[int] = ..., deliver_at: _Optional[_Union[datetime.datetime, _timestamp_pb2.Timestamp, _Mapping]] = ..., application_properties: _Optional[_Mapping[str, str]] = ...) -> None: ...

class EnqueueRequest(_message.Message):
    __slots__ = ("queue_id", "items")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    ITEMS_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    items: _containers.RepeatedCompositeFieldContainer[EnqueueItem]
    def __init__(self, queue_id: _Optional[str] = ..., items: _Optional[_Iterable[_Union[EnqueueItem, _Mapping]]] = ...) -> None: ...

class EnqueueResponse(_message.Message):
    __slots__ = ("success", "message", "items_enqueued", "items_deduplicated", "items_scheduled", "schedule_ids")
    SUCCESS_FIELD_NUMBER: _ClassVar[int]
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    ITEMS_ENQUEUED_FIELD_NUMBER: _ClassVar[int]
    ITEMS_DEDUPLICATED_FIELD_NUMBER: _ClassVar[int]
    ITEMS_SCHEDULED_FIELD_NUMBER: _ClassVar[int]
    SCHEDULE_IDS_FIELD_NUMBER: _ClassVar[int]
    success: bool
    message: str
    items_enqueued: int
    items_deduplicated: int
    items_scheduled: int
    schedule_ids: _containers.RepeatedScalarFieldContainer[str]
    def __init__(self, success: _Optional[bool] = ..., message: _Optional[str] = ..., items_enqueued: _Optional[int] = ..., items_deduplicated: _Optional[int] = ..., items_scheduled: _Optional[int] = ..., schedule_ids: _Optional[_Iterable[str]] = ...) -> None: ...

class CancelScheduledRequest(_message.Message):
    __slots__ = ("queue_id", "schedule_id")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    SCHEDULE_ID_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    schedule_id: str
    def __init__(self, queue_id: _Optional[str] = ..., schedule_id: _Optional[str] = ...) -> None: ...

class CancelScheduledResponse(_message.Message):
    __slots__ = ("success",)
    SUCCESS_FIELD_NUMBER: _ClassVar[int]
    success: bool
    def __init__(self, success: _Optional[bool] = ...) -> None: ...

class DequeueRequest(_message.Message):
    __slots__ = ("queue_id", "count", "lease_id")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    COUNT_FIELD_NUMBER: _ClassVar[int]
    LEASE_ID_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    count: int
    lease_id: str
    def __init__(self, queue_id: _Optional[str] = ..., count: _Optional[int] = ..., lease_id: _Optional[str] = ...) -> None: ...

class DequeueResponse(_message.Message):
    __slots__ = ("success", "empty", "locked")
    SUCCESS_FIELD_NUMBER: _ClassVar[int]
    EMPTY_FIELD_NUMBER: _ClassVar[int]
    LOCKED_FIELD_NUMBER: _ClassVar[int]
    success: DequeueSuccess
    empty: DequeueEmpty
    locked: DequeueBlocked
    def __init__(self, success: _Optional[_Union[DequeueSuccess, _Mapping]] = ..., empty: _Optional[_Union[DequeueEmpty, _Mapping]] = ..., locked: _Optional[_Union[DequeueBlocked, _Mapping]] = ...) -> None: ...

class DequeueSuccess(_message.Message):
    __slots__ = ("payload", "priority", "expiry_at", "expiry_ttl_seconds", "original_expiry_ttl_seconds", "object_claim_token", "payload_size", "content_type", "application_properties", "payload_is_text")
    PAYLOAD_FIELD_NUMBER: _ClassVar[int]
    PRIORITY_FIELD_NUMBER: _ClassVar[int]
    EXPIRY_AT_FIELD_NUMBER: _ClassVar[int]
    EXPIRY_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    ORIGINAL_EXPIRY_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    OBJECT_CLAIM_TOKEN_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_SIZE_FIELD_NUMBER: _ClassVar[int]
    CONTENT_TYPE_FIELD_NUMBER: _ClassVar[int]
    APPLICATION_PROPERTIES_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_IS_TEXT_FIELD_NUMBER: _ClassVar[int]
    payload: _containers.RepeatedCompositeFieldContainer[ItemPayload]
    priority: _containers.RepeatedScalarFieldContainer[int]
    expiry_at: _containers.RepeatedScalarFieldContainer[float]
    expiry_ttl_seconds: _containers.RepeatedScalarFieldContainer[int]
    original_expiry_ttl_seconds: _containers.RepeatedScalarFieldContainer[int]
    object_claim_token: _containers.RepeatedScalarFieldContainer[str]
    payload_size: _containers.RepeatedScalarFieldContainer[int]
    content_type: _containers.RepeatedScalarFieldContainer[str]
    application_properties: _containers.RepeatedCompositeFieldContainer[ApplicationProperties]
    payload_is_text: _containers.RepeatedScalarFieldContainer[bool]
    def __init__(self, payload: _Optional[_Iterable[_Union[ItemPayload, _Mapping]]] = ..., priority: _Optional[_Iterable[int]] = ..., expiry_at: _Optional[_Iterable[float]] = ..., expiry_ttl_seconds: _Optional[_Iterable[int]] = ..., original_expiry_ttl_seconds: _Optional[_Iterable[int]] = ..., object_claim_token: _Optional[_Iterable[str]] = ..., payload_size: _Optional[_Iterable[int]] = ..., content_type: _Optional[_Iterable[str]] = ..., application_properties: _Optional[_Iterable[_Union[ApplicationProperties, _Mapping]]] = ..., payload_is_text: _Optional[_Iterable[bool]] = ...) -> None: ...

class DequeueEmpty(_message.Message):
    __slots__ = ("message",)
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    message: str
    def __init__(self, message: _Optional[str] = ...) -> None: ...

class DequeueBlocked(_message.Message):
    __slots__ = ("message", "lock_expires_at")
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    LOCK_EXPIRES_AT_FIELD_NUMBER: _ClassVar[int]
    message: str
    lock_expires_at: float
    def __init__(self, message: _Optional[str] = ..., lock_expires_at: _Optional[float] = ...) -> None: ...

class DequeueLockedRequest(_message.Message):
    __slots__ = ("queue_id", "ttl_seconds", "allow_competing_consumers", "count", "lease_id")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    ALLOW_COMPETING_CONSUMERS_FIELD_NUMBER: _ClassVar[int]
    COUNT_FIELD_NUMBER: _ClassVar[int]
    LEASE_ID_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    ttl_seconds: int
    allow_competing_consumers: bool
    count: int
    lease_id: str
    def __init__(self, queue_id: _Optional[str] = ..., ttl_seconds: _Optional[int] = ..., allow_competing_consumers: _Optional[bool] = ..., count: _Optional[int] = ..., lease_id: _Optional[str] = ...) -> None: ...

class DequeueLockedResponse(_message.Message):
    __slots__ = ("success", "empty", "locked")
    SUCCESS_FIELD_NUMBER: _ClassVar[int]
    EMPTY_FIELD_NUMBER: _ClassVar[int]
    LOCKED_FIELD_NUMBER: _ClassVar[int]
    success: DequeueLockedSuccess
    empty: DequeueEmpty
    locked: DequeueBlocked
    def __init__(self, success: _Optional[_Union[DequeueLockedSuccess, _Mapping]] = ..., empty: _Optional[_Union[DequeueEmpty, _Mapping]] = ..., locked: _Optional[_Union[DequeueBlocked, _Mapping]] = ...) -> None: ...

class DequeueLockedSuccess(_message.Message):
    __slots__ = ("payload", "priority", "lock_id", "lock_expires_at", "expiry_at", "expiry_ttl_seconds", "original_expiry_ttl_seconds", "object_claim_token", "payload_size", "content_type", "application_properties", "payload_is_text", "delivery_count")
    PAYLOAD_FIELD_NUMBER: _ClassVar[int]
    PRIORITY_FIELD_NUMBER: _ClassVar[int]
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    LOCK_EXPIRES_AT_FIELD_NUMBER: _ClassVar[int]
    EXPIRY_AT_FIELD_NUMBER: _ClassVar[int]
    EXPIRY_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    ORIGINAL_EXPIRY_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    OBJECT_CLAIM_TOKEN_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_SIZE_FIELD_NUMBER: _ClassVar[int]
    CONTENT_TYPE_FIELD_NUMBER: _ClassVar[int]
    APPLICATION_PROPERTIES_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_IS_TEXT_FIELD_NUMBER: _ClassVar[int]
    DELIVERY_COUNT_FIELD_NUMBER: _ClassVar[int]
    payload: _containers.RepeatedCompositeFieldContainer[ItemPayload]
    priority: _containers.RepeatedScalarFieldContainer[int]
    lock_id: _containers.RepeatedScalarFieldContainer[str]
    lock_expires_at: _containers.RepeatedScalarFieldContainer[float]
    expiry_at: _containers.RepeatedScalarFieldContainer[float]
    expiry_ttl_seconds: _containers.RepeatedScalarFieldContainer[int]
    original_expiry_ttl_seconds: _containers.RepeatedScalarFieldContainer[int]
    object_claim_token: _containers.RepeatedScalarFieldContainer[str]
    payload_size: _containers.RepeatedScalarFieldContainer[int]
    content_type: _containers.RepeatedScalarFieldContainer[str]
    application_properties: _containers.RepeatedCompositeFieldContainer[ApplicationProperties]
    payload_is_text: _containers.RepeatedScalarFieldContainer[bool]
    delivery_count: _containers.RepeatedScalarFieldContainer[int]
    def __init__(self, payload: _Optional[_Iterable[_Union[ItemPayload, _Mapping]]] = ..., priority: _Optional[_Iterable[int]] = ..., lock_id: _Optional[_Iterable[str]] = ..., lock_expires_at: _Optional[_Iterable[float]] = ..., expiry_at: _Optional[_Iterable[float]] = ..., expiry_ttl_seconds: _Optional[_Iterable[int]] = ..., original_expiry_ttl_seconds: _Optional[_Iterable[int]] = ..., object_claim_token: _Optional[_Iterable[str]] = ..., payload_size: _Optional[_Iterable[int]] = ..., content_type: _Optional[_Iterable[str]] = ..., application_properties: _Optional[_Iterable[_Union[ApplicationProperties, _Mapping]]] = ..., payload_is_text: _Optional[_Iterable[bool]] = ..., delivery_count: _Optional[_Iterable[int]] = ...) -> None: ...

class AcknowledgeRequest(_message.Message):
    __slots__ = ("queue_id", "lock_id", "lease_id")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    LEASE_ID_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    lock_id: str
    lease_id: str
    def __init__(self, queue_id: _Optional[str] = ..., lock_id: _Optional[str] = ..., lease_id: _Optional[str] = ...) -> None: ...

class AcknowledgeResponse(_message.Message):
    __slots__ = ("success", "message", "items_acknowledged", "error_code")
    SUCCESS_FIELD_NUMBER: _ClassVar[int]
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    ITEMS_ACKNOWLEDGED_FIELD_NUMBER: _ClassVar[int]
    ERROR_CODE_FIELD_NUMBER: _ClassVar[int]
    success: bool
    message: str
    items_acknowledged: int
    error_code: str
    def __init__(self, success: _Optional[bool] = ..., message: _Optional[str] = ..., items_acknowledged: _Optional[int] = ..., error_code: _Optional[str] = ...) -> None: ...

class AcknowledgeBatchRequest(_message.Message):
    __slots__ = ("queue_id", "lock_ids", "lease_id")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    LOCK_IDS_FIELD_NUMBER: _ClassVar[int]
    LEASE_ID_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    lock_ids: _containers.RepeatedScalarFieldContainer[str]
    lease_id: str
    def __init__(self, queue_id: _Optional[str] = ..., lock_ids: _Optional[_Iterable[str]] = ..., lease_id: _Optional[str] = ...) -> None: ...

class AcknowledgeResult(_message.Message):
    __slots__ = ("lock_id", "outcome")
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    OUTCOME_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    outcome: str
    def __init__(self, lock_id: _Optional[str] = ..., outcome: _Optional[str] = ...) -> None: ...

class AcknowledgeBatchResponse(_message.Message):
    __slots__ = ("success", "message", "items_acknowledged", "error_code", "results")
    SUCCESS_FIELD_NUMBER: _ClassVar[int]
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    ITEMS_ACKNOWLEDGED_FIELD_NUMBER: _ClassVar[int]
    ERROR_CODE_FIELD_NUMBER: _ClassVar[int]
    RESULTS_FIELD_NUMBER: _ClassVar[int]
    success: bool
    message: str
    items_acknowledged: int
    error_code: str
    results: _containers.RepeatedCompositeFieldContainer[AcknowledgeResult]
    def __init__(self, success: _Optional[bool] = ..., message: _Optional[str] = ..., items_acknowledged: _Optional[int] = ..., error_code: _Optional[str] = ..., results: _Optional[_Iterable[_Union[AcknowledgeResult, _Mapping]]] = ...) -> None: ...

class NackRequest(_message.Message):
    __slots__ = ("queue_id", "lock_id", "lease_id")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    LEASE_ID_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    lock_id: str
    lease_id: str
    def __init__(self, queue_id: _Optional[str] = ..., lock_id: _Optional[str] = ..., lease_id: _Optional[str] = ...) -> None: ...

class NackResponse(_message.Message):
    __slots__ = ("success", "message", "error_code", "dead_lettered", "delivery_count", "dlq_id")
    SUCCESS_FIELD_NUMBER: _ClassVar[int]
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    ERROR_CODE_FIELD_NUMBER: _ClassVar[int]
    DEAD_LETTERED_FIELD_NUMBER: _ClassVar[int]
    DELIVERY_COUNT_FIELD_NUMBER: _ClassVar[int]
    DLQ_ID_FIELD_NUMBER: _ClassVar[int]
    success: bool
    message: str
    error_code: str
    dead_lettered: bool
    delivery_count: int
    dlq_id: str
    def __init__(self, success: _Optional[bool] = ..., message: _Optional[str] = ..., error_code: _Optional[str] = ..., dead_lettered: _Optional[bool] = ..., delivery_count: _Optional[int] = ..., dlq_id: _Optional[str] = ...) -> None: ...

class ExtendLockRequest(_message.Message):
    __slots__ = ("queue_id", "lock_id", "additional_ttl_seconds", "lease_id")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    ADDITIONAL_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    LEASE_ID_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    lock_id: str
    additional_ttl_seconds: int
    lease_id: str
    def __init__(self, queue_id: _Optional[str] = ..., lock_id: _Optional[str] = ..., additional_ttl_seconds: _Optional[int] = ..., lease_id: _Optional[str] = ...) -> None: ...

class ExtendLockResponse(_message.Message):
    __slots__ = ("success", "new_expires_at", "error_code", "error_message")
    SUCCESS_FIELD_NUMBER: _ClassVar[int]
    NEW_EXPIRES_AT_FIELD_NUMBER: _ClassVar[int]
    ERROR_CODE_FIELD_NUMBER: _ClassVar[int]
    ERROR_MESSAGE_FIELD_NUMBER: _ClassVar[int]
    success: bool
    new_expires_at: float
    error_code: str
    error_message: str
    def __init__(self, success: _Optional[bool] = ..., new_expires_at: _Optional[float] = ..., error_code: _Optional[str] = ..., error_message: _Optional[str] = ...) -> None: ...

class DeadLetterRequest(_message.Message):
    __slots__ = ("queue_id", "lock_id", "lease_id")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    LEASE_ID_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    lock_id: str
    lease_id: str
    def __init__(self, queue_id: _Optional[str] = ..., lock_id: _Optional[str] = ..., lease_id: _Optional[str] = ...) -> None: ...

class DeadLetterResponse(_message.Message):
    __slots__ = ("success", "error")
    SUCCESS_FIELD_NUMBER: _ClassVar[int]
    ERROR_FIELD_NUMBER: _ClassVar[int]
    success: DeadLetterSuccess
    error: DeadLetterError
    def __init__(self, success: _Optional[_Union[DeadLetterSuccess, _Mapping]] = ..., error: _Optional[_Union[DeadLetterError, _Mapping]] = ...) -> None: ...

class DeadLetterSuccess(_message.Message):
    __slots__ = ("dlq_id",)
    DLQ_ID_FIELD_NUMBER: _ClassVar[int]
    dlq_id: str
    def __init__(self, dlq_id: _Optional[str] = ...) -> None: ...

class DeadLetterError(_message.Message):
    __slots__ = ("error_code", "message")
    ERROR_CODE_FIELD_NUMBER: _ClassVar[int]
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    error_code: str
    message: str
    def __init__(self, error_code: _Optional[str] = ..., message: _Optional[str] = ...) -> None: ...

class AcceptSessionRequest(_message.Message):
    __slots__ = ("queue_id", "session_id", "lease_seconds")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    LEASE_SECONDS_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    session_id: str
    lease_seconds: int
    def __init__(self, queue_id: _Optional[str] = ..., session_id: _Optional[str] = ..., lease_seconds: _Optional[int] = ...) -> None: ...

class AcceptSessionResponse(_message.Message):
    __slots__ = ("session_id", "lease_id", "lease_expires_at")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    LEASE_ID_FIELD_NUMBER: _ClassVar[int]
    LEASE_EXPIRES_AT_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    lease_id: str
    lease_expires_at: float
    def __init__(self, session_id: _Optional[str] = ..., lease_id: _Optional[str] = ..., lease_expires_at: _Optional[float] = ...) -> None: ...

class RenewSessionLeaseRequest(_message.Message):
    __slots__ = ("queue_id", "session_id", "lease_id", "additional_seconds")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    LEASE_ID_FIELD_NUMBER: _ClassVar[int]
    ADDITIONAL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    session_id: str
    lease_id: str
    additional_seconds: int
    def __init__(self, queue_id: _Optional[str] = ..., session_id: _Optional[str] = ..., lease_id: _Optional[str] = ..., additional_seconds: _Optional[int] = ...) -> None: ...

class RenewSessionLeaseResponse(_message.Message):
    __slots__ = ("new_expires_at",)
    NEW_EXPIRES_AT_FIELD_NUMBER: _ClassVar[int]
    new_expires_at: float
    def __init__(self, new_expires_at: _Optional[float] = ...) -> None: ...

class ReleaseSessionRequest(_message.Message):
    __slots__ = ("queue_id", "session_id", "lease_id")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    LEASE_ID_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    session_id: str
    lease_id: str
    def __init__(self, queue_id: _Optional[str] = ..., session_id: _Optional[str] = ..., lease_id: _Optional[str] = ...) -> None: ...

class ReleaseSessionResponse(_message.Message):
    __slots__ = ("success",)
    SUCCESS_FIELD_NUMBER: _ClassVar[int]
    success: bool
    def __init__(self, success: _Optional[bool] = ...) -> None: ...

class ConsumeSessionRequest(_message.Message):
    __slots__ = ("start", "ack", "dead_letter", "nack", "stopping")
    START_FIELD_NUMBER: _ClassVar[int]
    ACK_FIELD_NUMBER: _ClassVar[int]
    DEAD_LETTER_FIELD_NUMBER: _ClassVar[int]
    NACK_FIELD_NUMBER: _ClassVar[int]
    STOPPING_FIELD_NUMBER: _ClassVar[int]
    start: ConsumeSessionStart
    ack: ConsumeSessionAck
    dead_letter: ConsumeSessionDeadLetter
    nack: ConsumeSessionNack
    stopping: ConsumeSessionStopping
    def __init__(self, start: _Optional[_Union[ConsumeSessionStart, _Mapping]] = ..., ack: _Optional[_Union[ConsumeSessionAck, _Mapping]] = ..., dead_letter: _Optional[_Union[ConsumeSessionDeadLetter, _Mapping]] = ..., nack: _Optional[_Union[ConsumeSessionNack, _Mapping]] = ..., stopping: _Optional[_Union[ConsumeSessionStopping, _Mapping]] = ...) -> None: ...

class ConsumeSessionStart(_message.Message):
    __slots__ = ("queue_id", "session_id", "lease_seconds", "prefetch_count", "session_idle_timeout_seconds", "resume_token", "held_lock_ids")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    LEASE_SECONDS_FIELD_NUMBER: _ClassVar[int]
    PREFETCH_COUNT_FIELD_NUMBER: _ClassVar[int]
    SESSION_IDLE_TIMEOUT_SECONDS_FIELD_NUMBER: _ClassVar[int]
    RESUME_TOKEN_FIELD_NUMBER: _ClassVar[int]
    HELD_LOCK_IDS_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    session_id: str
    lease_seconds: int
    prefetch_count: int
    session_idle_timeout_seconds: int
    resume_token: str
    held_lock_ids: _containers.RepeatedScalarFieldContainer[str]
    def __init__(self, queue_id: _Optional[str] = ..., session_id: _Optional[str] = ..., lease_seconds: _Optional[int] = ..., prefetch_count: _Optional[int] = ..., session_idle_timeout_seconds: _Optional[int] = ..., resume_token: _Optional[str] = ..., held_lock_ids: _Optional[_Iterable[str]] = ...) -> None: ...

class ConsumeSessionAck(_message.Message):
    __slots__ = ("lock_id",)
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    def __init__(self, lock_id: _Optional[str] = ...) -> None: ...

class ConsumeSessionDeadLetter(_message.Message):
    __slots__ = ("lock_id",)
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    def __init__(self, lock_id: _Optional[str] = ...) -> None: ...

class ConsumeSessionNack(_message.Message):
    __slots__ = ("lock_id",)
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    def __init__(self, lock_id: _Optional[str] = ...) -> None: ...

class ConsumeSessionStopping(_message.Message):
    __slots__ = ("running_lock_ids",)
    RUNNING_LOCK_IDS_FIELD_NUMBER: _ClassVar[int]
    running_lock_ids: _containers.RepeatedScalarFieldContainer[str]
    def __init__(self, running_lock_ids: _Optional[_Iterable[str]] = ...) -> None: ...

class ConsumeSessionResponse(_message.Message):
    __slots__ = ("session_assigned", "delivered", "error", "session_lost", "session_drained", "draining")
    SESSION_ASSIGNED_FIELD_NUMBER: _ClassVar[int]
    DELIVERED_FIELD_NUMBER: _ClassVar[int]
    ERROR_FIELD_NUMBER: _ClassVar[int]
    SESSION_LOST_FIELD_NUMBER: _ClassVar[int]
    SESSION_DRAINED_FIELD_NUMBER: _ClassVar[int]
    DRAINING_FIELD_NUMBER: _ClassVar[int]
    session_assigned: SessionAssigned
    delivered: SessionDelivered
    error: SessionError
    session_lost: SessionLost
    session_drained: SessionDrained
    draining: ConsumeSessionDraining
    def __init__(self, session_assigned: _Optional[_Union[SessionAssigned, _Mapping]] = ..., delivered: _Optional[_Union[SessionDelivered, _Mapping]] = ..., error: _Optional[_Union[SessionError, _Mapping]] = ..., session_lost: _Optional[_Union[SessionLost, _Mapping]] = ..., session_drained: _Optional[_Union[SessionDrained, _Mapping]] = ..., draining: _Optional[_Union[ConsumeSessionDraining, _Mapping]] = ...) -> None: ...

class ConsumeSessionDraining(_message.Message):
    __slots__ = ()
    def __init__(self) -> None: ...

class SessionAssigned(_message.Message):
    __slots__ = ("session_id", "lease_expires_at", "resume_token")
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    LEASE_EXPIRES_AT_FIELD_NUMBER: _ClassVar[int]
    RESUME_TOKEN_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    lease_expires_at: float
    resume_token: str
    def __init__(self, session_id: _Optional[str] = ..., lease_expires_at: _Optional[float] = ..., resume_token: _Optional[str] = ...) -> None: ...

class SessionDelivered(_message.Message):
    __slots__ = ("lock_id", "payload", "payload_raw", "priority", "lock_expires_at", "expiry_at", "expiry_ttl_seconds", "original_expiry_ttl_seconds", "object_claim_token", "payload_size", "payload_is_text", "content_type", "application_properties")
    class ApplicationPropertiesEntry(_message.Message):
        __slots__ = ("key", "value")
        KEY_FIELD_NUMBER: _ClassVar[int]
        VALUE_FIELD_NUMBER: _ClassVar[int]
        key: str
        value: str
        def __init__(self, key: _Optional[str] = ..., value: _Optional[str] = ...) -> None: ...
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_RAW_FIELD_NUMBER: _ClassVar[int]
    PRIORITY_FIELD_NUMBER: _ClassVar[int]
    LOCK_EXPIRES_AT_FIELD_NUMBER: _ClassVar[int]
    EXPIRY_AT_FIELD_NUMBER: _ClassVar[int]
    EXPIRY_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    ORIGINAL_EXPIRY_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    OBJECT_CLAIM_TOKEN_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_SIZE_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_IS_TEXT_FIELD_NUMBER: _ClassVar[int]
    CONTENT_TYPE_FIELD_NUMBER: _ClassVar[int]
    APPLICATION_PROPERTIES_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    payload: str
    payload_raw: bytes
    priority: int
    lock_expires_at: float
    expiry_at: float
    expiry_ttl_seconds: int
    original_expiry_ttl_seconds: int
    object_claim_token: str
    payload_size: int
    payload_is_text: bool
    content_type: str
    application_properties: _containers.ScalarMap[str, str]
    def __init__(self, lock_id: _Optional[str] = ..., payload: _Optional[str] = ..., payload_raw: _Optional[bytes] = ..., priority: _Optional[int] = ..., lock_expires_at: _Optional[float] = ..., expiry_at: _Optional[float] = ..., expiry_ttl_seconds: _Optional[int] = ..., original_expiry_ttl_seconds: _Optional[int] = ..., object_claim_token: _Optional[str] = ..., payload_size: _Optional[int] = ..., payload_is_text: _Optional[bool] = ..., content_type: _Optional[str] = ..., application_properties: _Optional[_Mapping[str, str]] = ...) -> None: ...

class SessionError(_message.Message):
    __slots__ = ("error_code", "message", "lock_id")
    ERROR_CODE_FIELD_NUMBER: _ClassVar[int]
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    error_code: str
    message: str
    lock_id: str
    def __init__(self, error_code: _Optional[str] = ..., message: _Optional[str] = ..., lock_id: _Optional[str] = ...) -> None: ...

class SessionLost(_message.Message):
    __slots__ = ("message",)
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    message: str
    def __init__(self, message: _Optional[str] = ...) -> None: ...

class SessionDrained(_message.Message):
    __slots__ = ("session_id",)
    SESSION_ID_FIELD_NUMBER: _ClassVar[int]
    session_id: str
    def __init__(self, session_id: _Optional[str] = ...) -> None: ...

class ConsumeRequest(_message.Message):
    __slots__ = ("start", "ack", "nack", "dead_letter", "started", "stopping")
    START_FIELD_NUMBER: _ClassVar[int]
    ACK_FIELD_NUMBER: _ClassVar[int]
    NACK_FIELD_NUMBER: _ClassVar[int]
    DEAD_LETTER_FIELD_NUMBER: _ClassVar[int]
    STARTED_FIELD_NUMBER: _ClassVar[int]
    STOPPING_FIELD_NUMBER: _ClassVar[int]
    start: ConsumeStart
    ack: ConsumeAck
    nack: ConsumeNack
    dead_letter: ConsumeDeadLetter
    started: ConsumeStarted
    stopping: ConsumeStopping
    def __init__(self, start: _Optional[_Union[ConsumeStart, _Mapping]] = ..., ack: _Optional[_Union[ConsumeAck, _Mapping]] = ..., nack: _Optional[_Union[ConsumeNack, _Mapping]] = ..., dead_letter: _Optional[_Union[ConsumeDeadLetter, _Mapping]] = ..., started: _Optional[_Union[ConsumeStarted, _Mapping]] = ..., stopping: _Optional[_Union[ConsumeStopping, _Mapping]] = ...) -> None: ...

class ConsumeStart(_message.Message):
    __slots__ = ("queue_id", "prefetch_count", "lock_ttl_seconds", "allow_competing_consumers", "lock_renewal", "max_renewal_seconds", "held_locks")
    QUEUE_ID_FIELD_NUMBER: _ClassVar[int]
    PREFETCH_COUNT_FIELD_NUMBER: _ClassVar[int]
    LOCK_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    ALLOW_COMPETING_CONSUMERS_FIELD_NUMBER: _ClassVar[int]
    LOCK_RENEWAL_FIELD_NUMBER: _ClassVar[int]
    MAX_RENEWAL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    HELD_LOCKS_FIELD_NUMBER: _ClassVar[int]
    queue_id: str
    prefetch_count: int
    lock_ttl_seconds: int
    allow_competing_consumers: bool
    lock_renewal: ConsumeLockRenewal
    max_renewal_seconds: int
    held_locks: _containers.RepeatedCompositeFieldContainer[ConsumeHeldLock]
    def __init__(self, queue_id: _Optional[str] = ..., prefetch_count: _Optional[int] = ..., lock_ttl_seconds: _Optional[int] = ..., allow_competing_consumers: _Optional[bool] = ..., lock_renewal: _Optional[_Union[ConsumeLockRenewal, str]] = ..., max_renewal_seconds: _Optional[int] = ..., held_locks: _Optional[_Iterable[_Union[ConsumeHeldLock, _Mapping]]] = ...) -> None: ...

class ConsumeHeldLock(_message.Message):
    __slots__ = ("lock_id", "started_seconds_ago")
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    STARTED_SECONDS_AGO_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    started_seconds_ago: int
    def __init__(self, lock_id: _Optional[str] = ..., started_seconds_ago: _Optional[int] = ...) -> None: ...

class ConsumeStarted(_message.Message):
    __slots__ = ("lock_ids",)
    LOCK_IDS_FIELD_NUMBER: _ClassVar[int]
    lock_ids: _containers.RepeatedScalarFieldContainer[str]
    def __init__(self, lock_ids: _Optional[_Iterable[str]] = ...) -> None: ...

class ConsumeStopping(_message.Message):
    __slots__ = ("running_lock_ids",)
    RUNNING_LOCK_IDS_FIELD_NUMBER: _ClassVar[int]
    running_lock_ids: _containers.RepeatedScalarFieldContainer[str]
    def __init__(self, running_lock_ids: _Optional[_Iterable[str]] = ...) -> None: ...

class ConsumeAck(_message.Message):
    __slots__ = ("lock_id",)
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    def __init__(self, lock_id: _Optional[str] = ...) -> None: ...

class ConsumeNack(_message.Message):
    __slots__ = ("lock_id",)
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    def __init__(self, lock_id: _Optional[str] = ...) -> None: ...

class ConsumeDeadLetter(_message.Message):
    __slots__ = ("lock_id",)
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    def __init__(self, lock_id: _Optional[str] = ...) -> None: ...

class ConsumeResponse(_message.Message):
    __slots__ = ("delivered", "settle_failed", "error", "lock_lost", "draining")
    DELIVERED_FIELD_NUMBER: _ClassVar[int]
    SETTLE_FAILED_FIELD_NUMBER: _ClassVar[int]
    ERROR_FIELD_NUMBER: _ClassVar[int]
    LOCK_LOST_FIELD_NUMBER: _ClassVar[int]
    DRAINING_FIELD_NUMBER: _ClassVar[int]
    delivered: ConsumeDelivered
    settle_failed: ConsumeSettleFailed
    error: ConsumeError
    lock_lost: ConsumeLockLost
    draining: ConsumeDraining
    def __init__(self, delivered: _Optional[_Union[ConsumeDelivered, _Mapping]] = ..., settle_failed: _Optional[_Union[ConsumeSettleFailed, _Mapping]] = ..., error: _Optional[_Union[ConsumeError, _Mapping]] = ..., lock_lost: _Optional[_Union[ConsumeLockLost, _Mapping]] = ..., draining: _Optional[_Union[ConsumeDraining, _Mapping]] = ...) -> None: ...

class ConsumeDraining(_message.Message):
    __slots__ = ()
    def __init__(self) -> None: ...

class ConsumeDelivered(_message.Message):
    __slots__ = ("lock_id", "payload", "payload_raw", "priority", "lock_expires_at", "delivery_count", "expiry_at", "expiry_ttl_seconds", "original_expiry_ttl_seconds", "object_claim_token", "payload_size", "payload_is_text", "content_type", "application_properties")
    class ApplicationPropertiesEntry(_message.Message):
        __slots__ = ("key", "value")
        KEY_FIELD_NUMBER: _ClassVar[int]
        VALUE_FIELD_NUMBER: _ClassVar[int]
        key: str
        value: str
        def __init__(self, key: _Optional[str] = ..., value: _Optional[str] = ...) -> None: ...
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_RAW_FIELD_NUMBER: _ClassVar[int]
    PRIORITY_FIELD_NUMBER: _ClassVar[int]
    LOCK_EXPIRES_AT_FIELD_NUMBER: _ClassVar[int]
    DELIVERY_COUNT_FIELD_NUMBER: _ClassVar[int]
    EXPIRY_AT_FIELD_NUMBER: _ClassVar[int]
    EXPIRY_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    ORIGINAL_EXPIRY_TTL_SECONDS_FIELD_NUMBER: _ClassVar[int]
    OBJECT_CLAIM_TOKEN_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_SIZE_FIELD_NUMBER: _ClassVar[int]
    PAYLOAD_IS_TEXT_FIELD_NUMBER: _ClassVar[int]
    CONTENT_TYPE_FIELD_NUMBER: _ClassVar[int]
    APPLICATION_PROPERTIES_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    payload: str
    payload_raw: bytes
    priority: int
    lock_expires_at: float
    delivery_count: int
    expiry_at: float
    expiry_ttl_seconds: int
    original_expiry_ttl_seconds: int
    object_claim_token: str
    payload_size: int
    payload_is_text: bool
    content_type: str
    application_properties: _containers.ScalarMap[str, str]
    def __init__(self, lock_id: _Optional[str] = ..., payload: _Optional[str] = ..., payload_raw: _Optional[bytes] = ..., priority: _Optional[int] = ..., lock_expires_at: _Optional[float] = ..., delivery_count: _Optional[int] = ..., expiry_at: _Optional[float] = ..., expiry_ttl_seconds: _Optional[int] = ..., original_expiry_ttl_seconds: _Optional[int] = ..., object_claim_token: _Optional[str] = ..., payload_size: _Optional[int] = ..., payload_is_text: _Optional[bool] = ..., content_type: _Optional[str] = ..., application_properties: _Optional[_Mapping[str, str]] = ...) -> None: ...

class ConsumeSettleFailed(_message.Message):
    __slots__ = ("lock_id", "error_code", "message")
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    ERROR_CODE_FIELD_NUMBER: _ClassVar[int]
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    error_code: str
    message: str
    def __init__(self, lock_id: _Optional[str] = ..., error_code: _Optional[str] = ..., message: _Optional[str] = ...) -> None: ...

class ConsumeLockLost(_message.Message):
    __slots__ = ("lock_id", "reason")
    LOCK_ID_FIELD_NUMBER: _ClassVar[int]
    REASON_FIELD_NUMBER: _ClassVar[int]
    lock_id: str
    reason: str
    def __init__(self, lock_id: _Optional[str] = ..., reason: _Optional[str] = ...) -> None: ...

class ConsumeError(_message.Message):
    __slots__ = ("error_code", "message")
    ERROR_CODE_FIELD_NUMBER: _ClassVar[int]
    MESSAGE_FIELD_NUMBER: _ClassVar[int]
    error_code: str
    message: str
    def __init__(self, error_code: _Optional[str] = ..., message: _Optional[str] = ...) -> None: ...

class GetObjectRequest(_message.Message):
    __slots__ = ("object_claim_token",)
    OBJECT_CLAIM_TOKEN_FIELD_NUMBER: _ClassVar[int]
    object_claim_token: str
    def __init__(self, object_claim_token: _Optional[str] = ...) -> None: ...

class ObjectChunk(_message.Message):
    __slots__ = ("data", "content_type", "size")
    DATA_FIELD_NUMBER: _ClassVar[int]
    CONTENT_TYPE_FIELD_NUMBER: _ClassVar[int]
    SIZE_FIELD_NUMBER: _ClassVar[int]
    data: bytes
    content_type: str
    size: int
    def __init__(self, data: _Optional[bytes] = ..., content_type: _Optional[str] = ..., size: _Optional[int] = ...) -> None: ...
