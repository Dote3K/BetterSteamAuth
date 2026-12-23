using System.Net;
using BetterSteamAuth.Core.Accounts;
using BetterSteamAuth.Steam;
using SteamKit2;
using SteamKit2.Internal;
using static BetterSteamAuth.Tests.Steam.FakeSteam;

namespace BetterSteamAuth.Tests.Steam;

public class AccountConfirmationsTests
{
    private const string Ok = """{"success":true}""";
    private const string NeedsLogin = """{"success":false,"needauth":true}""";
    private const string OneWaiting = """{"success":true,"conf":[{"type":2,"id":"1","nonce":"1"}]}""";
    private static readonly long Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static readonly MobileConfirmation[] Two = [new() { Id = 1, Nonce = 1, Type = 2 }, new() { Id = 2, Nonce = 2, Type = 3 }];

    private readonly List<string> _calls = [];
    private int _saves;

    [Fact]
    public async Task A_refused_session_is_renewed_once_and_saved()
    {
        using var connection = Steam(list: () => Reply(HttpStatusCode.OK, Count("getlist") == 1 ? NeedsLogin : OneWaiting));

        Assert.Single(await AccountConfirmations.GetAsync(connection, Account(), Save));
        Assert.Equal(["getlist", "QueryTime", "GenerateAccessTokenForApp", "getlist"], _calls);
        Assert.Equal(1, _saves);
    }

    [Fact]
    public async Task Still_refused_after_renewing_means_signed_out()
    {
        using var connection = Steam(list: () => Reply(HttpStatusCode.OK, NeedsLogin));

        await Assert.ThrowsAsync<SessionExpiredException>(() => AccountConfirmations.GetAsync(connection, Account(), Save));
        Assert.Equal(2, Count("getlist"));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Server_trouble_does_not_renew_the_session(HttpStatusCode status)
    {
        using var connection = Steam(list: () => Reply(status, ""));

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => AccountConfirmations.GetAsync(connection, Account(), Save));
        Assert.Equal(["getlist"], _calls);
    }

    [Theory]
    [InlineData(Ok, AnswerResult.Done)]
    [InlineData("""{"success":false}""", AnswerResult.NotTaken)]
    public async Task A_clear_answer_is_final(string reply, AnswerResult expected)
    {
        using var connection = Steam(answer: () => Reply(HttpStatusCode.OK, reply));

        var report = await AnswerAsync(connection);

        Assert.All(report.Results.Values, r => Assert.Equal(expected, r));
        Assert.Equal(["multiajaxop"], _calls);
    }

    [Fact]
    public async Task A_lost_answer_is_settled_by_the_list_and_never_sent_again()
    {
        using var connection = Steam(
            answer: () => throw new HttpRequestException("Reset.", new IOException()),
            list: () => Reply(HttpStatusCode.OK, OneWaiting));

        var report = await AnswerAsync(connection);

        Assert.Equal(AnswerResult.NotTaken, report.Results[1]);
        Assert.Equal(AnswerResult.LostButGone, report.Results[2]);
        Assert.Equal(["multiajaxop", "getlist"], _calls);
    }

    [Fact]
    public async Task A_lost_answer_and_a_lost_list_stay_unknown()
    {
        using var connection = Steam(
            answer: () => throw new TaskCanceledException("Timed out.", new TimeoutException()),
            list: () => Reply(HttpStatusCode.BadGateway, ""));

        Assert.All((await AnswerAsync(connection)).Results.Values, r => Assert.Equal(AnswerResult.Lost, r));
        Assert.Equal(1, Count("multiajaxop"));
    }

    [Fact]
    public async Task What_never_reached_steam_can_be_tried_again()
    {
        using var connection = Steam(answer: () => throw new HttpRequestException(HttpRequestError.ConnectionError));

        Assert.All((await AnswerAsync(connection)).Results.Values, r => Assert.Equal(AnswerResult.NotTaken, r));
        Assert.Equal(["multiajaxop"], _calls);
    }

    [Fact]
    public async Task A_refused_session_is_renewed_before_answering_again()
    {
        using var connection = Steam(answer: () => Reply(HttpStatusCode.OK, Count("multiajaxop") == 1 ? NeedsLogin : Ok));

        var report = await AnswerAsync(connection);

        Assert.False(report.SignedOut);
        Assert.All(report.Results.Values, r => Assert.Equal(AnswerResult.Done, r));
        Assert.Equal(["multiajaxop", "GenerateAccessTokenForApp", "multiajaxop"], _calls);
    }

    [Fact]
    public async Task Without_a_session_nothing_is_sent()
    {
        using var connection = Steam();
        var signedOut = Account();
        signedOut.Session = null;

        var report = await AccountConfirmations.AnswerAsync(connection, signedOut, Save, Two, accept: true);

        Assert.True(report.SignedOut);
        Assert.All(report.Results.Values, r => Assert.Equal(AnswerResult.NotTaken, r));
        Assert.Empty(_calls);
    }

    private Task<AnswerReport> AnswerAsync(AccountConnection connection)
        => AccountConfirmations.AnswerAsync(connection, Account(), Save, Two, accept: true);

    private AccountConnection Steam(Func<HttpResponseMessage>? list = null, Func<HttpResponseMessage>? answer = null) => Connect(request =>
    {
        string call = request.RequestUri!.Segments.Last(s => s.Trim('/') is not "v1").Trim('/');
        _calls.Add(call);
        return call switch
        {
            "QueryTime" => Reply(new CTwoFactor_Time_Response { server_time = (ulong)Now }),
            "GenerateAccessTokenForApp" => Reply(new CAuthentication_AccessToken_GenerateForApp_Response { access_token = Token(Now + 86400) }),
            "getlist" when list is not null => list(),
            "multiajaxop" when answer is not null => answer(),
            _ => throw new InvalidOperationException(call),
        };
    });

    private int Count(string call) => _calls.Count(c => c == call);

    private void Save(MaFile maFile) => _saves++;

    private static MaFile Account() => new()
    {
        IdentitySecret = "V2hhdEFuSWRlbnRpdHlTZWNyZXQ9",
        DeviceId = "android:1",
        Session = Session(Now + 864000, Now + 86400),
    };
}
