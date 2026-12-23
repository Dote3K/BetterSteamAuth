using System.Globalization;
using System.Text;
using BetterSteamAuth.App.Resources;
using BetterSteamAuth.Steam;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>Words for a waiting sign-in: which device, what kind, and where.</summary>
internal static class SignInText
{
    private const int MaxDeviceLength = 60;
    private static readonly CompositeFormat DeviceOnFormat = CompositeFormat.Parse(Strings.DeviceOnFormat);

    /// <summary>"Chrome on Windows", or the name the device gave itself.</summary>
    public static string Device(SignInRequest request)
    {
        if (SignInApprovals.ReadUserAgent(request.Device) is { } agent)
        {
            string browser = agent.Browser ?? Strings.KindWebBrowser;
            return agent.System is null ? browser : string.Format(CultureInfo.CurrentCulture, DeviceOnFormat, browser, agent.System);
        }

        // The other device chooses this text: keep it on one line, without characters that reorder or hide text.
        string name = string.Concat(request.Device.Where(c => char.GetUnicodeCategory(c) is not (UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))).Trim();
        return name.Length switch
        {
            0 => Kind(request),
            > MaxDeviceLength => name[..MaxDeviceLength] + "…",
            _ => name,
        };
    }

    public static string Kind(SignInRequest request) => request.Platform switch
    {
        SignInPlatform.WebBrowser => Strings.KindWebBrowser,
        SignInPlatform.SteamClient => Strings.KindSteamClient,
        SignInPlatform.MobileApp => Strings.KindMobileApp,
        _ => Strings.Unknown,
    };

    /// <summary>"Hanoi, Vietnam", or null when Steam doesn't say.</summary>
    public static string? Place(SignInRequest request)
    {
        string?[] parts = [request.City ?? request.State, Country(request.Country)];
        string place = string.Join(", ", parts.Where(p => p is not null));
        return place.Length > 0 ? place : null;
    }

    private static string? Country(string? country)
    {
        if (country is not { Length: 2 })
        {
            return country;
        }

        try
        {
            return new RegionInfo(country).EnglishName;
        }
        catch (ArgumentException)
        {
            return country;
        }
    }

    /// <summary>One line for a failed check or answer.</summary>
    public static string Problem(Exception ex) => ex switch
    {
        SignInGoneException => Strings.SignInGone,
        SessionExpiredException => Strings.SignInAgainFirst,
        LoginFailedException => Strings.SignInNotAccepted,
        _ => Strings.SignInUnreachable,
    };
}
