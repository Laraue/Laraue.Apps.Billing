using Laraue.Apps.Billing.Payments.Paddle;

namespace Laraue.Apps.Billing.IntegrationTests;

public class PaddleSignatureTests
{
    private const string Secret = "pdl_ntfset_secret";
    private const string Body = """{"event_id":"evt_1","event_type":"transaction.completed"}""";
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(5);
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private static string Timestamp(DateTime at) => new DateTimeOffset(at).ToUnixTimeSeconds().ToString();

    private static string Header(DateTime signedAt, string body = Body, string secret = Secret)
    {
        var ts = Timestamp(signedAt);
        return $"ts={ts};h1={PaddleSignature.Compute(ts, body, secret)}";
    }

    private static PaddleSignatureResult Verify(string? header, string body = Body) =>
        PaddleSignature.Verify(header, body, Secret, Now, Tolerance);

    [Fact]
    public void Verify_ShouldAccept_WhenTheBodyIsSignedWithOurSecretJustNow()
    {
        Assert.Equal(PaddleSignatureResult.Valid, Verify(Header(Now.AddSeconds(-2))));
    }

    [Fact]
    public void Verify_ShouldRefuse_WhenSignedWithAnotherSecret()
    {
        Assert.Equal(PaddleSignatureResult.Mismatch, Verify(Header(Now, secret: "another")));
    }

    [Fact]
    public void Verify_ShouldRefuse_WhenTheBodyWasChanged()
    {
        Assert.Equal(PaddleSignatureResult.Mismatch, Verify(Header(Now), Body.Replace("evt_1", "evt_2")));
    }

    [Theory]
    [InlineData(-6)]
    [InlineData(6)]
    public void Verify_ShouldRefuse_WhenTheTimestampIsOutsideTheTolerance(int secondsFromNow)
    {
        Assert.Equal(PaddleSignatureResult.Expired, Verify(Header(Now.AddSeconds(secondsFromNow))));
    }

    [Fact]
    public void Verify_ShouldAccept_WhenOneOfSeveralSignaturesMatches()
    {
        var ts = Timestamp(Now);
        var header = $"ts={ts};h1={new string('0', 64)};h1={PaddleSignature.Compute(ts, Body, Secret)}";

        Assert.Equal(PaddleSignatureResult.Valid, Verify(header));
    }

    [Fact]
    public void Verify_ShouldAccept_WhenTheSignatureIsUppercase()
    {
        var ts = Timestamp(Now);
        var header = $"ts={ts};h1={PaddleSignature.Compute(ts, Body, Secret).ToUpperInvariant()}";

        Assert.Equal(PaddleSignatureResult.Valid, Verify(header));
    }

    [Theory]
    [InlineData(null, PaddleSignatureResult.Missing)]
    [InlineData("", PaddleSignatureResult.Missing)]
    [InlineData("h1=abc", PaddleSignatureResult.Malformed)]
    [InlineData("ts=1764590400", PaddleSignatureResult.Malformed)]
    [InlineData("ts=yesterday;h1=abc", PaddleSignatureResult.Malformed)]
    [InlineData("garbage", PaddleSignatureResult.Malformed)]
    public void Verify_ShouldRefuse_WhenTheHeaderCannotBeRead(string? header, PaddleSignatureResult expected)
    {
        Assert.Equal(expected, Verify(header));
    }
}
