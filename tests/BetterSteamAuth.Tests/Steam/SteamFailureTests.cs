using System.Net;
using System.Net.Http.Headers;
using BetterSteamAuth.Steam;
using SteamKit2;
using SteamKit2.Internal;
using static BetterSteamAuth.Tests.Steam.FakeSteam;

namespace BetterSteamAuth.Tests.Steam;

/// <summary>What each kind of bad answer from Steam is taken for. Only a real sign-out may lead to a sign-in.</summary>
public class SteamFailureTests
{
    private const string Secret = "V2hhdEFuSWRlbnRpdHlTZWNyZXQ9";
    private static readonly long Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private readonly RouteLimits _limits = new();

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"success":true,"needauth":true}""", FailureKind.SignedOut)]
    [InlineData(HttpStatusCode.Unauthorized, "", FailureKind.SignedOut)]
    [InlineData(HttpStatusCode.Redirect, "", FailureKind.SignedOut)]
    [InlineData(HttpStatusCode.OK, """{"success":false,"message":"Oops"}""", FailureKind.SteamTrouble)]
    [InlineData(HttpStatusCode.OK, "<html>Sorry!</html>", FailureKind.SteamTrouble)]
    [InlineData(HttpStatusCode.OK, "null", FailureKind.SteamTrouble)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", FailureKind.SteamTrouble)]
    [InlineData(HttpStatusCode.TooManyRequests, "", FailureKind.Limited)]
    public async Task Confirmation_list(HttpStatusCode status, string body, FailureKind expected)
    {
        using var connection = Connect(_ => Reply(status, body));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Confirmations.GetAsync(connection, Secret, "android:1"));

        Assert.Equal(expected, SteamFailure.KindOf(ex));
        Assert.Equal(expected == FailureKind.Limited, _limits.PausedUntil(null) is not null);
    }

    [Fact]
    public async Task An_empty_list_is_not_a_failure()
    {
        using var connection = Connect(_ => Reply(HttpStatusCode.OK, """{"success":true,"conf":null}"""));
        Assert.Empty(await Confirmations.GetAsync(connection, Secret, "android:1"));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, EResult.AccessDenied, FailureKind.SignedOut)]
    [InlineData(HttpStatusCode.OK, EResult.Revoked, FailureKind.SignedOut)]
    [InlineData(HttpStatusCode.Unauthorized, EResult.Invalid, FailureKind.SignedOut)]
    [InlineData(HttpStatusCode.OK, EResult.ServiceUnavailable, FailureKind.SteamTrouble)]
    [InlineData(HttpStatusCode.BadGateway, EResult.Invalid, FailureKind.SteamTrouble)]
    [InlineData(HttpStatusCode.OK, EResult.RateLimitExceeded, FailureKind.Limited)]
    [InlineData(HttpStatusCode.TooManyRequests, EResult.Invalid, FailureKind.Limited)]
    public async Task Renewing_a_session(HttpStatusCode status, EResult result, FailureKind expected)
    {
        using var connection = Connect(_ => Reply(status, "", result));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => WebSession.RenewAsync(connection, Session(Now + 86400, Now + 86400)));

        Assert.Equal(expected, SteamFailure.KindOf(ex));
        Assert.Equal(expected == FailureKind.Limited, _limits.PausedUntil(null) is not null);
    }

    [Fact]
    public async Task No_connection_is_unreachable()
    {
        using var connection = Connect(_ => throw new HttpRequestException("No such host."));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => WebSession.RenewAsync(connection, Session(Now + 86400, Now + 86400)));
        Assert.Equal(FailureKind.Unreachable, SteamFailure.KindOf(ex));
    }

    [Fact]
    public async Task Retry_after_is_respected()
    {
        using var connection = Connect(_ =>
        {
            var reply = Reply(HttpStatusCode.TooManyRequests, "");
            reply.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(20));
            return reply;
        });

        await Assert.ThrowsAsync<RateLimitedException>(() => Confirmations.GetAsync(connection, Secret, "android:1"));
        Assert.True(_limits.PausedUntil(null) > DateTimeOffset.UtcNow + TimeSpan.FromMinutes(19));
    }

    [Fact]
    public async Task Limits_on_pictures_do_not_pause_the_route()
    {
        using var connection = Connect(_ => Reply(HttpStatusCode.TooManyRequests, ""));
        using var http = connection.CreateHttpClient();

        await Assert.ThrowsAsync<RateLimitedException>(() => http.GetAsync(new Uri("https://avatars.steamstatic.com/a.jpg")));
        Assert.Null(_limits.PausedUntil(null));
    }

    [Fact]
    public async Task A_clock_that_is_ahead_does_not_end_a_good_session()
    {
        // Steam says it's a day earlier than this computer does, so the refresh token is still good.
        long steamTime = Now - 86400;
        using var connection = Connect(request => request.RequestUri!.AbsolutePath.Contains("QueryTime", StringComparison.Ordinal)
            ? Reply(new CTwoFactor_Time_Response { server_time = (ulong)steamTime })
            : Reply(new CAuthentication_AccessToken_GenerateForApp_Response { access_token = Token(steamTime + 86400) }));
        var session = Session(steamTime + 3600, steamTime - 60);

        Assert.True(await WebSession.EnsureAsync(connection, session));
        Assert.Equal(Token(steamTime + 86400), session.AccessToken);
    }

    [Fact]
    public async Task An_expired_refresh_token_signs_out()
    {
        using var connection = Connect(_ => Reply(new CTwoFactor_Time_Response { server_time = (ulong)Now }));
        await Assert.ThrowsAsync<SessionExpiredException>(() => WebSession.EnsureAsync(connection, Session(Now - 60, Now - 60)));
    }

    private AccountConnection Connect(Func<HttpRequestMessage, HttpResponseMessage> answer) => FakeSteam.Connect(answer, _limits);
}
