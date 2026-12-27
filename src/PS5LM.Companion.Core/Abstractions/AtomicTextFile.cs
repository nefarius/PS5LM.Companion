namespace PS5LM.Companion.Core.Abstractions;

internal static class AtomicTextFile
{
    public static async Task<bool> WriteAsync(
        IPS5FileSystem fileSystem,
        string path,
        string content,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? canPublish = null,
        Action? publishing = null)
    {
        var temporary = $"{path}.companion-{Guid.NewGuid():N}.tmp";
        var moved = false;
        try
        {
            await fileSystem.WriteTextAsync(temporary, content, cancellationToken);
            if (canPublish is not null && !await canPublish(cancellationToken))
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            publishing?.Invoke();
            await fileSystem.MoveAsync(temporary, path, cancellationToken);
            moved = true;
            return true;
        }
        finally
        {
            if (!moved)
            {
                // Upload can leave a partial file; rename can succeed without its reply reaching us.
                // Only this operation owns the temporary name, and cleanup must also work on cancellation.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await fileSystem.DeleteAsync(temporary, cleanup.Token);
                }
                catch (Exception ex) when (ex is ConsoleUnreachableException or OperationCanceledException or IOException)
                {
                    // The app does not read the temporary name.
                }
            }
        }
    }
}
