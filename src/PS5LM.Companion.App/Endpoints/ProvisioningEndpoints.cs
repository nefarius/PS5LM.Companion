using FastEndpoints;

using PS5LM.Companion.Core.Setup;

namespace PS5LM.Companion.App.Endpoints;

public sealed record ManifestSummaryItem(string Id, string Name, string Version);

public sealed record ManifestSummary(string PayloadManagerVersion, IReadOnlyList<ManifestSummaryItem> Payloads, IReadOnlyList<ManifestSummaryItem> Apps);

internal static class ProvisioningResults
{
    public static IResult Start(ProvisioningStartResult result, ConsoleProvisioningService service) => result.Status switch
    {
        ProvisioningStartStatus.Started => Results.Json(
            service.Find(result.JobId) is { } job ? job with { Log = [] } : null,
            statusCode: StatusCodes.Status202Accepted),
        ProvisioningStartStatus.NotFound => ApiResults.Error(result.Message ?? "Not found.", StatusCodes.Status404NotFound),
        ProvisioningStartStatus.Conflict => ApiResults.Error(result.Message ?? "A job is already running.", StatusCodes.Status409Conflict),
        _ => ApiResults.Error(result.Message ?? "Invalid request.", StatusCodes.Status400BadRequest),
    };

    public static ManifestSummary Summarize(SetupManifest manifest) => new(
        manifest.PayloadManager.Version,
        manifest.Payloads.Select(payload => new ManifestSummaryItem(payload.Id, payload.Name, payload.Version)).ToList(),
        manifest.Apps.Select(app => new ManifestSummaryItem(app.Id, app.Name, app.Version)).ToList());
}

public sealed class GetProvisioningManifestEndpoint(ConsoleProvisioningService service) : EndpointWithoutRequest<ManifestSummary>
{
    public override void Configure()
    {
        Get("/provisioning/manifest");
        AllowAnonymous();
        Description(b => b.WithTags("Provisioning"));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (service.Manifest is not { } manifest)
        {
            await Send.ResultAsync(ApiResults.Error("The pinned setup manifest is not available.", StatusCodes.Status503ServiceUnavailable));
            return;
        }

        await Send.OkAsync(ProvisioningResults.Summarize(manifest), ct);
    }
}

public sealed class ListProvisioningJobsEndpoint(ConsoleProvisioningService service) : EndpointWithoutRequest<IReadOnlyList<ProvisioningJob>>
{
    public override void Configure()
    {
        Get("/provisioning/jobs");
        AllowAnonymous();
        Description(b => b.WithTags("Provisioning"));
    }

    public override async Task HandleAsync(CancellationToken ct) =>
        await Send.OkAsync(service.All().Select(job => job with { Log = [] }).ToList(), ct);
}

public sealed class GetProvisioningJobEndpoint(ConsoleProvisioningService service) : EndpointWithoutRequest<ProvisioningJob>
{
    public override void Configure()
    {
        Get("/provisioning/jobs/{jobId}");
        AllowAnonymous();
        Description(b => b.WithTags("Provisioning"));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (service.Find(Route<string>("jobId")) is not { } job)
        {
            await Send.ResultAsync(ApiResults.Error("That job does not exist.", StatusCodes.Status404NotFound));
            return;
        }

        await Send.OkAsync(job, ct);
    }
}

public sealed class StartSetupEndpoint(ConsoleProvisioningService service) : Endpoint<ConsoleSetupRequest>
{
    public override void Configure()
    {
        Post("/provisioning/setup");
        AllowAnonymous();
        Description(b => b.WithTags("Provisioning"));
    }

    public override async Task HandleAsync(ConsoleSetupRequest request, CancellationToken ct)
    {
        var result = service.StartSetup(request);
        if (result.Started)
        {
            HttpContext.Response.Headers.Location = $"/api/provisioning/jobs/{result.JobId}";
        }

        await Send.ResultAsync(ProvisioningResults.Start(result, service));
    }
}

public sealed class StartConsoleUpdateEndpoint(ConsoleProvisioningService service) : Endpoint<ConsoleUpdateRequest>
{
    public override void Configure()
    {
        Post("/consoles/{consoleId}/update");
        AllowAnonymous();
        Description(b => b.WithTags("Provisioning"));
    }

    public override async Task HandleAsync(ConsoleUpdateRequest request, CancellationToken ct)
    {
        var result = service.StartUpdate(Route<string>("consoleId") ?? "", request);
        if (result.Started)
        {
            HttpContext.Response.Headers.Location = $"/api/provisioning/jobs/{result.JobId}";
        }

        await Send.ResultAsync(ProvisioningResults.Start(result, service));
    }
}

public sealed class StartFleetUpdateEndpoint(ConsoleProvisioningService service) : Endpoint<FleetUpdateRequest>
{
    public override void Configure()
    {
        Post("/provisioning/update-fleet");
        AllowAnonymous();
        Description(b => b.WithTags("Provisioning"));
    }

    public override async Task HandleAsync(FleetUpdateRequest request, CancellationToken ct)
    {
        var result = service.StartFleetUpdate(request);
        if (result.Started)
        {
            HttpContext.Response.Headers.Location = $"/api/provisioning/jobs/{result.JobId}";
        }

        await Send.ResultAsync(ProvisioningResults.Start(result, service));
    }
}

public sealed class CancelProvisioningJobEndpoint(ConsoleProvisioningService service) : EndpointWithoutRequest
{
    public override void Configure()
    {
        Post("/provisioning/jobs/{jobId}/cancel");
        AllowAnonymous();
        Description(b => b.WithTags("Provisioning"));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var id = Route<string>("jobId") ?? "";
        if (service.Find(id) is null)
        {
            await Send.ResultAsync(ApiResults.Error("That job does not exist.", StatusCodes.Status404NotFound));
            return;
        }

        await Send.ResultAsync(service.Cancel(id)
            ? Results.Accepted()
            : ApiResults.Error("That job already finished.", StatusCodes.Status409Conflict));
    }
}
