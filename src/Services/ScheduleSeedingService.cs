#nullable enable
// Author: Vladyslav Zaiets

using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DockerSqliteBackup.Services;

/// <summary>
/// Creates or updates the schedules declared in the <c>Schedules</c> configuration section, so that a fresh
/// installation produces backups without any manual setup. Registered before the backup worker, so the schedules
/// exist when the worker first polls. Safe to run on every start.
/// </summary>
/// <remarks>
/// Matching is by <see cref="ScheduleSeedingItem.Name"/>. A missing schedule is created with the configured values.
/// An existing schedule has only <c>DatabasePath</c> and <c>CronExpression</c> rewritten, and only when they differ, so
/// its <c>Id</c>, <c>LastBackupAt</c> and other fields are preserved. A rotation policy is saved only when the schedule
/// has none, so a policy edited by hand is never overwritten. Schedules absent from configuration are not modified.
/// </remarks>
public sealed class ScheduleSeedingService : IHostedService
{
    // Upper bound for the minimum number of backups kept by a seeded rotation policy.
    private const int MinimumBackupCountCeiling = 3;

    private readonly IBackupRepository _repository;
    private readonly IScheduleService _scheduleService;
    private readonly IRotationService _rotationService;
    private readonly AppSettings _appSettings;
    private readonly ScheduleSeedingOptions _options;
    private readonly ILogger<ScheduleSeedingService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScheduleSeedingService"/> class.
    /// </summary>
    /// <param name="repository">Used to ensure the database schema exists before seeding.</param>
    /// <param name="scheduleService">Used to create and update schedules.</param>
    /// <param name="rotationService">Used to look up and save rotation policies.</param>
    /// <param name="appSettings">Source of the default retention, backup-count and verification values.</param>
    /// <param name="options">The validated schedules to seed.</param>
    /// <param name="logger">Logger for seeding outcomes.</param>
    public ScheduleSeedingService(
        IBackupRepository repository,
        IScheduleService scheduleService,
        IRotationService rotationService,
        AppSettings appSettings,
        IOptions<ScheduleSeedingOptions> options,
        ILogger<ScheduleSeedingService> logger)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(scheduleService);
        ArgumentNullException.ThrowIfNull(rotationService);
        ArgumentNullException.ThrowIfNull(appSettings);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _repository = repository;
        _scheduleService = scheduleService;
        _rotationService = rotationService;
        _appSettings = appSettings;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Ensures the schema exists and seeds each configured schedule. Does nothing, and does not touch the database,
    /// when no schedules are configured.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the startup.</param>
    /// <returns>A task that completes when every configured schedule has been seeded.</returns>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.Schedules.Length == 0)
        {
            return;
        }

        await _repository.InitializeAsync();

        var existing = (await _scheduleService.GetAllSchedulesAsync(cancellationToken)).ToList();
        foreach (var item in _options.Schedules)
        {
            await SeedAsync(item, existing);
        }
    }

    /// <summary>
    /// No work is needed on shutdown; the seeded schedules remain in the database.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the shutdown.</param>
    /// <returns>A completed task.</returns>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task SeedAsync(ScheduleSeedingItem item, List<BackupSchedule> existing)
    {
        var schedule = existing.FirstOrDefault(s => string.Equals(s.Name, item.Name, StringComparison.OrdinalIgnoreCase));

        if (schedule is null)
        {
            var created = await _scheduleService.CreateScheduleAsync(new BackupSchedule
            {
                Name = item.Name,
                DatabasePath = item.DatabasePath,
                CronExpression = item.CronExpression,
                VerifyAfterBackup = item.VerifyAfterBackup ?? _appSettings.EnableVerificationByDefault,
                RetentionDays = item.RetentionDays ?? _appSettings.RetentionDays,
                MaxBackupCount = item.MaxBackupCount ?? _appSettings.MaxBackupCount,
                IsActive = true,
            });

            existing.Add(created);
            schedule = created;
            _logger.LogInformation("Schedule created from configuration: {ScheduleId} - {ScheduleName}",
                schedule.Id, schedule.Name);
        }
        else if (schedule.DatabasePath != item.DatabasePath || schedule.CronExpression != item.CronExpression)
        {
            schedule.DatabasePath = item.DatabasePath;
            schedule.CronExpression = item.CronExpression;
            schedule = await _scheduleService.UpdateScheduleAsync(schedule);
            _logger.LogInformation("Schedule updated from configuration: {ScheduleId} - {ScheduleName}",
                schedule.Id, schedule.Name);
        }

        if (await _rotationService.GetRotationPolicyAsync(schedule.Id) is null)
        {
            var maxBackupCount = item.MaxBackupCount ?? _appSettings.MaxBackupCount;
            var retentionDays = item.RetentionDays ?? _appSettings.RetentionDays;

            await _rotationService.SaveRotationPolicyAsync(new RotationPolicy
            {
                ScheduleId = schedule.Id,
                Strategy = (int)RotationStrategy.Combined,
                MaxAgeDays = retentionDays,
                MaxBackupCount = maxBackupCount,
                MinimumBackupCount = Math.Min(MinimumBackupCountCeiling, maxBackupCount),
            });
            _logger.LogInformation("Rotation policy created from configuration for schedule {ScheduleId}", schedule.Id);
        }
    }
}
