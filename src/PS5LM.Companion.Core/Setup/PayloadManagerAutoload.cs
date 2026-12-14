namespace PS5LM.Companion.Core.Setup;

/// <summary>Result of trying to stop a freshly started Payload Manager's boot autoload on an already-running console.</summary>
internal enum StartupAutoloadAbortOutcome
{
    /// <summary><c>AUTOLOAD_ENABLED</c> is off or the list is empty.</summary>
    NotRequired,

    /// <summary>Startup autoload was aborted or already reported <c>aborted</c>.</summary>
    Confirmed,

    /// <summary>The abort was refused, timed out while still active, or the sequence finished without aborting.</summary>
    Unconfirmed,
}

/// <summary>
/// Cancels the startup autoload that a freshly started Payload Manager begins whenever <c>AUTOLOAD_ENABLED=true</c>.
/// Upgrading or restarting Payload Manager on a console that is already booted would otherwise re-launch every
/// autoloaded payload (including a second <c>kstuff</c>). Uses <c>POST /abort</c> so the saved autoload config stays
/// intact for the next real reboot.
/// </summary>
internal static class PayloadManagerAutoload
{
    private static readonly TimeSpan StartupWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FinalizationWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    public static async Task<StartupAutoloadAbortOutcome> AbortStartupAsync(
        IPayloadManagerAdmin manager,
        TimeSpan? waitOverride,
        Action<string>? info,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var window = waitOverride is { } fast
            ? TimeSpan.FromMilliseconds(Math.Max(fast.TotalMilliseconds * 10, 50))
            : StartupWindow;
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        phase.CancelAfter(window);
        var phaseToken = phase.Token;

        AutoloadConfig? config;
        try
        {
            config = await manager.GetAutoloadAsync(phaseToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return StartupAutoloadAbortOutcome.Unconfirmed;
        }

        if (config is { Enabled: false } || (config is not null && string.IsNullOrWhiteSpace(config.List)))
        {
            return StartupAutoloadAbortOutcome.NotRequired;
        }

        // Payload Manager starts its HTTP daemon before repository_ensure_fresh() and pldmgr_autoload_start(), so
        // /autoload_status can still report "disabled" for a couple of seconds after /version first answers.
        var delay = waitOverride is not null ? TimeSpan.FromMilliseconds(1) : PollInterval;
        var abortSent = false;

        while (!phaseToken.IsCancellationRequested)
        {
            AutoloadRun? run;
            try
            {
                run = await manager.GetAutoloadRunAsync(phaseToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return await FinalOutcomeAsync(manager, abortSent, info, cancellationToken, waitOverride);
            }

            if (run is null)
            {
                if (!abortSent)
                {
                    if (!await SendAbortAsync(manager, info, phaseToken, cancellationToken))
                    {
                        return StartupAutoloadAbortOutcome.Unconfirmed;
                    }

                    abortSent = true;
                    continue;
                }

                return StartupAutoloadAbortOutcome.Unconfirmed;
            }

            if (run.InProgress)
            {
                if (!abortSent)
                {
                    info?.Invoke("Cancelling Payload Manager startup autoload");
                    abortSent = true;
                }

                if (!await TryAbortAsync(manager, phaseToken, cancellationToken))
                {
                    return StartupAutoloadAbortOutcome.Unconfirmed;
                }

                if (!await PollDelayAsync(delay, time, phaseToken, cancellationToken))
                {
                    return await FinalOutcomeAsync(manager, abortSent, info, cancellationToken, waitOverride);
                }

                continue;
            }

            if (string.Equals(run.State, "aborted", StringComparison.OrdinalIgnoreCase))
            {
                return AbortedCleanly(run)
                    ? StartupAutoloadAbortOutcome.Confirmed
                    : StartupAutoloadAbortOutcome.Unconfirmed;
            }

            if (IsTerminal(run.State))
            {
                return StartupAutoloadAbortOutcome.Unconfirmed;
            }

            if (config is null && !abortSent)
            {
                if (!await SendAbortAsync(manager, info, phaseToken, cancellationToken))
                {
                    return StartupAutoloadAbortOutcome.Unconfirmed;
                }

                abortSent = true;
                continue;
            }

            try
            {
                await Task.Delay(delay, time, phaseToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return await FinalOutcomeAsync(manager, abortSent, info, cancellationToken, waitOverride);
            }
        }

        return await FinalOutcomeAsync(manager, abortSent, info, cancellationToken, waitOverride);
    }

    private static async Task<bool> PollDelayAsync(TimeSpan delay, TimeProvider time, CancellationToken phaseToken, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, time, phaseToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<StartupAutoloadAbortOutcome> FinalOutcomeAsync(
        IPayloadManagerAdmin manager,
        bool abortSent,
        Action<string>? info,
        CancellationToken cancellationToken,
        TimeSpan? waitOverride)
    {
        var window = waitOverride is { } fast
            ? TimeSpan.FromMilliseconds(Math.Max(fast.TotalMilliseconds * 5, 20))
            : FinalizationWindow;
        using var finalize = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        finalize.CancelAfter(window);
        var token = finalize.Token;

        if (!abortSent)
        {
            try
            {
                if (!await SendAbortAsync(manager, info, token, cancellationToken))
                {
                    return StartupAutoloadAbortOutcome.Unconfirmed;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return StartupAutoloadAbortOutcome.Unconfirmed;
            }

            abortSent = true;
        }

        AutoloadRun? run;
        try
        {
            run = await manager.GetAutoloadRunAsync(token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return StartupAutoloadAbortOutcome.Unconfirmed;
        }

        if (run is { InProgress: true })
        {
            return StartupAutoloadAbortOutcome.Unconfirmed;
        }

        return run is not null && AbortedCleanly(run)
            ? StartupAutoloadAbortOutcome.Confirmed
            : StartupAutoloadAbortOutcome.Unconfirmed;
    }

    private static bool AbortedCleanly(AutoloadRun run) =>
        string.Equals(run.State, "aborted", StringComparison.OrdinalIgnoreCase)
        && run.Done == 0
        && string.IsNullOrWhiteSpace(run.Current);

    private static async Task<bool> SendAbortAsync(
        IPayloadManagerAdmin manager,
        Action<string>? info,
        CancellationToken requestToken,
        CancellationToken callerToken)
    {
        info?.Invoke("Cancelling Payload Manager startup autoload");
        return await TryAbortAsync(manager, requestToken, callerToken);
    }

    private static async Task<bool> TryAbortAsync(IPayloadManagerAdmin manager, CancellationToken requestToken, CancellationToken callerToken)
    {
        try
        {
            return await manager.AbortAutoloadAsync(requestToken);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static bool IsTerminal(string? state) =>
        state is not null
        && (state.Equals("done", StringComparison.OrdinalIgnoreCase)
            || state.Equals("failed", StringComparison.OrdinalIgnoreCase));
}