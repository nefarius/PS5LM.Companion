using PS5LM.Companion.Core.Models;

namespace PS5LM.Companion.Core.Status;

/// <summary>
/// Remembers that the companion asked the app to load a model. The app restarts itself and only opens its
/// inference port minutes later, so until then the lifecycle reads "loading" rather than "no model".
/// </summary>
public sealed class LoadTracker(TimeProvider time)
{
    private readonly Lock _gate = new();
    private DateTimeOffset? _requestedAt;
    private string? _model;
    private string? _replacedModel;
    private bool _sawNotServing;

    public string? RequestedModel
    {
        get
        {
            lock (_gate)
            {
                return _model;
            }
        }
    }

    public void MarkRequested(string model) => MarkRequested(model, null);

    /// <summary>
    /// Records a load of <paramref name="model"/>. <paramref name="replacedModel"/> is the model llama-server
    /// was still serving when the request was written, so a poll that still sees that model does not drop the load.
    /// </summary>
    public void MarkRequested(string model, string? replacedModel)
    {
        lock (_gate)
        {
            _requestedAt = time.GetUtcNow();
            _model = model;
            _replacedModel = string.IsNullOrWhiteSpace(replacedModel) ? null : replacedModel;
            _sawNotServing = false;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            ClearUnlocked();
        }
    }

    /// <summary>The requested model while the load is still within <paramref name="grace"/>, otherwise <see langword="null"/>.</summary>
    public string? ActiveModel(TimeSpan grace)
    {
        lock (_gate)
        {
            return _requestedAt is { } at && time.GetUtcNow() - at < grace ? _model : null;
        }
    }

    /// <summary>Whether a load was requested less than <paramref name="grace"/> ago.</summary>
    public bool IsLoading(TimeSpan grace) => ActiveModel(grace) is not null;

    /// <summary>llama-server is closed or still loading, so a later serving probe is the new model coming up.</summary>
    public void ObserveNotServing()
    {
        lock (_gate)
        {
            if (_requestedAt is not null)
            {
                _sawNotServing = true;
            }
        }
    }

    /// <summary>
    /// llama-server is serving. Keep the request while the previous model is still up during a switch;
    /// clear it once the requested model is serving, or once a different model is serving after the restart.
    /// </summary>
    public void ObserveServing(string? loadedModel, bool commandPending)
    {
        lock (_gate)
        {
            if (_requestedAt is null || _model is null)
            {
                return;
            }

            if (Matches(_model, loadedModel))
            {
                ClearUnlocked();
                return;
            }

            // The previous model can still answer after a transient closed probe, including while the
            // load command is waiting. That is not the restart finishing.
            if (_replacedModel is not null && Matches(_replacedModel, loadedModel))
            {
                return;
            }

            if (!_sawNotServing && commandPending)
            {
                return;
            }

            // After the restart, a known different model means the requested load is no longer in flight.
            // A missing model id is not enough to decide, so the grace window still applies.
            if (_sawNotServing && !string.IsNullOrEmpty(loadedModel))
            {
                ClearUnlocked();
            }
        }
    }

    private void ClearUnlocked()
    {
        _requestedAt = null;
        _model = null;
        _replacedModel = null;
        _sawNotServing = false;
    }

    /// <summary>
    /// A full path matches that path. A bare name on either side matches the file name, because llama-server
    /// and the companion do not always report the same form.
    /// </summary>
    private static bool Matches(string requested, string? loaded)
    {
        if (string.IsNullOrEmpty(loaded))
        {
            return false;
        }

        var wanted = requested.Replace('\\', '/');
        var observed = loaded.Replace('\\', '/');
        if (wanted.Equals(observed, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var wantedName = ModelNames.FileNameOf(wanted);
        var observedName = ModelNames.FileNameOf(observed);
        if (wantedName is null || observedName is null)
        {
            return false;
        }

        return (!wanted.Contains('/', StringComparison.Ordinal) || !observed.Contains('/', StringComparison.Ordinal))
            && wantedName.Equals(observedName, StringComparison.OrdinalIgnoreCase);
    }
}
