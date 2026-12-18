using PS5LM.Companion.Core.Domain;

namespace PS5LM.Companion.Core.Abstractions;

/// <summary>Thrown when the console's FTP service cannot be reached or drops the connection.</summary>
public sealed class ConsoleUnreachableException : Exception
{
    public ConsoleUnreachableException()
    {
    }

    public ConsoleUnreachableException(string message)
        : base(message)
    {
    }

    public ConsoleUnreachableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The console's file system as reached over ftpsrv. Implementations translate connection failures into
/// <see cref="ConsoleUnreachableException"/> and never leak the FTP library's types.
/// </summary>
public interface IPS5FileSystem
{
    Task<bool> DirectoryExistsAsync(string path, CancellationToken cancellationToken);

    Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken);

    /// <summary>Lists a directory; an empty list when it does not exist or the listing fails.</summary>
    Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken);

    /// <summary>Lists a directory; <see langword="null"/> when the listing fails or the folder is missing.</summary>
    Task<IReadOnlyList<RemoteEntry>?> TryListAsync(string path, CancellationToken cancellationToken);

    /// <summary>Reads a text file of at most <paramref name="maxBytes"/>; <see langword="null"/> when missing or larger.</summary>
    Task<string?> ReadTextAsync(string path, int maxBytes, CancellationToken cancellationToken);

    /// <summary>Reads a binary file of at most <paramref name="maxBytes"/>; <see langword="null"/> when missing or larger.</summary>
    Task<byte[]?> ReadBytesAsync(string path, int maxBytes, CancellationToken cancellationToken);

    /// <summary>Creates or replaces a small text file.</summary>
    Task WriteTextAsync(string path, string content, CancellationToken cancellationToken);

    /// <summary>Uploads a stream to <paramref name="path"/>, creating the directory, reporting bytes sent.</summary>
    Task UploadAsync(Stream content, string path, IProgress<long>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Downloads a file of any size to <paramref name="destination"/>, reporting bytes received.
    /// A missing file or a refused transfer throws; it does not return an empty stream.
    /// </summary>
    Task DownloadToAsync(string path, Stream destination, IProgress<long>? progress, CancellationToken cancellationToken);

    /// <summary>Renames a file, replacing the target.</summary>
    Task MoveAsync(string from, string to, CancellationToken cancellationToken);

    /// <summary>Renames a directory to a path that does not exist yet, creating the target's parent.</summary>
    Task MoveDirectoryAsync(string from, string to, CancellationToken cancellationToken);

    Task DeleteAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// Best-effort permission change. False when the server refused, the mode is not octal, or the path is unsafe.
    /// A failure must not fail the surrounding install.
    /// </summary>
    Task<bool> TrySetPermissionsAsync(string path, string octalMode, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    /// <summary>
    /// The first control connection selects the peer for subsequent command operations in this async flow.
    /// A connection test can drop the shared DNS answer without moving a command already in progress onto another machine.
    /// </summary>
    ValueTask<IAsyncDisposable> HoldAddressAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<IAsyncDisposable>(AddressHold.None);

    /// <summary>Whether the current command's direct HTTP checks are bound to its selected FTP peer.</summary>
    bool HasDirectPeer => false;

    /// <summary>Whether the command's loaded-model check can be attributed to its FTP peer.</summary>
    bool MatchesPeer(CompanionStatus status) => true;
}

/// <summary>No address is pinned. The real file system replaces this for the duration of a command.</summary>
public sealed class AddressHold : IAsyncDisposable
{
    public static readonly AddressHold None = new();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
