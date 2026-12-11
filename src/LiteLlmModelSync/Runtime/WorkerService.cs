using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NLog;
using NLog.Config;
using NLog.Targets;

namespace LiteLlmModelSync;

internal sealed class WorkerService(Settings settings, ModelApi api, TimeProvider time, Logger log) : BackgroundService
{
    private readonly StateStore store = new(settings, time);
    private readonly CatalogCache cache = new(time, provider => log.Info($"Refreshed the {provider} catalog."));
    private HashSet<string> previousWarnings = new(StringComparer.Ordinal);

    public static async Task<int> Run(Settings settings, Func<string, string?> environment,
        HttpMessageHandler? handler, CancellationToken cancellation)
    {
        settings.ManagementKey();
        using var logging = CreateLogging(settings);
        using var http = ModelApi.OpenClient(handler);
        var api = new ModelApi(http, settings, environment);

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(api);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(logging.GetLogger("worker"));
        builder.Services.AddHostedService<WorkerService>();
        using var host = builder.Build();
        try
        {
            await host.RunAsync(cancellation);
            return 0;
        }
        finally
        {
            logging.Flush(TimeSpan.FromSeconds(2));
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.Info("Started LiteLLM model synchronization.");
        var interval = TimeSpan.FromSeconds(settings.Get<int>("sync.model_check_interval_seconds"));
        using var timer = new PeriodicTimer(interval, time);
        try
        {
            do { await Poll(stoppingToken); }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            log.Info("Stopped LiteLLM model synchronization.");
        }
    }

    internal async Task Poll(CancellationToken cancellation)
    {
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        void Warn(string message)
        {
            if (warnings.Add(message) && !previousWarnings.Contains(message))
                log.Warn(message);
        }

        try
        {
            using var lease = await store.Acquire(wait: false, cancellation);
            if (lease is null)
            {
                log.Debug("Skipped a poll because the local state lock is busy.");
                return;
            }
            var definitions = ProviderFiles.Load(settings.Get<string>("storage.providers_path"), settings);
            foreach (string message in definitions.Errors)
                Warn(message);
            if (definitions.Unidentified)
            {
                cache.Prune([]);
                return;
            }

            var state = store.Load(lease, Warn);
            try
            {
                var operations = new Reconciler(api, definitions, settings, Warn, state, cache);
                var result = await operations.Sync(null, null, null, false, false, cancellation);
                foreach (var report in result.Reports)
                    foreach (string note in report.Notes)
                        Warn($"{report.Provider}: {note}");
                int changes = result.Reports.Count(report => report.Action == "updated");
                if (changes != 0)
                    log.Info($"Verified metadata updates on {changes} deployments.");
                foreach (var report in result.Reports.Where(report => report.Action is "blocked" or "unblocked"))
                    log.Info($"{report.Provider}: Verified {report.Action} deployment {report.DeploymentId}.");
                if (changes == 0)
                    log.Debug("Checked LiteLLM deployments.");
            }
            finally
            {
                state.Save();
            }
        }
        catch (Exception error) when (error is ConfigurationError or ApiError)
        {
            Warn(error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Warn("The worker could not access local synchronization files. It will retry on the next poll.");
        }
        finally
        {
            previousWarnings = warnings;
        }
    }

    internal static LogFactory CreateLogging(Settings settings)
    {
        var factory = new LogFactory();
        try
        {
            if (settings.Get<string?>("logging.nlog_config") is { } xml)
            {
                if (!File.Exists(xml))
                    throw new ConfigurationError("The NLog XML file could not be read.");
                factory.ThrowConfigExceptions = true;
                factory.Configuration = new XmlLoggingConfiguration(xml, factory);
                return factory;
            }

            var config = new LoggingConfiguration(factory);
            var minimum = LogLevel.FromString(settings.Get<string>("logging.level"));
            const string layout = "${longdate} ${level:uppercase=true} ${logger} ${message}";
            if (minimum != LogLevel.Off)
            {
                if (settings.Get<bool>("logging.console"))
                    config.AddRule(minimum, LogLevel.Fatal, new ConsoleTarget("stderr") { StdErr = true, Layout = layout });
                if (settings.Get<bool>("logging.file_enabled"))
                    config.AddRule(minimum, LogLevel.Fatal, new FileTarget("file")
                    {
                        FileName = settings.Get<string>("logging.file_path"),
                        Layout = layout,
                        ArchiveAboveSize = (long)settings.Get<int>("logging.file_max_size_mb") * 1024 * 1024,
                        MaxArchiveFiles = settings.Get<int>("logging.file_max_archives"),
                        ArchiveSuffixFormat = "_{0:000}"
                    });
            }
            factory.Configuration = config;
            return factory;
        }
        catch (Exception error) when (error is NLogConfigurationException or ConfigurationError or IOException or UnauthorizedAccessException)
        {
            factory.Dispose();
            throw new ConfigurationError("Worker logging could not be configured. Check the configured log level, paths, and XML.");
        }
    }
}
