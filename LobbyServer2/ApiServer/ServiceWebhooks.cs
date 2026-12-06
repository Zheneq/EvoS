#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace CentralServer.ApiServer;

/// <summary>
/// The rules for a service token's webhook URL, and the signature of its webhooks, as Standard Webhooks
/// (standardwebhooks.com) has it: <c>webhook-signature: v1,&lt;base64 HMAC-SHA256(key, "{id}.{timestamp}.{body}")&gt;</c>
/// with a secret shown as <c>whsec_&lt;base64 key&gt;</c>. A token's key is derived from <c>ServiceApiKey</c> and a salt
/// the token keeps, so the database alone is not enough to forge a token's webhooks.
/// </summary>
public static class ServiceWebhooks
{
    public const int MaxUrlLength = 2048;
    public const string SecretPrefix = "whsec_";
    public const string SignatureVersion = "v1";

    /// <summary>
    /// Whether <paramref name="url"/> may be a token's webhook URL: absolute, without user info or a fragment, at most
    /// <see cref="MaxUrlLength"/> characters, and <c>https</c>, or <c>http</c> to this machine: to <c>localhost</c> or a
    /// loopback IP literal. Not to a name that resolves to a loopback address: what a name resolves to may change
    /// between this check and a delivery. The rules are checked on the parsed URL, which is what is sent to.
    /// </summary>
    /// <param name="uri">The URL parsed: its <see cref="Uri.AbsoluteUri"/> is what is stored and shown</param>
    /// <param name="error">Why it may not, for the admin who set it</param>
    public static bool ValidateUrl(
        string url,
        [NotNullWhen(true)] out Uri? uri,
        [NotNullWhen(false)] out string? error)
    {
        uri = null;
        url = url.Trim();
        if (url.Length > MaxUrlLength)
        {
            error = $"The webhook URL is longer than {MaxUrlLength} characters";
            return false;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed)
            || parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp
            || parsed.IdnHost.Length == 0)
        {
            error = "The webhook URL must be an absolute https or http URL";
            return false;
        }
        if (parsed.UserInfo.Length > 0)
        {
            error = "The webhook URL must not have a user name or password";
            return false;
        }
        if (parsed.Fragment.Length > 0 || url.Contains('#'))
        {
            error = "The webhook URL must not have a fragment";
            return false;
        }
        if (parsed.Scheme == Uri.UriSchemeHttp && !IsLoopback(parsed))
        {
            error = "The webhook URL must be https, unless it is to localhost or a loopback IP address";
            return false;
        }

        // Escaping may make it longer
        if (parsed.AbsoluteUri.Length > MaxUrlLength)
        {
            error = $"The webhook URL is longer than {MaxUrlLength} characters";
            return false;
        }
        uri = parsed;
        error = null;
        return true;
    }

    // localhost, 127.0.0.0/8 or ::1 as written, not a name that resolves to one, nor an IPv4-mapped IPv6 address
    private static bool IsLoopback(Uri uri)
    {
        return uri.HostNameType switch
        {
            UriHostNameType.Dns => uri.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase),
            UriHostNameType.IPv4 => IPAddress.TryParse(uri.IdnHost, out IPAddress? v4)
                                    && v4.AddressFamily == AddressFamily.InterNetwork
                                    && v4.GetAddressBytes()[0] == 127,
            UriHostNameType.IPv6 => IPAddress.TryParse(uri.IdnHost, out IPAddress? v6)
                                    && v6.Equals(IPAddress.IPv6Loopback),
            _ => false,
        };
    }

    /// <summary>
    /// The key a token's webhooks are signed with: HMAC-SHA256 keyed with <c>ServiceApiKey</c>, of the token's salt.
    /// 32 bytes, as Standard Webhooks asks for 24 to 64.
    /// </summary>
    public static byte[] DeriveKey(string serviceApiKey, string salt)
    {
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(serviceApiKey), Encoding.UTF8.GetBytes("webhook:" + salt));
    }

    /// <summary>The key as the receiver is given it: <c>whsec_</c> and the key in base64.</summary>
    public static string FormatSecret(byte[] key) => SecretPrefix + Convert.ToBase64String(key);

    /// <summary>
    /// The <c>webhook-signature</c> header of an attempt: <c>v1,</c> and the base64 HMAC-SHA256, keyed with
    /// <paramref name="key"/>, of <c>"{id}.{timestamp}.{body}"</c>.
    /// </summary>
    /// <param name="timestamp">The attempt's <c>webhook-timestamp</c>, in Unix seconds</param>
    /// <param name="body">The bytes sent, exactly</param>
    public static string Sign(byte[] key, string id, long timestamp, ReadOnlySpan<byte> body)
    {
        byte[] prefix = Encoding.UTF8.GetBytes($"{id}.{timestamp}.");
        byte[] content = new byte[prefix.Length + body.Length];
        prefix.CopyTo(content, 0);
        body.CopyTo(content.AsSpan(prefix.Length));
        return $"{SignatureVersion},{Convert.ToBase64String(HMACSHA256.HashData(key, content))}";
    }

    /// <summary>
    /// What a log, or the service API, may say about where a webhook goes: the host, as punycode, so that a look-alike
    /// Unicode name shows for what it is, and the port unless it is the scheme's own. Never the path or query, which may
    /// carry a secret.
    /// </summary>
    public static string LogTarget(Uri uri)
    {
        string host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost}]" : uri.IdnHost;
        return uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
    }
}
