using System.Diagnostics;
using BetterSteamAuth.App.ViewModels;
using BetterSteamAuth.Steam;
using BetterSteamAuth.Storage;

namespace BetterSteamAuth.App.Services;

/// <summary>
/// Sends accepts and rejects for every part of the app (rows, batches, the tray flyout, automation), writes them to
/// history, and takes what was answered off the monitor's list.
/// </summary>
public sealed class ConfirmationSender(ShellViewModel shell)
{
    /// <summary>One request for all of <paramref name="confirmations"/>, through the account's own connection.</summary>
    public async Task<AnswerReport> SendAsync(
        ulong steamId, IReadOnlyList<MobileConfirmation> confirmations, bool accept, bool automatic = false)
    {
        ArgumentNullException.ThrowIfNull(confirmations);
        if (shell.Vault is not { IsUnlocked: true } vault)
        {
            return Same(confirmations, AnswerResult.NotTaken);
        }

        AnswerReport report;
        try
        {
#if DEBUG
            if (SampleMode.IsOn)
            {
                await Task.Delay(automatic ? 0 : 500).ConfigureAwait(true);
                report = Same(confirmations, SampleFailures.Answer(steamId));
            }
            else
#endif
            {
                report = await AccountConfirmations.AnswerAsync(
                    shell.ConnectionFor(steamId), vault.Load(steamId), m => SaveIfUnlocked(vault, m), confirmations, accept).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // The row must not hang on "sending", whatever happened. Only the type is logged: messages may quote replies.
            Trace.WriteLine($"Answering confirmations failed for {steamId}: {ex.GetType()}");
            report = Same(confirmations, AnswerResult.Lost);
        }

        if (vault.IsUnlocked)
        {
            foreach (var c in confirmations)
            {
                vault.LogConfirmation(
                    steamId, c.Id, c.Type, c.Headline ?? c.TypeName, accept, automatic, Outcome(report.Results[c.Id]), string.Join('\n', c.Summary));
            }
        }

        shell.Monitor.Forget(steamId, [.. report.Results.Where(r => IsGone(r.Value)).Select(r => r.Key)]);
        return report;
    }

    /// <summary>Whether an answered confirmation is no longer waiting.</summary>
    public static bool IsGone(AnswerResult result) => result is AnswerResult.Done or AnswerResult.LostButGone;

    /// <summary>The app may have been locked while a request was under way.</summary>
    public static void SaveIfUnlocked(Vault vault, Core.Accounts.MaFile maFile)
    {
        ArgumentNullException.ThrowIfNull(vault);
        if (vault.IsUnlocked)
        {
            vault.Save(maFile);
        }
    }

    private static HistoryOutcome Outcome(AnswerResult result) => result switch
    {
        AnswerResult.Done => HistoryOutcome.Done,
        AnswerResult.NotTaken => HistoryOutcome.Failed,
        _ => HistoryOutcome.NoAnswer,
    };

    private static AnswerReport Same(IReadOnlyList<MobileConfirmation> confirmations, AnswerResult result)
        => new(confirmations.ToDictionary(c => c.Id, _ => result));
}
