namespace DaprMQ.Interfaces;

/// <summary>
/// Issues and resolves ObjectClaimTokens using a deployment-configured signing key and TTL,
/// so callers (QueueActor, QueueController) don't each need direct access to the signing key.
/// </summary>
public interface IObjectClaimTokenIssuer
{
    /// <summary>A token for an offloaded payload delivered from queueId.</summary>
    string Issue(string queueId, BlobRef blob, string contentType);

    bool TryResolve(string token, out ObjectClaimToken? claim, out bool isExpired);
}
