using Microsoft.Extensions.Logging.Abstractions;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Infrastructure.Ftp;
using PS5LM.Companion.Tests.Support;

namespace PS5LM.Companion.Tests.Infrastructure;

/// <summary>
/// <see cref="FtpFileSystem"/> against a real FTP server. ftpsrv on the console is a different implementation, so
/// these prove the client logic (paths, .part upload and rename, timeouts) but not ftpsrv quirks.
/// </summary>
public sealed class FtpFileSystemTests : IAsyncLifetime
{
    private FtpServerFixture _server = null!;
    private FtpFileSystem _fs = null!;

    public async Task InitializeAsync()
    {
        _server = await FtpServerFixture.StartAsync();
        _fs = new FtpFileSystem(new PS5Options { Host = "127.0.0.1", FtpPort = _server.Port }, NullLogger<FtpFileSystem>.Instance);
    }

    public async Task DisposeAsync()
    {
        _fs.Dispose();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task Reports_existing_and_missing_files_and_folders()
    {
        Directory.CreateDirectory(_server.Local("/data/homebrew/PPSA99575"));
        Directory.CreateDirectory(_server.Local("/data/PS5LM"));
        await File.WriteAllTextAsync(_server.Local("/data/PS5LM/app.log"), "x");

        Assert.True(await _fs.DirectoryExistsAsync("/data/homebrew/PPSA99575", CancellationToken.None));
        Assert.False(await _fs.DirectoryExistsAsync("/data/homebrew/PPSA99581", CancellationToken.None));
        Assert.True(await _fs.FileExistsAsync("/data/PS5LM/app.log", CancellationToken.None));
        Assert.False(await _fs.FileExistsAsync("/data/PS5LM/settings.json", CancellationToken.None));
    }

    [Fact]
    public async Task Lists_files_with_sizes_and_folders_and_an_empty_list_for_a_missing_folder()
    {
        Directory.CreateDirectory(_server.Local("/data/PS5LM/models/sub"));
        await File.WriteAllBytesAsync(_server.Local("/data/PS5LM/models/a.gguf"), new byte[1234]);

        var entries = await _fs.ListAsync("/data/PS5LM/models", CancellationToken.None);
        var missing = await _fs.ListAsync("/data/PS5LM/nothing", CancellationToken.None);

        var file = Assert.Single(entries, e => !e.IsDirectory);
        Assert.Equal("a.gguf", file.Name);
        Assert.Equal(1234, file.Size);
        Assert.Contains(entries, e => e is { IsDirectory: true, Name: "sub" });
        Assert.Empty(missing);
        Assert.Null(await _fs.TryListAsync("/data/PS5LM/nothing", CancellationToken.None));
        var empty = await _fs.TryListAsync("/data/PS5LM/models/sub", CancellationToken.None);
        Assert.NotNull(empty);
        Assert.Empty(empty);
    }

    [Fact]
    public async Task Writes_and_reads_text_and_refuses_files_over_the_limit()
    {
        await _fs.WriteTextAsync("/data/PS5LM/load", "/data/PS5LM/models/a.gguf\n", CancellationToken.None);

        Assert.Equal("/data/PS5LM/models/a.gguf\n", await File.ReadAllTextAsync(_server.Local("/data/PS5LM/load")));
        Assert.Equal("/data/PS5LM/models/a.gguf\n", await _fs.ReadTextAsync("/data/PS5LM/load", 1024, CancellationToken.None));
        Assert.Null(await _fs.ReadTextAsync("/data/PS5LM/load", 5, CancellationToken.None));
        Assert.Null(await _fs.ReadTextAsync("/data/PS5LM/missing", 1024, CancellationToken.None));
    }

    [Fact]
    public async Task Reads_bytes_and_refuses_files_over_the_limit()
    {
        await _fs.WriteTextAsync("/data/PS5LM/blob", "abc", CancellationToken.None);

        Assert.Equal("abc"u8.ToArray(), await _fs.ReadBytesAsync("/data/PS5LM/blob", 1024, CancellationToken.None));
        Assert.Null(await _fs.ReadBytesAsync("/data/PS5LM/blob", 2, CancellationToken.None));
        Assert.Null(await _fs.ReadBytesAsync("/data/PS5LM/missing", 1024, CancellationToken.None));
    }

    /// <summary>Records progress synchronously, so nothing is lost to a posted callback.</summary>
    private sealed class SyncProgress : IProgress<long>
    {
        public List<long> Reports { get; } = [];

        public void Report(long value) => Reports.Add(value);
    }

    [Fact]
    public async Task Uploads_as_a_part_file_reports_progress_and_renames_into_place()
    {
        var content = Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251)).ToArray();
        var progress = new SyncProgress();
        await using var stream = new MemoryStream(content);

