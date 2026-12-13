using Microsoft.Extensions.Logging.Abstractions;

using PS5LM.Companion.Core.Discovery;
using PS5LM.Companion.Infrastructure.Persistence;

namespace PS5LM.Companion.Tests.Infrastructure;

public sealed class JsonConsoleStoreTests
{
    [Fact]
    public void A_round_trip_keeps_the_settings_and_skips_an_invalid_entry()
    {
        var path = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N"), "consoles.json");
        var store = new JsonConsoleStore(path, NullLogger<JsonConsoleStore>.Instance);
        store.Save([new("den", new PS5Options
        {
            Host = "10.0.0.8",
            DisplayName = "Den",
            Description = "Overnight jobs",
            Location = "Rack 2",
            FtpPort = 2122,
        })]);

        var reloaded = new JsonConsoleStore(path, NullLogger<JsonConsoleStore>.Instance).Load();

        var console = Assert.Single(reloaded);
        Assert.Equal("den", console.Id);
        Assert.Equal("Den", console.Options.DisplayName);
        Assert.Equal("Overnight jobs", console.Options.Description);
        Assert.Equal("Rack 2", console.Options.Location);
        Assert.Equal(2122, console.Options.FtpPort);
    }

    [Fact]
    public void An_invalid_entry_is_skipped_and_a_corrupt_file_loads_as_empty()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "consoles.json");
        File.WriteAllText(path, """
            [
              { "id": "den", "options": { "host": "10.0.0.8" } },
              { "id": "nope!", "options": { "host": "10.0.0.9" } },
              { "id": "blank", "options": { "host": "" } }
            ]
            """);
        var store = new JsonConsoleStore(path, NullLogger<JsonConsoleStore>.Instance);

        var loaded = store.Load();
        var console = Assert.Single(loaded);
        File.WriteAllText(path, "{ this is not json");

        Assert.Equal("den", console.Id);
        Assert.Null(console.Options.Description);
        Assert.Null(console.Options.Location);
        Assert.Empty(store.Load());
        Assert.False(File.Exists(path));
        var preserved = Assert.Single(Directory.GetFiles(directory, "consoles.json.*.unreadable"));
        Assert.Contains("{ this is not json", File.ReadAllText(preserved), StringComparison.Ordinal);
    }

    [Fact]
    public void A_malformed_entry_neither_hides_valid_consoles_nor_is_lost_on_save()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "consoles.json");
        File.WriteAllText(path, """[ { "id": "legacy", "options": { "host": 42 } } ]""");
        var store = new JsonConsoleStore(path, NullLogger<JsonConsoleStore>.Instance);

        Assert.Empty(store.Load());
        store.Save([new("den", new PS5Options { Host = "10.0.0.8" })]);
        store.Save([new("den", new PS5Options { Host = "10.0.0.8" }), new("attic", new PS5Options { Host = "10.0.0.9" })]);

        var loaded = store.Load();
        Assert.Equal(["attic", "den"], loaded.Select(c => c.Id).Order().ToArray());
        Assert.Empty(Directory.GetFiles(directory, "*.unreadable"));
        var raw = File.ReadAllText(path);
        Assert.Contains("legacy", raw, StringComparison.Ordinal);
        Assert.Contains("42", raw, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_whose_root_is_not_an_array_is_preserved_instead_of_overwritten()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "consoles.json");
        File.WriteAllText(path, """{ "id": "den", "options": { "host": "10.0.0.8" } }""");
        var store = new JsonConsoleStore(path, NullLogger<JsonConsoleStore>.Instance);

        Assert.Empty(store.Load());
        store.Save([new("attic", new PS5Options { Host = "10.0.0.9" })]);

        var preserved = Assert.Single(Directory.GetFiles(directory, "consoles.json.*.unreadable"));
        Assert.Contains("10.0.0.8", File.ReadAllText(preserved), StringComparison.Ordinal);
        Assert.Equal("attic", Assert.Single(store.Load()).Id);
    }

    [Fact]
    public void A_valid_console_replaces_a_malformed_entry_with_the_same_id()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "consoles.json");
        File.WriteAllText(path, """[ { "id": "legacy", "options": { "host": 42 } }, { "id": "other", "options": { "host": 7 } } ]""");
        var store = new JsonConsoleStore(path, NullLogger<JsonConsoleStore>.Instance);

        store.Save([new("legacy", new PS5Options { Host = "10.0.0.8" })]);

        var raw = File.ReadAllText(path);
        Assert.DoesNotContain("42", raw, StringComparison.Ordinal);
        Assert.Contains("other", raw, StringComparison.Ordinal);
        Assert.Equal("legacy", Assert.Single(store.Load()).Id);
    }

    [Theory]
    [InlineData("Id")]
    [InlineData("ID")]
    [InlineData("id")]
    public void A_malformed_entry_is_matched_by_its_id_in_any_letter_case(string idProperty)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "consoles.json");
        File.WriteAllText(path, "[ { \"" + idProperty + "\": \"legacy\", \"options\": { \"host\": 42 } }, { \"" + idProperty + "\": \"other\", \"options\": { \"host\": 7 } } ]");
        var store = new JsonConsoleStore(path, NullLogger<JsonConsoleStore>.Instance);

        store.Save([new("legacy", new PS5Options { Host = "10.0.0.8" })]);

        var raw = File.ReadAllText(path);
        Assert.DoesNotContain("42", raw, StringComparison.Ordinal);
        Assert.Contains("other", raw, StringComparison.Ordinal);
        Assert.Equal("legacy", Assert.Single(store.Load()).Id);
    }

    [Fact]
    public void An_entry_with_duplicate_property_names_never_makes_save_throw()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "consoles.json");
        File.WriteAllText(path, """
            [
              { "id": "legacy", "id": "legacy", "options": { "host": 42 } },
              { "id": "twin", "Id": "other", "options": { "host": 42 } },
              { "id": "den", "options": { "host": "10.0.0.8" } }
            ]
            """);
        var store = new JsonConsoleStore(path, NullLogger<JsonConsoleStore>.Instance);

        Assert.Equal("den", Assert.Single(store.Load()).Id);
        store.Save([new("legacy", new PS5Options { Host = "10.0.0.9" }), new("den", new PS5Options { Host = "10.0.0.8" })]);

        var raw = File.ReadAllText(path);
        Assert.DoesNotContain("42", raw.Split("twin")[0], StringComparison.Ordinal);
        Assert.Contains("twin", raw, StringComparison.Ordinal);
        Assert.Equal(["den", "legacy"], store.Load().Select(c => c.Id).Order().ToArray());
    }

    [Fact]
    public void A_failed_save_is_logged_and_still_propagates()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "consoles.json");
        Directory.CreateDirectory(path);
        var logger = new ListLogger<JsonConsoleStore>();
        var store = new JsonConsoleStore(path, logger);

        Assert.ThrowsAny<Exception>(() => store.Save([new("den", new PS5Options { Host = "10.0.0.8" })]));

        Assert.Contains(logger.Messages, m => m.Contains(path, StringComparison.Ordinal));
    }

    private sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Fact]
    public void Saving_keeps_an_entry_that_failed_validation_on_load()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "consoles.json");
        File.WriteAllText(path, """
            [
              { "id": "den", "options": { "host": "10.0.0.8" } },
              { "id": "legacy", "options": { "host": "bad host name", "displayName": "Old box" } }
            ]
            """);
        var store = new JsonConsoleStore(path, NullLogger<JsonConsoleStore>.Instance);

        var loaded = store.Load();
        store.Save([.. loaded, new("attic", new PS5Options { Host = "10.0.0.9" })]);

        Assert.Equal(["den", "attic"], new JsonConsoleStore(path, NullLogger<JsonConsoleStore>.Instance).Load().Select(c => c.Id));
        var text = File.ReadAllText(path);
        Assert.Contains("legacy", text, StringComparison.Ordinal);
        Assert.Contains("bad host name", text, StringComparison.Ordinal);
        Assert.Contains("Old box", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_saved_console_replaces_a_rejected_entry_with_the_same_id()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ps5lm-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "consoles.json");
        File.WriteAllText(path, """[ { "id": "legacy", "options": { "host": "bad host name" } } ]""");
        var store = new JsonConsoleStore(path, NullLogger<JsonConsoleStore>.Instance);

        store.Save([new("legacy", new PS5Options { Host = "10.0.0.5" })]);

        var console = Assert.Single(store.Load());
        Assert.Equal("10.0.0.5", console.Options.Host);
        Assert.DoesNotContain("bad host name", File.ReadAllText(path), StringComparison.Ordinal);
    }
}
