namespace PS5LM.Companion.Core.Setup;

/// <summary>
/// Cancels the startup autoload that a freshly started Payload Manager begins whenever <c>AUTOLOAD_ENABLED=true</c>.
/// Upgrading or restarting Payload Manager on a console that is already booted would otherwise re-launch every
/// autoloaded payload (including a second <c>kstuff</c>). Uses <c>POST /abort</c> so the saved autoload config stays
/// intact for the next real reboot.
/// </summary>
internal static class PayloadManagerAutoload
{
    private static readonly TimeSpan StartupWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    public static async Task<bool> AbortStartupAsync(
        IPayloadManagerAdmin manager,
        TimeSpan? waitOverride,
        Action<string>? info,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var config = await manager.GetAutoloadAsync(cancellationToken);
        if (config is { Enabled: false } || (config is not null && string.IsNullOrWhiteSpace(config.List)))
        {
            return false;
        }

        // Payload Manager starts its HTTP daemon before repository_ensure_fresh() and pldmgr_autoload_start(), so
        // /autoload_status can still report "disabled" for a couple of seconds after /version first answers.
        var window = waitOverride is { } fast
            ? TimeSpan.FromMilliseconds(Math.Max(fast.TotalMilliseconds * 10, 50))
            : StartupWindow;
        var deadline = time.GetUtcNow() + window;
        var delay = waitOverride is not null ? TimeSpan.FromMilliseconds(1) : PollInterval;
        var abortSent = false;

        while (true)
        {
            var run = await manager.GetAutoloadRunAsync(cancellationToken);
            if (run is null)
            {
                if (!abortSent)
                {
                    info?.Invoke("Cancelling Payload Manager startup autoload");
                    return await manager.AbortAutoloadAsync(cancellationToken);
                }

                return true;
            }

            if (run.InProgress)
            {
                if (!abortSent)
                {
                    info?.Invoke("Cancelling Payload Manager startup autoload");
                    abortSent = true;
                }

                if (!await manager.AbortAutoloadAsync(cancellationToken))
                {
                    return false;
                }
            }
            else if (IsTerminal(run.State))
            {
                return abortSent || string.Equals(run.State, "aborted", StringComparison.OrdinalIgnoreCase);
            }
            else if (abortSent)
            {
                return true;
            }
            else if (config is null)
            {
                info?.Invoke("Cancelling Payload Manager startup autoload");
                return await manager.AbortAutoloadAsync(cancellationToken);
            }

            if (time.GetUtcNow() >= deadline)
            {
                if (!abortSent)
                {
                    info?.Invoke("Cancelling Payload Manager startup autoload");
                    return await manager.AbortAutoloadAsync(cancellationToken);
                }

                return true;
            }

            await Task.Delay(delay, time, cancellationToken);
        }
    }

    private static bool IsTerminal(string? state) =>
        state is not null
        && (state.Equals("aborted", StringComparison.OrdinalIgnoreCase)
            || state.Equals("done", StringComparison.OrdinalIgnoreCase)
            || state.Equals("failed", StringComparison.OrdinalIgnoreCase));
}
