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

/// <summary>A streamed payload declared as JSON is not valid JSON.</summary>
public class InvalidPayloadException(string message, Exception? innerException = null)
    : Exception(message, innerException);
