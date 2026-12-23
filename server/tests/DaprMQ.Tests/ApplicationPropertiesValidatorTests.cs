using DaprMQ.ApiServer.Services;

namespace DaprMQ.Tests;

public class ApplicationPropertiesValidatorTests
{
    private static readonly ApplicationPropertiesConfig Config = new();

    private static string? Validate(Dictionary<string, string>? props) => ApplicationPropertiesValidator.Validate(props, Config);

    [Fact]
    public void NoProperties_AreValid()
    {
        Assert.Null(Validate(null));
        Assert.Null(Validate(new()));
    }

    [Fact]
    public void HeaderTokenKeys_AndAnyValues_AreValid() =>
        Assert.Null(Validate(new() { ["tenant"] = "acme", ["Trace-Parent_1.x!#$%&'*+^`|~"] = "héllo ✓", ["empty"] = "" }));

    [Fact]
    public void AtTheLimits_IsValid()
    {
        var props = Enumerable.Range(0, Config.MaxCount).ToDictionary(i => $"k{i:D2}", _ => "");
        var each = (Config.MaxBytes - props.Keys.Sum(k => k.Length)) / Config.MaxCount;
        foreach (var k in props.Keys.ToList()) props[k] = new string('v', each);

        Assert.Null(Validate(props));
        Assert.Null(Validate(new() { [new string('k', ApplicationPropertiesConfig.MaxKeyLength)] = "v" }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("colon:")]
    [InlineData("quote\"")]
    [InlineData("tab\t")]
    [InlineData("é")]
    public void KeysThatAreNotHeaderTokens_AreInvalid(string key) => Assert.NotNull(Validate(new() { [key] = "v" }));

    [Fact]
    public void TooLongAKey_IsInvalid() =>
        Assert.NotNull(Validate(new() { [new string('k', ApplicationPropertiesConfig.MaxKeyLength + 1)] = "v" }));

    [Fact]
    public void TooMany_IsInvalid() =>
        Assert.NotNull(Validate(Enumerable.Range(0, Config.MaxCount + 1).ToDictionary(i => $"k{i}", _ => "v")));

    [Fact]
    public void TooManyBytes_CountingUtf8_IsInvalid()
    {
        // Each "é" is two bytes in UTF-8: half MaxBytes of them is over the limit once the key is added.
        Assert.NotNull(Validate(new() { ["k"] = new string('é', Config.MaxBytes / 2) }));
    }

    [Fact]
    public void KeysThatDifferOnlyInCase_AreInvalid() =>
        Assert.NotNull(Validate(new() { ["Tenant"] = "a", ["tenant"] = "b" }));
}
