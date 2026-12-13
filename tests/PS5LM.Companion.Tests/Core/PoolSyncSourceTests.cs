using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Inference;
using PS5LM.Companion.Core.Transfers;

namespace PS5LM.Companion.Tests.Core;

public sealed class PoolSyncSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);

    private static Transfer Done(string repo, string fileName, long size, int ageMinutes) =>
        new(Guid.NewGuid(), "ps5", repo, fileName, null, size, "models", TransferState.Completed, size, size, null, Now.AddMinutes(-ageMinutes), Now.AddMinutes(-ageMinutes));

    private static ModelFile Held(string fileName, long size) => new(fileName, "/models/" + fileName, "/data/PS5LM/models/" + fileName, size, "models", false, true);

    [Fact]
    public void An_exact_file_name_wins_over_a_newer_case_variant_of_another_repository()
    {
        var history = new[] { Done("acme/tiny-GGUF", "tiny-Q4.gguf", 3, ageMinutes: 60), Done("other/TINY-GGUF", "TINY-Q4.gguf", 3, ageMinutes: 1) };

        var source = PoolSyncService.SourceFromTransfers(history, Held("tiny-Q4.gguf", 3));

        Assert.Equal("acme/tiny-GGUF", source!.Repo);
        Assert.Equal("tiny-Q4.gguf", source.FileName);
    }

    [Fact]
    public void A_case_only_match_counts_when_it_names_one_repository_and_file()
    {
        var history = new[] { Done("acme/tiny-GGUF", "TINY-Q4.gguf", 3, ageMinutes: 60), Done("acme/tiny-GGUF", "TINY-Q4.gguf", 3, ageMinutes: 1) };

        var source = PoolSyncService.SourceFromTransfers(history, Held("tiny-Q4.gguf", 3));

        Assert.Equal(("acme/tiny-GGUF", "TINY-Q4.gguf"), (source!.Repo, source.FileName));
    }

    [Fact]
    public void An_ambiguous_case_only_match_or_another_size_gives_no_source()
    {
        var ambiguous = new[] { Done("acme/tiny-GGUF", "TINY-Q4.gguf", 3, ageMinutes: 60), Done("other/tiny-GGUF", "Tiny-Q4.gguf", 3, ageMinutes: 1) };
        var wrongSize = new[] { Done("acme/tiny-GGUF", "tiny-Q4.gguf", 9, ageMinutes: 1) };

        Assert.Null(PoolSyncService.SourceFromTransfers(ambiguous, Held("tiny-Q4.gguf", 3)));
        Assert.Null(PoolSyncService.SourceFromTransfers(wrongSize, Held("tiny-Q4.gguf", 3)));
    }
}