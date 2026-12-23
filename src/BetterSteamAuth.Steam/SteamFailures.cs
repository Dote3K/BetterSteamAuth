using System.Net;

namespace BetterSteamAuth.Steam;

/// <summary>What went wrong with a request, which decides what the app does next.</summary>
public enum FailureKind
{
    /// <summary>Nothing answered: no network, a timeout, or a connection that was reset.</summary>
    Unreachable,

    /// <summary>Steam answered, but with a server error or something that can't be read.</summary>
    SteamTrouble,

    /// <summary>Steam asked to slow down (HTTP 429 or its own rate limit result).</summary>
    Limited,

    /// <summary>The session is over: only this may lead to a sign-in.</summary>
    SignedOut,

    /// <summary>Anything else, most likely a bug.</summary>
    Unexpected,
}

/// <summary>Steam answered, but not usefully. A temporary problem, not a reason to sign in again.</summary>
public sealed class SteamUnavailableException : HttpRequestException
{
    public SteamUnavailableException()
    {
    }

    public SteamUnavailableException(string message) : base(message)
    {
    }

    public SteamUnavailableException(string message, Exception? innerException) : base(message, innerException)
    {
    }

    public SteamUnavailableException(string message, Exception? innerException, HttpStatusCode? statusCode)
        : base(message, innerException, statusCode)
    {
    }
}

/// <summary>Steam is limiting requests from this address.</summary>
public sealed class RateLimitedException : HttpRequestException
{
    public RateLimitedException() : this("Steam is limiting requests.")
    {
    }

    public RateLimitedException(string message) : this(message, null)
    {
    }

    public RateLimitedException(string message, Exception? innerException)
        : base(message, innerException, HttpStatusCode.TooManyRequests)
    {
    }
}

public static class SteamFailure
{
    public static FailureKind KindOf(Exception exception) => exception switch
    {
        RateLimitedException => FailureKind.Limited,
        SessionExpiredException => FailureKind.SignedOut,
        SteamUnavailableException => FailureKind.SteamTrouble,
        HttpRequestException { StatusCode: not null } => FailureKind.SteamTrouble,
        HttpRequestException or TaskCanceledException or IOException => FailureKind.Unreachable,
        _ => FailureKind.Unexpected,
    };
}
