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

    /// <summary>Whether any command file is still waiting for the app to take it.</summary>
    public static async Task<bool> IsPendingAsync(IPS5FileSystem fileSystem, StorageRoot root, CancellationToken cancellationToken) =>
        await fileSystem.FileExistsAsync($"{root.FtpPath}/{VariantProfile.LoadCommandFile}", cancellationToken)
        || await fileSystem.FileExistsAsync($"{root.FtpPath}/{VariantProfile.UnloadCommandFile}", cancellationToken)
        || await fileSystem.FileExistsAsync($"{root.FtpPath}/{VariantProfile.QuitCommandFile}", cancellationToken);
}
