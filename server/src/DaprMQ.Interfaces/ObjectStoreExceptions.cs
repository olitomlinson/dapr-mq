namespace DaprMQ.Interfaces;

/// <summary>
/// The object store holds nothing under the requested blob reference (never uploaded, or already reaped).
/// </summary>
public class ObjectNotFoundException(string blobReference, Exception? innerException = null)
    : Exception($"Object '{blobReference}' not found", innerException);

/// <summary>
/// An upload exceeds the maximum object size: DAPRMQ_OBJECT_MAX_BYTES, or the object store's own.
/// </summary>
public class ObjectTooLargeException(string blobReference, Exception? innerException = null)
    : Exception($"Object '{blobReference}' exceeds the maximum object size", innerException);

/// <summary>
/// The object store rejected an upload because it has no space left.
/// </summary>
public class ObjectStoreFullException(string blobReference, Exception? innerException = null)
    : Exception($"Object store is full; cannot store '{blobReference}'", innerException);

/// <summary>The payload can only go to a Binary Store, and this installation doesn't have one.</summary>
public class ObjectStoreNotConfiguredException() : Exception(
    "This DaprMQ installation has no Binary Store, which streamed payloads need. Enqueue the payload as JSON instead, or have the operator " +
    "add a Dapr Binary Store and name it (Helm: blobStore.storeName; otherwise DAPRMQ_BLOB_STORE_NAME).")
{
    public const string ErrorCode = "BINARY_STORE_NOT_CONFIGURED";
}

/// <summary>A streamed payload declared as JSON is not valid JSON.</summary>
public class InvalidPayloadException(string message, Exception? innerException = null)
    : Exception(message, innerException);
