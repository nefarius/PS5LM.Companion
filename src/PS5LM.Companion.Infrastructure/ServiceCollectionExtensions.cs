using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using PS5LM.Companion.Core.Abstractions;
using PS5LM.Companion.Core.Consoles;
using PS5LM.Companion.Core.Inference;
using PS5LM.Companion.Core.Models;
using PS5LM.Companion.Core.Models.Planning;
using PS5LM.Companion.Infrastructure.Setup;

using ConsoleProvisioningService = PS5LM.Companion.Core.Setup.ConsoleProvisioningService;
using IArtifactStore = PS5LM.Companion.Core.Setup.IArtifactStore;
using ISetupSessionFactory = PS5LM.Companion.Core.Setup.ISetupSessionFactory;
using ProvisioningLogLevel = PS5LM.Companion.Core.Setup.ProvisioningLogLevel;
using PS5LM.Companion.Core.Transfers;
using PS5LM.Companion.Infrastructure.Hub;
using PS5LM.Companion.Infrastructure.Persistence;

using Polly;
using Polly.Telemetry;

using Refit;

namespace PS5LM.Companion.Infrastructure;

public static class ServiceCollectionExtensions
{
    private sealed class QuietTelemetryApplied;

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Registers the configured consoles and the clients each one needs.</summary>
    public static IServiceCollection AddPS5Connectivity(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<ConsolesOptions>()
            .Bind(configuration.GetSection(ConsolesOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<ConsolesOptions>, ConsolesOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp =>
        {
            var seconds = sp.GetRequiredService<IOptions<ConsolesOptions>>().Value.DnsCacheSeconds;
            return new ConsoleDnsCache(sp.GetRequiredService<TimeProvider>(), TimeSpan.FromSeconds(seconds));
        });
        QuietTimeoutTelemetry(services);

        // One pipeline per probe kind; ConsoleConnectorFactory sets the base address for each console.
        // The handlers live for the process and reuse connections. DNS goes through the shared cache.
        services
            .AddHttpClient(ConsoleConnectorFactory.LlamaClient)
            .ConfigurePrimaryHttpMessageHandler(ConsoleHandler)
            .AddResilienceHandler("llama-probe", builder => builder.AddTimeout(ProbeTimeout));
        services
            .AddHttpClient(ConsoleConnectorFactory.ExporterClient)
            .ConfigurePrimaryHttpMessageHandler(ConsoleHandler)
            .AddResilienceHandler("exporter-probe", builder => builder.AddTimeout(ProbeTimeout));
        services
            .AddHttpClient(ConsoleConnectorFactory.PayloadManagerClient)
            .ConfigurePrimaryHttpMessageHandler(ConsoleHandler)
            .AddResilienceHandler("payload-manager", builder => builder.AddTimeout(ProbeTimeout));

        services
            .AddHttpClient(ConsoleConnectorFactory.VoidShellHttpClient)
            .ConfigurePrimaryHttpMessageHandler(ConsoleHandler)
            .AddResilienceHandler("voidshell", builder => builder.AddTimeout(ProbeTimeout));

        // Connection tests must not reuse a keep-alive socket from the status poll after DNS changes.
        services
            .AddHttpClient(ConsoleConnectorFactory.LlamaClient + ConsoleConnectorFactory.FreshSuffix)
            .ConfigurePrimaryHttpMessageHandler(UnpooledConsoleHandler)
            .AddResilienceHandler("llama-probe-check", builder => builder.AddTimeout(ProbeTimeout));
        services
            .AddHttpClient(ConsoleConnectorFactory.ExporterClient + ConsoleConnectorFactory.FreshSuffix)
            .ConfigurePrimaryHttpMessageHandler(UnpooledConsoleHandler)
            .AddResilienceHandler("exporter-probe-check", builder => builder.AddTimeout(ProbeTimeout));
        services
            .AddHttpClient(ConsoleConnectorFactory.PayloadManagerClient + ConsoleConnectorFactory.FreshSuffix)
            .ConfigurePrimaryHttpMessageHandler(UnpooledConsoleHandler)
            .AddResilienceHandler("payload-manager-check", builder => builder.AddTimeout(ProbeTimeout));
        services
            .AddHttpClient(ConsoleConnectorFactory.VoidShellHttpClient + ConsoleConnectorFactory.FreshSuffix)
            .ConfigurePrimaryHttpMessageHandler(UnpooledConsoleHandler)
            .AddResilienceHandler("voidshell-check", builder => builder.AddTimeout(ProbeTimeout));
        // Pinned payload and app downloads: first hash check fills setup-cache, then Recovery reuses it.
        services.AddHttpClient(ConsoleConnectorFactory.ArtifactClient, client => client.Timeout = TimeSpan.FromMinutes(30));

        // Web-started setup and update runs: no resilience pipeline, so Payload Manager uploads can take as long as the CLI allows.
        services.AddHttpClient(SetupSessionFactory.PayloadManagerClient, client =>
        {
            client.Timeout = TimeSpan.FromMinutes(10);
            client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(ConsoleHandler);
        services.AddHttpClient(SetupSessionFactory.ProbeClient, client => client.Timeout = TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(ConsoleHandler);
        services.AddSingleton<IArtifactStore>(sp =>
        {
            var dataDirectory = sp.GetRequiredService<IConfiguration>()["Companion:DataDirectory"] ?? "data";
            return new HttpArtifactStore(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(ConsoleConnectorFactory.ArtifactClient),
                Path.Combine(dataDirectory, "setup-cache"),
                sp.GetRequiredService<ILogger<HttpArtifactStore>>());
        });
        services.AddSingleton<ISetupSessionFactory, SetupSessionFactory>();
        services.AddSingleton(sp =>
        {
            var logger = sp.GetRequiredService<ILogger<ConsoleProvisioningService>>();
            return new ConsoleProvisioningService(
                sp.GetRequiredService<IConsoleRegistry>(),
                sp.GetRequiredService<ISetupSessionFactory>(),
                sp.GetRequiredService<TransferService>(),
                sp.GetRequiredService<TimeProvider>(),
                log: (level, message, exception) =>
                {
                    switch (level)
                    {
                        case ProvisioningLogLevel.Error:
                            logger.LogError(exception, "{Message}", message);
                            break;
                        case ProvisioningLogLevel.Warning:
                            logger.LogWarning(exception, "{Message}", message);
                            break;
                        default:
                            logger.LogInformation(exception, "{Message}", message);
                            break;
                    }
                });
        });
        services.AddSingleton<IConsoleConnectorFactory, ConsoleConnectorFactory>();
        services.AddSingleton<IConsoleProbe, ConsoleConnectionProbe>();
        services.AddSingleton<IHostNameResolver, DnsHostNameResolver>();
        services.AddSingleton<IConsoleDiscovery, LanConsoleScanner>();
        services.AddSingleton<IConsoleStore>(sp =>
        {
            var dataDirectory = sp.GetRequiredService<IConfiguration>()["Companion:DataDirectory"] ?? "data";
            return new JsonConsoleStore(Path.Combine(dataDirectory, "consoles.json"), sp.GetRequiredService<ILogger<JsonConsoleStore>>());
        });
        services.AddSingleton<IConsoleRegistry>(sp => new ConsoleRegistry(
            sp.GetRequiredService<IOptions<ConsolesOptions>>().Value,
            sp.GetRequiredService<IConsoleConnectorFactory>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IConsoleStore>(),
            message => sp.GetRequiredService<ILogger<ConsoleRegistry>>().LogWarning("{Message}", message)));
        return services;
    }

    private static HttpMessageHandler ConsoleHandler(IServiceProvider services)
    {
        var dns = services.GetRequiredService<ConsoleDnsCache>();
        return dns.CreatePooledHandler(handler => handler.PooledConnectionLifetime = TimeSpan.FromMinutes(2));
    }

    private static SocketsHttpHandler UnpooledConsoleHandler(IServiceProvider services) =>
        services.GetRequiredService<ConsoleDnsCache>().CreateHandler(TimeSpan.Zero);

    /// <summary>Registers the model-aware inference router. It is inert unless <c>Inference:Pools</c> is configured.</summary>
    public static IServiceCollection AddInferenceRouting(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<InferenceOptions>()
            .Bind(configuration.GetSection(InferenceOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<InferenceOptions>, InferenceOptionsValidator>();
        services.AddSingleton<IInferencePoolSource>(sp =>
        {
            var dataDirectory = sp.GetRequiredService<IConfiguration>()["Companion:DataDirectory"] ?? "data";
            var consoles = sp.GetRequiredService<IConsoleRegistry>();
            var store = new JsonInferencePoolStore(
                Path.Combine(dataDirectory, "inference-pools.json"),
                sp.GetRequiredService<ILogger<JsonInferencePoolStore>>(),
                consoles);
            return new HybridInferencePools(
                sp.GetRequiredService<IOptions<InferenceOptions>>().Value,
                consoles,
                store,
                message => sp.GetRequiredService<ILogger<HybridInferencePools>>().LogWarning("{Message}", message));
        });
        services.AddSingleton(sp => new InferenceRouter(
            sp.GetRequiredService<IConsoleRegistry>(),
            sp.GetRequiredService<IOptions<InferenceOptions>>().Value,
            sp.GetRequiredService<IInferencePoolSource>(),
            sp.GetService<TimeProvider>()));
        services.AddSingleton<ConsoleSettingsService>();
        return services;
    }

    /// <summary>Registers model listing, load/unload, the Hugging Face hub and the transfer pipeline.</summary>
    public static IServiceCollection AddModelManagement(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        QuietTimeoutTelemetry(services);
        services
            .AddOptions<HuggingFaceOptions>()
            .Bind(configuration.GetSection(HuggingFaceOptions.SectionName))
            .Validate(
                options => Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUrl)
                           && (baseUrl.Scheme == Uri.UriSchemeHttp || baseUrl.Scheme == Uri.UriSchemeHttps),
                "HuggingFace:BaseUrl must be an absolute http or https URL.")
            .ValidateOnStart();
        services.AddSingleton(sp =>
        {
            // Resolved lazily so host-level overrides (tests, containers) of Companion:DataDirectory apply.
            var dataDirectory = sp.GetRequiredService<IConfiguration>()["Companion:DataDirectory"] ?? "data";
            return new TransferOptions
            {
                CacheDirectory = Path.Combine(dataDirectory, "cache"),
                StateFile = Path.Combine(dataDirectory, "transfers.json"),
            };
        });

        services.AddTransient<HuggingFaceAuthHandler>();
        services
            .AddRefitGeneratedClient<IHuggingFaceApi>()
            .ConfigureHttpClient((sp, client) => client.BaseAddress = new Uri(sp.GetRequiredService<IOptions<HuggingFaceOptions>>().Value.BaseUrl))
            .AddHttpMessageHandler<HuggingFaceAuthHandler>()
            .AddStandardResilienceHandler();

        // Model files are gigabytes: no overall timeout and no retry pipeline, the transfer service resumes instead.
        services
            .AddHttpClient(HuggingFaceHub.DownloadClientName, (sp, client) =>
            {
                client.BaseAddress = new Uri(sp.GetRequiredService<IOptions<HuggingFaceOptions>>().Value.BaseUrl);
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .AddHttpMessageHandler<HuggingFaceAuthHandler>();

        services.AddSingleton<IModelHub, HuggingFaceHub>();
        services.AddSingleton(sp => new HubFitService(
            sp.GetRequiredService<IModelHub>(),
            sp.GetRequiredService<IOptions<HuggingFaceOptions>>().Value.DefaultBudgetGib));
        services.AddSingleton<ITransferStore, JsonTransferStore>();
        services.AddSingleton<TransferService>();
        services.AddSingleton<ModelDeletionService>();
        services.AddSingleton<PoolSyncService>();
        return services;
    }

    /// <summary>
    /// A probe that does not answer in time is the ordinary "not listening" result, and the standard hub
    /// pipeline times out the same way. Polly records <c>OnTimeout</c> at error with nothing but the event
    /// name, which fills the log. Debug keeps the event available without printing it at the default level.
    /// </summary>
    private static void QuietTimeoutTelemetry(IServiceCollection services)
    {
        // AddPS5Connectivity and AddModelManagement both ask for this: wrapping the severity provider twice is pointless.
        if (services.Any(descriptor => descriptor.ServiceType == typeof(QuietTelemetryApplied)))
        {
            return;
        }

        services.AddSingleton<QuietTelemetryApplied>();
        services.Configure<TelemetryOptions>(options =>
        {
            var previous = options.SeverityProvider;
            options.SeverityProvider = args =>
                string.Equals(args.Event.EventName, "OnTimeout", StringComparison.Ordinal)
                    ? ResilienceEventSeverity.Debug
                    : previous?.Invoke(args) ?? args.Event.Severity;
        });
    }
}
