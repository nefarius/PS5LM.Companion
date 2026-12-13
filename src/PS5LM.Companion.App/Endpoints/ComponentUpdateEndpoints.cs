using FastEndpoints;

using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Domain;
using PS5LM.Companion.Core.Setup;
using PS5LM.Companion.Core.Transfers;

namespace PS5LM.Companion.App.Endpoints;

public sealed class GetComponentUpdatesEndpoint(IConsoleRegistry registry) : EndpointWithoutRequest<ComponentUpdateStatus>
{
    public override void Configure()
    {
        Get("/consoles/{consoleId}/updates");
        AllowAnonymous();
        Description(b => b.WithTags("Status"));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (ConsoleRoutes.Find(registry, Route<string>("consoleId"), out var notFound) is not { } console)
        {
            await Send.ResultAsync(notFound!);
            return;
        }

        await Send.OkAsync(console.Store.Current.Updates ?? ComponentUpdateStatus.Empty, ct);
    }
}

public sealed class CheckComponentUpdatesEndpoint(IConsoleRegistry registry) : EndpointWithoutRequest<ComponentUpdateStatus>
{
    public override void Configure()
    {
        Post("/consoles/{consoleId}/updates/check");
        AllowAnonymous();
        Description(b => b.WithTags("Status"));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (ConsoleRoutes.Find(registry, Route<string>("consoleId"), out var notFound) is not { } console)
        {
            await Send.ResultAsync(notFound!);
            return;
        }

        if (console.Updates is null)
        {
            await Send.ResultAsync(ApiResults.Error("The pinned setup manifest is not available, so components cannot be compared.", StatusCodes.Status503ServiceUnavailable));
            return;
        }

        var status = await console.Updates.CheckAsync(ct);
        if (status.Failure is { Length: > 0 } failure)
        {
            Logger.LogWarning("On-demand pinned version check on console {ConsoleId} failed: {Failure}", console.Id, failure);
        }

        await Send.OkAsync(status, ct);
    }
}

public sealed class ApplyBootSettingsEndpoint(IConsoleRegistry registry, TransferService transfers, PS5LM.Companion.Core.Setup.ConsoleProvisioningService provisioning) : EndpointWithoutRequest<ComponentUpdateStatus>
{
    public override void Configure()
    {
        Post("/consoles/{consoleId}/boot-settings/apply");
        AllowAnonymous();
        Description(b => b.WithTags("Status"));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (ConsoleRoutes.Find(registry, Route<string>("consoleId"), out var notFound) is not { } console)
        {
            await Send.ResultAsync(notFound!);
            return;
        }

        if (console.Updates is null)
        {
            await Send.ResultAsync(ApiResults.Error("The pinned setup manifest is not available, so boot settings cannot be changed.", StatusCodes.Status503ServiceUnavailable));
            return;
        }

        using var reservation = provisioning.TryReserve(console);
        if (reservation is null)
        {
            await Send.ResultAsync(ApiResults.Error("A setup or update is running on this console. Wait for it to finish before changing boot settings.", StatusCodes.Status409Conflict));
            return;
        }

        if (BootSettings.IsBusy(console.Store.Current, transfers.HasActive(console.Id)))
        {
            await Send.ResultAsync(ApiResults.Error(BootSettings.BusyMessage, StatusCodes.Status409Conflict));
            return;
        }

        var status = await console.Updates.ApplySettingsAsync(ct);
        if (status.Failure is { Length: > 0 } failure)
        {
            Logger.LogWarning("Applying boot settings on console {ConsoleId} failed: {Failure}", console.Id, failure);
        }

        await Send.OkAsync(status, ct);
    }
}
