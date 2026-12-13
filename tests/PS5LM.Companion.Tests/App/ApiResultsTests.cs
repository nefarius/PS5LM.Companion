using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;

using PS5LM.Companion.App.Endpoints;

namespace PS5LM.Companion.Tests.App;

public sealed class ApiResultsTests
{
    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public async Task A_failed_file_write_does_not_leak_the_host_path_to_the_client_but_is_logged(Type exceptionType)
    {
        const string secret = @"C:\ProgramData\PS5LM.Companion\pools.json";
        var logger = new CapturingLogger();
        var http = new DefaultHttpContext();
        http.Request.Method = "PUT";
        http.Request.Path = "/api/consoles/den/app-settings/auto-load";
        var failure = (Exception)Activator.CreateInstance(exceptionType, $"Access to the path '{secret}' is denied.")!;

        var result = await ApiResults.GuardAsync(logger, http, () => throw failure);

        var json = Assert.IsType<JsonHttpResult<ApiError>>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, json.StatusCode);
        Assert.DoesNotContain("ProgramData", json.Value!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, json.Value.Message, StringComparison.Ordinal);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Same(failure, entry.Exception);
        Assert.Contains("PUT", entry.Message, StringComparison.Ordinal);
        Assert.Contains("/api/consoles/den/app-settings/auto-load", entry.Message, StringComparison.Ordinal);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));
    }
}