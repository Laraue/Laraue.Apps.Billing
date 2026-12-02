using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Laraue.Apps.Billing.Payments.Paddle;

/// <summary>
/// Verifies the <c>Paddle-Signature</c> header of a webhook: <c>ts=&lt;unix seconds&gt;;h1=&lt;hex&gt;</c>, where
/// <c>h1</c> is the HMAC-SHA256 of <c>"{ts}:{raw body}"</c> keyed with the notification destination's secret. During
/// a secret rotation Paddle sends one <c>h1</c> per secret; any of them matching is enough. See
/// https://developer.paddle.com/webhooks/about/signature-verification/.
/// </summary>
public static class PaddleSignature
{
    public const string HeaderName = "Paddle-Signature";

    public static PaddleSignatureResult Verify(
        string? header,
        string body,
        string secret,
        DateTime utcNow,
        TimeSpan tolerance)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return PaddleSignatureResult.Missing;
        }

        string? timestamp = null;
        var signatures = new List<string>();

        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
            {
                return PaddleSignatureResult.Malformed;
            }

            var name = part[..separator];
            var value = part[(separator + 1)..];

            if (name == "ts")
            {
                timestamp = value;
            }
            else if (name == "h1")
            {
                signatures.Add(value);
            }
        }

        if (timestamp is null
            || signatures.Count == 0
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var unixSeconds))
        {
            return PaddleSignatureResult.Malformed;
        }

        var expected = Compute(timestamp, body, secret);
        var matches = signatures.Any(x => CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(x.ToLowerInvariant()),
            Encoding.ASCII.GetBytes(expected)));

        if (!matches)
        {
            return PaddleSignatureResult.Mismatch;
        }

        // Checked after the signature, so a forged timestamp is reported as a forgery, not as an old event.
        var signedAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime;
        if ((utcNow - signedAt).Duration() > tolerance)
        {
            return PaddleSignatureResult.Expired;
        }

        return PaddleSignatureResult.Valid;
    }

    /// <summary>
    /// The <c>h1</c> value for a timestamp and body, lowercase hex.
    /// </summary>
    public static string Compute(string timestamp, string body, string secret)
    {
        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes($"{timestamp}:{body}"));

        return Convert.ToHexStringLower(hash);
    }
}

public enum PaddleSignatureResult
{
    Valid,

    /// <summary>
    /// No <c>Paddle-Signature</c> header.
    /// </summary>
    Missing,

    /// <summary>
    /// The header has no timestamp or no signature, or they cannot be read.
    /// </summary>
    Malformed,

    /// <summary>
    /// No signature matches the body with our secret.
    /// </summary>
    Mismatch,

    /// <summary>
    /// The signature matches, but it was made longer ago (or further ahead) than the tolerance.
    /// </summary>
    Expired,
}
