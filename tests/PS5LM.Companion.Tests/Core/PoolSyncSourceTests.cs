using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Inference;
using PS5LM.Companion.Core.Models;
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
    public void An_exact_match_for_a_later_holder_beats_a_case_only_match_for_the_first()
    {
        var history = new[] { Done("other/TINY-GGUF", "TINY-Q4.gguf", 3, ageMinutes: 1), Done("acme/tiny-GGUF", "tiny-Q4.gguf", 4, ageMinutes: 60) };
        var holders = new[] { Held("tiny-Q4.gguf", 3), Held("tiny-Q4.gguf", 4) };

        var source = PoolSyncService.SourceAcrossHolders(history, holders, []);

        Assert.Equal(("acme/tiny-GGUF", "tiny-Q4.gguf"), (source!.Repo, source.FileName));
    }

    [Fact]
    public void A_case_only_console_record_does_not_hide_an_exact_transfer()
    {
        var history = new[] { Done("acme/tiny-GGUF", "tiny-Q4.gguf", 3, ageMinutes: 5) };
        var consoleCaseOnly = new List<ModelSource> { new("other/repo", "TINY-Q4.gguf", null, 3) };

        var source = PoolSyncService.SourceAcrossHolders(history, [Held("tiny-Q4.gguf", 3)], consoleCaseOnly);

        Assert.Equal(("acme/tiny-GGUF", "tiny-Q4.gguf"), (source!.Repo, source.FileName));
    }

    [Fact]
    public void Case_only_matches_across_holders_count_only_when_they_agree()
    {
        var agreeing = new[] { Done("acme/tiny-GGUF", "TINY-Q4.gguf", 3, ageMinutes: 5), Done("acme/tiny-GGUF", "TINY-Q4.gguf", 4, ageMinutes: 9) };
        var conflicting = new[] { Done("acme/tiny-GGUF", "TINY-Q4.gguf", 3, ageMinutes: 5), Done("other/tiny-GGUF", "Tiny-Q4.gguf", 4, ageMinutes: 9) };
        var holders = new[] { Held("tiny-Q4.gguf", 3), Held("tiny-Q4.gguf", 4) };

        Assert.NotNull(PoolSyncService.SourceAcrossHolders(agreeing, holders, []));
        Assert.Null(PoolSyncService.SourceAcrossHolders(conflicting, holders, []));
        Assert.Null(PoolSyncService.SourceAcrossHolders(agreeing, holders, [new("third/repo", "tiny-q4.gguf", null, 3)]));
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