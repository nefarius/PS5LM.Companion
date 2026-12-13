using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

using PS5LM.Companion.App.Endpoints;

namespace PS5LM.Companion.Tests.App;

public sealed class ApiResultsTests
{
    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public async Task A_failed_file_write_does_not_leak_the_host_path_to_the_client(Type exceptionType)
    {
        const string secret = @"C:\ProgramData\PS5LM.Companion\pools.json";

        var result = await ApiResults.GuardAsync(() => throw (Exception)Activator.CreateInstance(exceptionType, $"Access to the path '{secret}' is denied.")!);

        var json = Assert.IsType<JsonHttpResult<ApiError>>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, json.StatusCode);
        Assert.DoesNotContain("ProgramData", json.Value!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, json.Value.Message, StringComparison.Ordinal);
    }
}
