using Microsoft.AspNetCore.Components;

using MudBlazor;

using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Status;
using PS5LM.Companion.Core.Transfers;

namespace PS5LM.Companion.App.Components;

/// <summary>
/// A page for one console, taken from the <c>ConsoleId</c> route value. It re-renders when that console's status
/// or a transfer changes. Updates are coalesced because transfer progress is reported many times a second.
/// </summary>
public abstract class LiveComponent : ComponentBase, IDisposable
{
    private static readonly TimeSpan Coalesce = TimeSpan.FromMilliseconds(250);

    private int _scheduled;
    private volatile bool _disposed;
    private string? _boundId;
    private CompanionStatusStore? _subscribed;

    [Inject]
    protected IConsoleRegistry Consoles { get; set; } = default!;

    [Inject]
    protected TransferService Transfers { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private ILogger<LiveComponent> Logger { get; set; } = default!;

    /// <summary>The console id from the route, unchanged in case.</summary>
    [Parameter]
    public string? ConsoleId { get; set; }

    /// <summary>The console this page shows, or <see langword="null"/> when the route names none.</summary>
    protected ConsoleRuntime? Target => Consoles.Find(ConsoleId);

    protected CompanionStatus Status => Target?.Store.Current ?? CompanionStatus.Initial;

    protected override void OnInitialized()
    {
        Transfers.Changed += OnChanged;
        Consoles.Changed += OnRegistryChanged;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (string.Equals(_boundId, ConsoleId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _boundId = ConsoleId;
        SubscribeToTarget();
        await OnConsoleChangedAsync();
    }

    /// <summary>Called when the route's console changes, including the first time, so the page can reload.</summary>
    protected virtual Task OnConsoleChangedAsync() => Task.CompletedTask;

    /// <summary>Called on the renderer's thread before a live re-render, e.g. to reload data a change made stale.</summary>
    protected virtual Task OnLiveChangeAsync() => Task.CompletedTask;

    private void OnRegistryChanged(ConsoleChange change)
    {
        if (change.IsRename
            && change.Previous is { } renamedFrom
            && change.Current is { } renamedTo
            && string.Equals(renamedFrom.Id, ConsoleId, StringComparison.OrdinalIgnoreCase))
        {
            var target = PathWithConsoleId(renamedFrom.Id, renamedTo.Id) ?? $"/consoles/{renamedTo.Id}";
            _ = OnRendererAsync(() =>
            {
                Navigation.NavigateTo(target);
                return Task.CompletedTask;
            });

            return;
        }

        if (change.Kind == ConsoleChangeKind.Removed
            && change.Previous is { } removed
            && string.Equals(removed.Id, ConsoleId, StringComparison.OrdinalIgnoreCase))
        {
            _ = OnRendererAsync(() =>
            {
                Snackbar.Add($"{removed.Name} was removed.", Severity.Info);
                Navigation.NavigateTo("/");
                return Task.CompletedTask;
            });

            return;
        }

        if (change.Kind == ConsoleChangeKind.Replaced
            && change.Current is { } current
            && string.Equals(current.Id, ConsoleId, StringComparison.OrdinalIgnoreCase))
        {
            _ = OnRendererAsync(async () =>
            {
                SubscribeToTarget();
                await OnConsoleChangedAsync();
                OnChanged();
            });
        }
    }

    /// <summary>
    /// Runs work on the renderer's thread unless the page is gone by the time it gets its turn. A circuit that ended,
    /// or work that throws, must not surface as an unobserved task exception.
    /// </summary>
    private async Task OnRendererAsync(Func<Task> work)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await InvokeAsync(async () =>
            {
                // The page may have been disposed while this was queued: do not touch subscriptions or navigation then.
                if (!_disposed)
                {
                    await work();
                }
            });
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "A live update of {Page} failed", GetType().Name);
        }
    }

    /// <summary>The current address with the route's console id replaced, including a query or fragment.</summary>
    private string? PathWithConsoleId(string previousId, string newId)
    {
        var relative = Navigation.ToBaseRelativePath(Navigation.Uri);
        var suffix = string.Empty;
        var cut = relative.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            suffix = relative[cut..];
            relative = relative[..cut];
        }

        const string prefix = "consoles/";
        if (!relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = relative[prefix.Length..];
        var slash = rest.IndexOf('/');
        var id = slash < 0 ? rest : rest[..slash];
        if (!string.Equals(id, previousId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var tail = slash < 0 ? string.Empty : rest[slash..];
        return $"/{prefix}{newId}{tail}{suffix}";
    }

    private void SubscribeToTarget()
    {
        if (_subscribed is not null)
        {
            _subscribed.Changed -= OnStatusChanged;
            _subscribed = null;
        }

        // A page that was disposed must not subscribe again: nothing would ever unsubscribe it.
        if (_disposed)
        {
            return;
        }

        _subscribed = Target?.Store;
        if (_subscribed is not null)
        {
            _subscribed.Changed += OnStatusChanged;
        }
    }

    private void OnStatusChanged(CompanionStatus _) => OnChanged();

    private void OnChanged()
    {
        if (Interlocked.Exchange(ref _scheduled, 1) == 1)
        {
            return;
        }

        _ = RefreshLaterAsync();
    }

    private async Task RefreshLaterAsync()
    {
        await Task.Delay(Coalesce);
        Interlocked.Exchange(ref _scheduled, 0);
        if (_disposed)
        {
            return;
        }

        await OnRendererAsync(async () =>
        {
            await OnLiveChangeAsync();
            StateHasChanged();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        if (_subscribed is not null)
        {
            _subscribed.Changed -= OnStatusChanged;
            _subscribed = null;
        }

        Transfers.Changed -= OnChanged;
        Consoles.Changed -= OnRegistryChanged;
        OnDisposed();
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases what a page added. The base subscriptions are already removed.</summary>
    protected virtual void OnDisposed()
    {
    }
}
