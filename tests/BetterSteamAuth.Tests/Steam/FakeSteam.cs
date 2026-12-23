using System.Net;
using System.Text;
using BetterSteamAuth.Core.Accounts;
using BetterSteamAuth.Steam;
using ProtoBuf;
using SteamKit2;

namespace BetterSteamAuth.Tests.Steam;

/// <summary>Answers requests instead of Steam. All tokens and secrets are made up.</summary>
internal sealed class FakeSteam(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    public static AccountConnection Connect(Func<HttpRequestMessage, HttpResponseMessage> answer, RouteLimits? limits = null)
        => new(76561197960287930, null, _ => new FakeSteam(answer), limits);

    public static HttpResponseMessage Reply(HttpStatusCode status, string body, EResult? result = null)
    {
        var reply = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8) };
        if (result is { } value)
        {
            reply.Headers.Add("x-eresult", ((int)value).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return reply;
    }

    public static HttpResponseMessage Reply<T>(T message)
    {
        using var body = new MemoryStream();
        Serializer.Serialize(body, message);
        var reply = Reply(HttpStatusCode.OK, "", EResult.OK);
        reply.Content = new ByteArrayContent(body.ToArray());
        return reply;
    }

    public static MaFileSession Session(long refreshExpires, long accessExpires)
        => new() { SessionId = "1", RefreshToken = Token(refreshExpires), AccessToken = Token(accessExpires) };

    public static string Token(long expires) => $"e30.{Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"exp":{{expires}}}"""))}.x";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(answer(request));
}
