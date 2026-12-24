namespace DaprMQ.Interfaces;

public class ObjectClaimTokenIssuer : IObjectClaimTokenIssuer
{
    private readonly ObjectClaimTokenConfig _config;

    public ObjectClaimTokenIssuer(ObjectClaimTokenConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public string Issue(string queueId, BlobRef blob, string contentType) =>
        ObjectClaimToken.Create(blob.Key, contentType, _config.TokenTtl, _config.SigningKey, queueId, blob.Size);

    public bool TryResolve(string token, out ObjectClaimToken? claim, out bool isExpired) =>
        ObjectClaimToken.TryParse(token, _config.SigningKey, out claim, out isExpired);
}
