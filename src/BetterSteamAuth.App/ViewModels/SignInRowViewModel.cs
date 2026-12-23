using BetterSteamAuth.App.Resources;
using BetterSteamAuth.App.Services;
using BetterSteamAuth.Steam;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>A waiting sign-in above an account's confirmations: review it on its own page, or deny it at once.</summary>
public sealed partial class SignInRowViewModel(SignInRequest request, Action<SignInRequest> review, Func<SignInRequest, Task> deny) : ObservableObject
{
    public SignInRequest Request { get; } = request;

    /// <summary>"Chrome on Windows · Hanoi, Vietnam".</summary>
    public string Line { get; } = SignInText.Place(request) is { } place ? SignInText.Device(request) + " · " + place : SignInText.Device(request);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsSending { get; private set; }

    public bool IsIdle => !IsSending;

    [ObservableProperty]
    public partial string? Error { get; private set; }

    [RelayCommand]
    private void Review() => review(Request);

    [RelayCommand]
    private async Task DenyAsync()
    {
        IsSending = true;
        Error = null;
        try
        {
            await deny(Request).ConfigureAwait(true);
        }
        catch (Exception ex) when (SignInRequests.IsExpected(ex))
        {
            Error = SignInText.Problem(ex);
        }
        finally
        {
            IsSending = false;
        }
    }
}