        await _fs.UploadAsync(stream, "/data/PS5LM/models/m.gguf.part", progress, CancellationToken.None);
        Assert.NotEmpty(progress.Reports);
        Assert.Equal(content.LongLength, progress.Reports[^1]);
        Assert.True(File.Exists(_server.Local("/data/PS5LM/models/m.gguf.part")));
        Assert.False(File.Exists(_server.Local("/data/PS5LM/models/m.gguf")));

        await _fs.MoveAsync("/data/PS5LM/models/m.gguf.part", "/data/PS5LM/models/m.gguf", CancellationToken.None);

        Assert.Equal(content, await File.ReadAllBytesAsync(_server.Local("/data/PS5LM/models/m.gguf")));
        Assert.False(File.Exists(_server.Local("/data/PS5LM/models/m.gguf.part")));
    }

    [Fact]
    public async Task Delete_removes_a_file_and_ignores_a_missing_one()
    {
        await _fs.WriteTextAsync("/data/PS5LM/unload", "-\n", CancellationToken.None);

        await _fs.DeleteAsync("/data/PS5LM/unload", CancellationToken.None);
        await _fs.DeleteAsync("/data/PS5LM/unload", CancellationToken.None);

        Assert.False(File.Exists(_server.Local("/data/PS5LM/unload")));
    }

    [Fact]
    public async Task A_capped_download_buffer_stops_the_transfer_at_the_limit()
    {
        using var transfer = new CancellationTokenSource();
        using var buffer = new FtpFileSystem.CappedStream(10, transfer);

        await buffer.WriteAsync(new byte[6]);
        Assert.False(buffer.Exceeded);
        await buffer.WriteAsync(new byte[6]);

        Assert.True(buffer.Exceeded);
        Assert.True(transfer.IsCancellationRequested);
        Assert.Equal(6, buffer.Length);
    }

    [Fact]
    public async Task Listing_times_are_utc_and_a_folder_can_be_moved_without_a_parent_path()
    {
        Directory.CreateDirectory(_server.Local("/data/PS5LM/models"));
        await File.WriteAllBytesAsync(_server.Local("/data/PS5LM/models/a.gguf"), new byte[3]);
        File.SetLastWriteTimeUtc(_server.Local("/data/PS5LM/models/a.gguf"), new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        var entry = Assert.Single(await _fs.ListAsync("/data/PS5LM/models", CancellationToken.None));
        Assert.Equal(TimeSpan.Zero, entry.Modified!.Value.Offset);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), entry.Modified.Value.UtcDateTime);

        Directory.CreateDirectory(_server.Local("/oldname"));
        await _fs.MoveDirectoryAsync("oldname", "newname", CancellationToken.None);
        Assert.True(Directory.Exists(_server.Local("/newname")));
    }

    [Fact]
    public async Task Using_a_disposed_file_system_stops_instead_of_crashing()
    {
        var disposed = new FtpFileSystem(new PS5Options { Host = "127.0.0.1", FtpPort = _server.Port }, NullLogger<FtpFileSystem>.Instance);
        disposed.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disposed.DirectoryExistsAsync("/data", CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("rwx")]
    [InlineData("75")]
    [InlineData("7555")]
    [InlineData("778")]
    public async Task An_invalid_chmod_mode_is_refused_without_failing(string mode)
    {
        Assert.False(await _fs.TrySetPermissionsAsync("/data/PS5LM/app.log", mode, CancellationToken.None));
    }

    [Fact]
    public async Task A_chmod_path_with_a_line_break_is_refused_without_failing()
    {
        Assert.False(await _fs.TrySetPermissionsAsync("/data/PS5LM/app.log\nSITE CHMOD 777 /", "755", CancellationToken.None));
    }

    [Fact]
    public async Task Chmod_does_not_throw_when_the_server_cannot_set_the_mode()
    {
        Directory.CreateDirectory(_server.Local("/data/homebrew/PPSA99575"));
        await File.WriteAllTextAsync(_server.Local("/data/homebrew/PPSA99575/eboot.bin"), "ELF");

        var changed = await _fs.TrySetPermissionsAsync("/data/homebrew/PPSA99575/eboot.bin", "755", CancellationToken.None);

        Assert.True(File.Exists(_server.Local("/data/homebrew/PPSA99575/eboot.bin")));
        _ = changed;
    }

    [Fact]
    public async Task A_stopped_server_is_reported_as_an_unreachable_console()
    {
        var dead = new FtpFileSystem(new PS5Options { Host = "127.0.0.1", FtpPort = 1 }, NullLogger<FtpFileSystem>.Instance);

        await Assert.ThrowsAsync<ConsoleUnreachableException>(() => dead.DirectoryExistsAsync("/data", CancellationToken.None));
        dead.Dispose();
    }
}
