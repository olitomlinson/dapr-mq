using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

public class ScheduleIdTests
{
    [Fact]
    public void Format_WithoutSession_HasThreeParts()
    {
        var id = new ScheduleId(1794223200, 1, "k3Jq9xZ2LmA", null);

        Assert.Equal("1794223200.1.k3Jq9xZ2LmA", id.ToString());
    }

    [Fact]
    public void Format_WithSession_AppendsBase64UrlSessionId()
    {
        var id = new ScheduleId(1794223200, 1, "k3Jq9xZ2LmA", "order-42");

        Assert.Equal("1794223200.1.k3Jq9xZ2LmA.b3JkZXItNDI", id.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("order-42")]
    [InlineData("a.b-c_d/e")]
    [InlineData("ünï©ødé ✓")]
    public void FormatAndParse_RoundTrip(string? sessionId)
    {
        var id = new ScheduleId(1794223200, 3, "Zp4mH7cLsUa", sessionId);

        Assert.True(ScheduleId.TryParse(id.ToString(), out var parsed));
        Assert.Equal(id, parsed);
    }

    [Fact]
    public void FormatAndParse_RoundTrip_TheLongestSessionId()
    {
        var id = new ScheduleId(1, 0, "Zp4mH7cLsUa", new string('s', ScheduleId.MaxSessionIdLength));

        Assert.True(ScheduleId.TryParse(id.ToString(), out var parsed));
        Assert.Equal(id, parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-id")]
    [InlineData("x.1.abc")]
    [InlineData("1794223200.x.abc")]
    [InlineData("1794223200.-1.abc")]
    [InlineData("1794223200.1.")]
    [InlineData("1794223200.1")]
    [InlineData("1794223200.1.abc.!!!")]
    [InlineData("1794223200.1.abc.")]
    [InlineData("1794223200.1.abc.ICA")]
    [InlineData("1794223200.1.abc.b3JkZXItNDI.extra")]
    public void TryParse_Malformed_ReturnsFalse(string value)
    {
        Assert.False(ScheduleId.TryParse(value, out _));
    }

    [Fact]
    public void TryParse_SessionIdTooLong_ReturnsFalse()
    {
        var id = new ScheduleId(1, 0, "Zp4mH7cLsUa", new string('s', ScheduleId.MaxSessionIdLength + 1));

        Assert.False(ScheduleId.TryParse(id.ToString(), out _));
    }

    [Fact]
    public void DedupKey_LeavesOutTheSession_AndFitsTheIdempotencyKeyLimit()
    {
        var id = new ScheduleId(1794223200, 1, "k3Jq9xZ2LmA", new string('s', ScheduleId.MaxSessionIdLength));

        Assert.Equal("sched:1794223200.1.k3Jq9xZ2LmA", id.DedupKey);
        Assert.True(id.DedupKey.Length <= 128);
    }

    [Fact]
    public void ScheduleActorIds_NameTheTarget()
    {
        Assert.Equal("queue:orders", ScheduleActorIds.ForQueue("orders", null));
        Assert.Equal("queue:orders-session-order-42", ScheduleActorIds.ForQueue("orders", "order-42"));
        Assert.Equal("topic:prices", ScheduleActorIds.ForTopic("prices"));
    }
}
