using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Core.Domain;

namespace PS5LM.Companion.Core.Status;

/// <summary>
/// Serialises the writers of a console's command files (<c>load</c>, <c>unload</c>, <c>quit</c>). The apps poll one
/// shared set of files, so a load, an unload and a quit for the same console must check for a pending command and
/// write their own under one gate. One instance belongs to one console.
/// </summary>
public sealed class ConsoleCommandGate
{
    /// <summary>Held while a command file is checked and written.</summary>
    public SemaphoreSlim Semaphore { get; } = new(1, 1);

    /// <summary>Whether a listing of the state folder contains a command file the app has not taken yet.</summary>
    public static bool HasPending(IReadOnlyList<RemoteEntry>? entries) =>
        entries?.Any(entry => !entry.IsDirectory && entry.Name is VariantProfile.LoadCommandFile or VariantProfile.UnloadCommandFile or VariantProfile.QuitCommandFile) == true;

    /// <summary>Whether any command file is still waiting for the app to take it. One listing covers all three files.</summary>
    public static async Task<bool> IsPendingAsync(IPS5FileSystem fileSystem, StorageRoot root, CancellationToken cancellationToken) =>
        HasPending(await fileSystem.TryListAsync(root.FtpPath, cancellationToken));

    /// <summary>
    /// Publishes a complete command file under its watched name. The caller holds the gate and FTP peer.
    /// Returns false if a command appeared while staging. <paramref name="publishing"/> runs before an
    /// attempted rename, so quit callers can withdraw a request even if the rename reply is lost.
    /// </summary>
    public static Task<bool> WriteAtomicAsync(
        IPS5FileSystem fileSystem, string path, string content, CancellationToken cancellationToken, Action? publishing = null) =>
        AtomicTextFile.WriteAsync(fileSystem, path, content, cancellationToken, async ct =>
        {
            // The console UI and other clients do not take our gate. Check again immediately before publication.
            var entries = await fileSystem.TryListAsync(path[..path.LastIndexOf('/')], ct)
                ?? throw new ConsoleUnreachableException("Could not check for pending commands in the console's state folder.");
            return !HasPending(entries);
        }, publishing);
}
