using System.Text;
using CentralServer.ApiServer;

namespace Tests;

/// <summary>The rules for a service token's webhook URL, and the Standard Webhooks signature (<see cref="ServiceWebhooks"/>).</summary>
public class ServiceWebhooksTest
{
    private const string Prefix = "https://hooks.example.com/";

    [Theory]
    // https anywhere, on any port, the LAN included
    [InlineData("https://hooks.example.com/evos?key=1", "https://hooks.example.com/evos?key=1")]
    [InlineData("https://hooks.example.com:8443", "https://hooks.example.com:8443/")]
    [InlineData("https://192.168.1.10/evos", "https://192.168.1.10/evos")]
    [InlineData("https://localtest.me/evos", "https://localtest.me/evos")]
    // http to this machine: localhost or a loopback IP literal, on any port
    [InlineData("http://localhost/evos", "http://localhost/evos")]
    [InlineData("http://LOCALHOST:8080/evos", "http://localhost:8080/evos")]
    [InlineData("http://127.0.0.1:5000/", "http://127.0.0.1:5000/")]
    [InlineData("http://127.1.2.3/evos", "http://127.1.2.3/evos")]
    [InlineData("http://[::1]:9000/evos", "http://[::1]:9000/evos")]
    // Stored as the URL is used
    [InlineData(" HTTPS://Hooks.Example.COM:443/a b ", "https://hooks.example.com/a%20b")]
    public void ValidateUrl_Allowed_IsNormalized(string url, string expected)
    {
        Assert.True(ServiceWebhooks.ValidateUrl(url, out Uri? uri, out string? error), error);

        Assert.Equal(expected, uri.AbsoluteUri);
    }

    [Theory]
    // http anywhere but this machine, a name that resolves to it included
    [InlineData("http://hooks.example.com/evos")]
    [InlineData("http://192.168.1.10/evos")]
    [InlineData("http://10.0.0.1/evos")]
    [InlineData("http://0.0.0.0/evos")]
    [InlineData("http://foo.localhost/evos")]
    [InlineData("http://localtest.me/evos")]
    [InlineData("http://127.0.0.1.nip.io/evos")]
    [InlineData("http://lоcalhost/evos")] // a Cyrillic о
    [InlineData("http://[::ffff:127.0.0.1]/evos")] // IPv4-mapped: refused to keep the rule simple
    // Not an https or http URL
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("/relative/path")]
    [InlineData("hooks.example.com/evos")]
    [InlineData("ftp://hooks.example.com/evos")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    // User info, a fragment
    [InlineData("https://user:password@hooks.example.com/evos")]
    [InlineData("https://user@hooks.example.com/evos")]
    [InlineData("https://hooks.example.com/evos#part")]
    [InlineData("https://hooks.example.com/evos#")]
    public void ValidateUrl_NotAllowed_IsRefused(string url)
    {
        Assert.False(ServiceWebhooks.ValidateUrl(url, out Uri? uri, out string? error));

        Assert.Null(uri);
        Assert.NotEmpty(error);
    }

    [Fact]
    public void ValidateUrl_AtMost2048Characters()
    {
        string longest = Prefix + new string('a', ServiceWebhooks.MaxUrlLength - Prefix.Length);
        // Escaped, each space takes three characters
        string escapedTooLong = Prefix + new string(' ', ServiceWebhooks.MaxUrlLength / 3) + "a";

        Assert.True(ServiceWebhooks.ValidateUrl(longest, out _, out _));
        Assert.False(ServiceWebhooks.ValidateUrl(longest + "a", out _, out _));
        Assert.True(escapedTooLong.Length < ServiceWebhooks.MaxUrlLength);
        Assert.False(ServiceWebhooks.ValidateUrl(escapedTooLong, out _, out _));
    }

    [Fact]
    public void ValidateUrl_UnicodeHost_IsAllowedOverHttpsAndLoggedAsPunycode()
    {
        Assert.True(ServiceWebhooks.ValidateUrl("https://bücher.example/evos", out Uri? uri, out _));
        Assert.Equal("xn--bcher-kva.example", ServiceWebhooks.LogTarget(uri));

        // As it is stored, it reads as the same URL
        Assert.True(ServiceWebhooks.ValidateUrl(uri.AbsoluteUri, out Uri? stored, out _));
        Assert.Equal(uri.AbsoluteUri, stored.AbsoluteUri);
        Assert.Equal("xn--bcher-kva.example", stored.IdnHost);
    }

    [Theory]
    [InlineData("https://hooks.example.com/evos/secret?key=secret", "hooks.example.com")]
    [InlineData("https://hooks.example.com:8443/evos", "hooks.example.com:8443")]
    [InlineData("http://localhost:8080/evos", "localhost:8080")]
    [InlineData("http://127.0.0.1/evos", "127.0.0.1")]
    [InlineData("http://[::1]:9000/evos", "[::1]:9000")]
    public void LogTarget_IsTheHostAndAPortOfItsOwn(string url, string expected)
    {
        Assert.Equal(expected, ServiceWebhooks.LogTarget(new Uri(url)));
    }

    // The spec's text has no example of a symmetric signature with its secret. This one is the reference C# library's
    // own test, copied from it: libraries/csharp/StandardWebhooks.Tests/WebhookTest.cs, verifyWebhookSignWorks, in
    // github.com/standard-webhooks/standard-webhooks.
    [Fact]
    public void Sign_MatchesTheStandardWebhooksLibrary()
    {
        byte[] key = Convert.FromBase64String("MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw");

        string signature = ServiceWebhooks.Sign(
            key, "msg_p5jXN8AQM9LWM0D4loKWxJek", 1614265330, "{\"test\": 2432232314}"u8);

        Assert.Equal("v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=", signature);
        Assert.Equal("whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw", ServiceWebhooks.FormatSecret(key));
    }

    [Fact]
    public void Sign_CoversTheIdTimestampAndBody()
    {
        byte[] key = ServiceWebhooks.DeriveKey("service API key", "salt");
        byte[] body = Encoding.UTF8.GetBytes("{\"type\":\"ping\"}");
        string signature = ServiceWebhooks.Sign(key, "msg_1", 1700000000, body);

        Assert.Equal(signature, ServiceWebhooks.Sign(key, "msg_1", 1700000000, body));
        Assert.NotEqual(signature, ServiceWebhooks.Sign(key, "msg_2", 1700000000, body));
        Assert.NotEqual(signature, ServiceWebhooks.Sign(key, "msg_1", 1700000001, body));
        Assert.NotEqual(signature, ServiceWebhooks.Sign(key, "msg_1", 1700000000, "{\"type\":\"pong\"}"u8));
        Assert.NotEqual(signature, ServiceWebhooks.Sign(ServiceWebhooks.DeriveKey("service API key", "pepper"),
            "msg_1", 1700000000, body));
    }

    [Fact]
    public void DeriveKey_DependsOnTheSaltAndTheServiceApiKey()
    {
        byte[] key = ServiceWebhooks.DeriveKey("service API key", "salt");

        Assert.Equal(32, key.Length);
        Assert.Equal(key, ServiceWebhooks.DeriveKey("service API key", "salt"));
        Assert.NotEqual(key, ServiceWebhooks.DeriveKey("service API key", "pepper"));
        Assert.NotEqual(key, ServiceWebhooks.DeriveKey("another service API key", "salt"));
    }
}
