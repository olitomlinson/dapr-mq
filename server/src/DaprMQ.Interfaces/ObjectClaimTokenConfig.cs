namespace DaprMQ.Interfaces;

/// <summary>
/// Configuration for issuing/validating ObjectClaimTokens.
/// </summary>
public class ObjectClaimTokenConfig
{
    /// <summary>
    /// Operator-controlled HMAC signing key, set once at deploy time (e.g. via
    /// DAPRMQ_OBJECT_CLAIM_SIGNING_KEY). Never accepted from a request.
    /// </summary>
    public required byte[] SigningKey { get; init; }

    /// <summary>
    /// How long an issued token remains valid before expiring.
    /// </summary>
    public required TimeSpan TokenTtl { get; init; }

    /// <summary>HMAC-SHA256 signs with nothing shorter, and would only say so once an item had been dequeued.</summary>
    public const int MinSigningKeyBytes = 32;

    public void Validate()
    {
        if (SigningKey.Length < MinSigningKeyBytes)
        {
            throw new InvalidOperationException(
                $"A Binary Store needs a claim token signing key of at least {MinSigningKeyBytes} bytes, but it is {SigningKey.Length} " +
                "(Helm: blobStore.signingKey; otherwise DAPRMQ_OBJECT_CLAIM_SIGNING_KEY).");
        }
    }
}
