using DaprMQ.ApiServer.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace DaprMQ.Tests;

public class ApplicationPropertyHeadersTests
{
    [Fact]
    public void Read_TakesOnlyPrefixedHeaders_AndDecodesTheirValues()
    {
        var headers = new HeaderDictionary
        {
            ["app-property-tenant"] = "acme",
            ["App-Property-Greeting"] = "h%C3%A9llo%20%E2%9C%93",
            ["daprmq-priority"] = "1",
            ["traceparent"] = "00-abc-def-01",
        };

        var (props, error) = ApplicationPropertyHeaders.Read(headers);

        Assert.Null(error);
        Assert.Equal(new Dictionary<string, string> { ["tenant"] = "acme", ["Greeting"] = "héllo ✓" }, props);
    }

    [Fact]
    public void Read_NoPrefixedHeaders_IsNull() =>
        Assert.Equal((null, null), ApplicationPropertyHeaders.Read(new HeaderDictionary { ["daprmq-priority"] = "1" }));

    [Fact]
    public void Read_AHeaderGivenMoreThanOnce_IsAnError()
    {
        var headers = new HeaderDictionary { ["app-property-tenant"] = new StringValues(["a", "b"]) };

        Assert.NotNull(ApplicationPropertyHeaders.Read(headers).Error);
    }

    [Theory]
    [InlineData("a, b")]
    [InlineData("not encoded")]
    [InlineData("héllo")]
    public void Read_AValueThatIsNotPercentEncoded_IsAnError(string value) =>
        Assert.NotNull(ApplicationPropertyHeaders.Read(new HeaderDictionary { ["app-property-tenant"] = value }).Error);

    [Fact]
    public void Write_SetsAPercentEncodedHeaderPerProperty()
    {
        var headers = new HeaderDictionary();

        ApplicationPropertyHeaders.Write(headers, new Dictionary<string, string> { ["tenant"] = "acme", ["greeting"] = "héllo ✓" });

        Assert.Equal("acme", headers["app-property-tenant"]);
        Assert.Equal("h%C3%A9llo%20%E2%9C%93", headers["app-property-greeting"]);
    }

    [Fact]
    public void Write_NoProperties_SetsNothing()
    {
        var headers = new HeaderDictionary();
        ApplicationPropertyHeaders.Write(headers, null);
        Assert.Empty(headers);
    }

    [Fact]
    public void MaxHeaderBytes_CoversTheCapEncodedThreeTimesOver() =>
        Assert.True(ApplicationPropertyHeaders.MaxHeaderBytes(new ApplicationPropertiesConfig()) >= 3 * 64 * 1024 + 32 * 1024);
}
