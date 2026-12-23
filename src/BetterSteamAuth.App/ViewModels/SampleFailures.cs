#if DEBUG
using BetterSteamAuth.App.Services;
using BetterSteamAuth.Steam;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>
/// Failures to order in sample mode: <c>BSA_SAMPLE_FAILURE</c> is unreachable, limited, trouble, broken, signedout,
/// refused or lost, optionally with <c>:3</c> for only the accounts whose ID ends in 3. Never compiled into release builds.
/// </summary>
internal static class SampleFailures
{
    public static void ThrowIfAsked(ulong steamId, RouteLimits limits)
    {
        switch (For(steamId))
        {
            case "unreachable": throw new HttpRequestException("Sample.");
            case "limited":
                limits.Report(null);
                throw new RateLimitedException();
            case "trouble": throw new SteamUnavailableException("Sample.");
            case "broken": throw new InvalidOperationException("Sample.");
            case "signedout": throw new SessionExpiredException();
        }
    }

    public static AnswerResult Answer(ulong steamId) => For(steamId) switch
    {
        null => AnswerResult.Done,
        "lost" => AnswerResult.Lost,
        _ => AnswerResult.NotTaken,
    };

    private static string? For(ulong steamId)
    {
        string[]? parts = Environment.GetEnvironmentVariable("BSA_SAMPLE_FAILURE")?.Split(':');
        return parts is [{ Length: > 0 } kind, ..]
               && (parts.Length == 1 || steamId.ToString(System.Globalization.CultureInfo.InvariantCulture).EndsWith(parts[1], StringComparison.Ordinal))
            ? kind
            : null;
    }
}
#endif
