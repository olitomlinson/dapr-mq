using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

public class ObjectClaimTokenTests
{
    private static readonly byte[] SigningKey = "test-signing-key-that-is-long-enough-for-hmac-sha256"u8.ToArray();

    [Fact]
    public void CreateAndTryParse_RoundTripsBlobReferenceAndContentType()
    {
        var token = ObjectClaimToken.Create("my-queue/obj-1", "application/pdf", TimeSpan.FromMinutes(5), SigningKey);

        var parsed = ObjectClaimToken.TryParse(token, SigningKey, out var claim);

        Assert.True(parsed);
        Assert.Equal("my-queue/obj-1", claim!.BlobReference);
        Assert.Equal("application/pdf", claim.ContentType);
    }

    /// <summary>A key too short to sign with would fail a dequeue after the item had left the queue.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(31, false)]
    [InlineData(32, true)]
    public void SigningKey_IsAcceptedOnlyWhenItCanSign(int bytes, bool valid)
    {
        var config = new ObjectClaimTokenConfig { SigningKey = new byte[bytes], TokenTtl = TimeSpan.FromMinutes(5) };

        var signing = Record.Exception(() => new ObjectClaimTokenIssuer(config).Issue("q", new BlobRef("q/a", 1, null)));
        var validation = Record.Exception(config.Validate);

        Assert.Equal(valid, signing == null);
        Assert.Equal(valid, validation == null);
        if (!valid)
        {
            Assert.Contains("blobStore.signingKey", validation!.Message);
        }
    }

    [Fact]
    public void IssuedForABlob_CarriesTheQueueIdAndSize()
    {
        var issuer = new ObjectClaimTokenIssuer(new ObjectClaimTokenConfig { SigningKey = SigningKey, TokenTtl = TimeSpan.FromMinutes(5) });

        var token = issuer.Issue("orders", new BlobRef("orders/obj-1", 5_000_000, "application/json"));

        Assert.True(issuer.TryResolve(token, out var claim, out _));
        Assert.Equal("orders/obj-1", claim!.BlobReference);
        Assert.Equal("application/json", claim.ContentType);
        Assert.Equal("orders", claim.QueueId);
        Assert.Equal(5_000_000, claim.Size);
    }

    [Fact]
    public void TryParse_NullContentType_RoundTrips()
    {
        var token = ObjectClaimToken.Create("my-queue/obj-2", null, TimeSpan.FromMinutes(5), SigningKey);

        var parsed = ObjectClaimToken.TryParse(token, SigningKey, out var claim);

        Assert.True(parsed);
        Assert.Equal("my-queue/obj-2", claim!.BlobReference);
        Assert.Null(claim.ContentType);
    }

    [Fact]
    public void TryParse_TamperedToken_ReturnsFalse()
    {
        var token = ObjectClaimToken.Create("my-queue/obj-3", "application/pdf", TimeSpan.FromMinutes(5), SigningKey);
        var tampered = token[..^2] + "xx";

        var parsed = ObjectClaimToken.TryParse(tampered, SigningKey, out var claim);

        Assert.False(parsed);
        Assert.Null(claim);
    }

    [Fact]
    public void TryParse_ExpiredToken_ReturnsFalse()
    {
        var token = ObjectClaimToken.Create("my-queue/obj-4", "application/pdf", TimeSpan.FromSeconds(-1), SigningKey);

        var parsed = ObjectClaimToken.TryParse(token, SigningKey, out var claim);

        Assert.False(parsed);
        Assert.Null(claim);
    }

    [Fact]
    public void TryParse_WrongSigningKey_ReturnsFalse()
    {
        var token = ObjectClaimToken.Create("my-queue/obj-5", "application/pdf", TimeSpan.FromMinutes(5), SigningKey);
        var wrongKey = "a-completely-different-signing-key-value-here"u8.ToArray();

        var parsed = ObjectClaimToken.TryParse(token, wrongKey, out var claim);

        Assert.False(parsed);
        Assert.Null(claim);
    }

    [Fact]
    public void TryParse_MalformedToken_ReturnsFalse()
    {
        var parsed = ObjectClaimToken.TryParse("not-a-jwt", SigningKey, out var claim);

        Assert.False(parsed);
        Assert.Null(claim);
    }
}
