#nullable enable

using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Events;
using DockerSqliteBackup.Exceptions;
using DockerSqliteBackup.Health;
using DockerSqliteBackup.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using ArgumentNullException = DockerSqliteBackup.Exceptions.ArgumentNullException;

namespace DockerSqliteBackup.Configuration;

/// <summary>
/// Extension methods for configuring application services.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers all application services in the DI container.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
    /// <param name="appSettings">The application settings containing database path and other configuration.</param>
    /// <returns>The <see cref="IServiceCollection"/> for method chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="appSettings"/> is <see langword="null"/>.</exception>
    /// <exception cref="ConfigurationException">Thrown when service registration fails.</exception>
    public static IServiceCollection AddBackupServices(
        this IServiceCollection services,
        AppSettings appSettings)
    {
        if (services == null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        if (appSettings == null)
        {
            throw new ArgumentNullException(nameof(appSettings));
        }

        try
        {
            // Register configuration
            services.AddSingleton(appSettings);

            // Register database context
            var connectionString = $"Data Source={appSettings.DatabasePath}";
            services.AddSingleton<IBackupRepository>(sp =>
            {
                var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<BackupRepository>>();
                return new BackupRepository(connectionString, logger);
            });

            // Register services as singletons: they are stateless and are consumed by
            // the singleton BackupWorker hosted service. Scoped registrations would fail
            // scope validation at startup when the host environment is Development.
            services.AddSingleton<IBackupService, BackupService>();
            services.AddSingleton<IScheduleService, ScheduleService>();
            services.AddSingleton<IStorageService, StorageService>();
            services.AddSingleton<IRotationService, RotationService>();
            services.AddSingleton<IVerificationService, VerificationService>();
            services.AddSingleton<IEncryptionService, EncryptionService>();
            services.AddSingleton<IIntegrityCheckerService, IntegrityCheckerService>();

            // Register storage backend implementations
            services.AddSingleton<LocalStorageBackend>();
            services.AddSingleton<S3StorageBackend>();
            services.AddSingleton<AzureStorageBackend>();

            // Register the event pipeline and the health status listener that persists
            // last-event state for the Docker HEALTHCHECK subcommand.
            services.AddSingleton<IBackupEventPublisher, BackupEventPublisher>();
            services.AddSingleton(new HealthStatusStore(appSettings.HealthCheckStatusFilePath));
            services.AddSingleton<HealthStatusEventListener>();

            return services;
        }
        catch (Exception ex) when (ex is not ConfigurationException)
        {
            throw new ConfigurationException("Service registration", "Failed to register backup services.", ex);
        }
    }

    /// <summary>
    /// Configuration section name bound to <see cref="RetentionPolicy"/>.
    /// </summary>
    public const string RetentionPolicySectionName = "RetentionPolicy";

    /// <summary>
    /// Binds the <c>AppSettings</c>, <c>RetentionPolicy</c> and <c>Schedules</c> configuration sections and validates them when the host starts.
    /// Also registers <see cref="ScheduleSeedingService"/>, which creates or updates the configured schedules when the host starts.
    /// Requires <see cref="AddBackupServices"/> to be registered as well.
    /// An invalid value surfaces as an <see cref="Microsoft.Extensions.Options.OptionsValidationException"/>
    /// from <c>IHost.StartAsync</c>, naming the offending property.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
    /// <param name="configuration">The configuration root containing the <c>AppSettings</c> section.</param>
    /// <returns>The <see cref="IServiceCollection"/> for method chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> or <paramref name="configuration"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddBackupOptions(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        if (services == null)
        {
            throw new ArgumentNullException(nameof(services));
        }

        if (configuration == null)
        {
            throw new ArgumentNullException(nameof(configuration));
        }

        services.AddOptions<AppSettings>()
            .Bind(configuration.GetSection("AppSettings"))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<AppSettings>, AppSettingsOptionsValidator>();

        services.AddOptions<RetentionPolicy>()
            .Bind(configuration.GetSection(RetentionPolicySectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<RetentionPolicy>, RetentionPolicyOptionsValidator>();

        // The schedule array is read with Get because it is a root-level array, not a property of the options object.
        services.AddOptions<ScheduleSeedingOptions>()
            .Configure(options => options.Schedules = configuration
                .GetSection(ScheduleSeedingOptions.SectionName)
                .Get<ScheduleSeedingItem[]>() ?? [])
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<ScheduleSeedingOptions>, ScheduleSeedingOptionsValidator>();

        // Registered after the options so validation runs first. Hosted services start in registration order,
        // so this seeds schedules before BackupWorker is started by the caller.
        services.AddHostedService<ScheduleSeedingService>();

        return services;
    }

    /// <summary>
    /// Initializes the database schema and returns the repository.
    /// </summary>
    /// <param name="serviceProvider">The <see cref="IServiceProvider"/> used to resolve required services.</param>
    /// <returns>The initialized <see cref="IBackupRepository"/> instance.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="serviceProvider"/> is <see langword="null"/>.</exception>
    /// <exception cref="ConfigurationException">Thrown when database initialization fails.</exception>
    public static async Task<IBackupRepository> InitializeDatabaseAsync(
        this IServiceProvider serviceProvider)
    {
        if (serviceProvider == null)
        {
            throw new ArgumentNullException(nameof(serviceProvider));
        }

        try
        {
            var repository = serviceProvider.GetRequiredService<IBackupRepository>()
                ?? throw new ConfigurationException("Database initialization", "Failed to resolve IBackupRepository from service provider.");
            await repository.InitializeAsync();
            return repository;
        }
        catch (Exception ex) when (ex is not ConfigurationException)
        {
            throw new ConfigurationException("Database initialization", "Failed to initialize database schema.", ex);
        }
    }
}