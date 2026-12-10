// Author: Vladyslav Zaiets

#nullable enable

using Cronos;
using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Events;
using DockerSqliteBackup.Exceptions;
using DockerSqliteBackup.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DockerSqliteBackup;

/// <summary>
/// Background worker service that manages backup scheduling and execution.
/// </summary>
public class BackupWorker : BackgroundService
{
    private const int ErrorRetryDelayMilliseconds = 10000;
    private const double BytesPerMegabyte = 1024.0 * 1024.0;

    private readonly IScheduleService _scheduleService;
    private readonly IBackupService _backupService;
    private readonly IVerificationService _verificationService;
    private readonly IRotationService _rotationService;
    private readonly IBackupEventPublisher _eventPublisher;
    private readonly AppSettings _appSettings;
    private readonly ILogger<BackupWorker> _logger;

    private readonly Dictionary<Guid, DateTime> _scheduleLastRun = new();
    private DateTime _startedAtUtc;
    private int _activeBackups;

    public BackupWorker(
        IScheduleService scheduleService,
        IBackupService backupService,
        IVerificationService verificationService,
        IRotationService rotationService,
        IBackupEventPublisher eventPublisher,
        AppSettings appSettings,
        ILogger<BackupWorker> logger)
    {
        _scheduleService = scheduleService;
        _backupService = backupService;
        _verificationService = verificationService;
        _rotationService = rotationService;
        _eventPublisher = eventPublisher;
        _appSettings = appSettings;
        _logger = logger;
    }

    /// <summary>
    /// Starts the background worker service.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Backup Worker service started");
        _startedAtUtc = DateTime.UtcNow;
        var inFlightBackups = new List<Task>();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                inFlightBackups.RemoveAll(task => task.IsCompleted);

                // Load all active schedules
                var schedules = await _scheduleService.GetActiveSchedulesAsync();

                foreach (var schedule in schedules)
                {
                    // Shutdown requested: start no further backups. Ones already running are awaited below.
                    if (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }

                    // Check if this schedule should run
                    if (ShouldExecuteSchedule(schedule))
                    {
                        // Stamp the last-run time here, on the polling thread, so that
                        // a long-running backup is not launched a second time by the next
                        // poll iteration, and so the dictionary is only ever touched by
                        // this thread.
                        _scheduleLastRun[schedule.Id] = DateTime.UtcNow;
                        inFlightBackups.Add(ExecuteScheduleAsync(schedule));
                    }
                }

                // Wait before checking schedules again
                await Task.Delay(
                    TimeSpan.FromSeconds(_appSettings.ScheduleCheckIntervalSeconds),
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in backup worker loop");

                try
                {
                    await Task.Delay(ErrorRetryDelayMilliseconds, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        _logger.LogInformation("Backup Worker service is shutting down");

        var remainingBackups = inFlightBackups.Where(task => !task.IsCompleted).ToArray();
        _logger.LogInformation(
            "Awaiting {BackupCount} in-flight backups during shutdown",
            remainingBackups.Length);

        if (remainingBackups.Length > 0)
        {
            var allBackups = Task.WhenAll(remainingBackups);
            var gracePeriod = Task.Delay(TimeSpan.FromSeconds(_appSettings.BackupTimeoutSeconds));

            if (await Task.WhenAny(allBackups, gracePeriod) != allBackups)
            {
                _logger.LogWarning(
                    "Shutdown grace period of {TimeoutSeconds} seconds exceeded with {BackupCount} backups still running",
                    _appSettings.BackupTimeoutSeconds,
                    remainingBackups.Count(task => !task.IsCompleted));
            }
            else
            {
                await allBackups;
                _logger.LogInformation("All in-flight backups completed within the shutdown grace period");
            }
        }

        _logger.LogInformation("Backup Worker service stopped");
    }

    /// <summary>
    /// Determines if a schedule should be executed based on its cron expression.
    /// </summary>
    private bool ShouldExecuteSchedule(BackupSchedule schedule)
    {
        if (!CronExpression.TryParse(schedule.CronExpression, out _))
        {
            _logger.LogError("Invalid cron expression for schedule {ScheduleId}: {Cron}",
                schedule.Id, schedule.CronExpression);
            return false;
        }

        if (!_scheduleLastRun.TryGetValue(schedule.Id, out var anchorUtc))
        {
            anchorUtc = SeedAnchorUtc(_appSettings.CatchUpOnStartup, schedule.LastBackupAt, _startedAtUtc);
        }

        return IsDue(schedule.CronExpression, anchorUtc, DateTime.UtcNow);
    }

    /// <summary>
    /// Chooses the anchor for a schedule that has no in-process last-run time. With catch-up enabled and a
    /// recorded backup, the anchor is that backup time, so an occurrence missed while the service was down
    /// fires once. Otherwise the anchor is the worker start, so a fresh schedule waits for its next occurrence.
    /// </summary>
    /// <param name="catchUpOnStartup">Value of <see cref="AppSettings.CatchUpOnStartup"/>.</param>
    /// <param name="lastBackupAtUtc">Last successful backup time, or <c>null</c> if none. Must have Kind=Utc.</param>
    /// <param name="startedAtUtc">Worker start time. Must have Kind=Utc.</param>
    /// <returns>The UTC anchor to compute the next occurrence from.</returns>
    internal static DateTime SeedAnchorUtc(bool catchUpOnStartup, DateTime? lastBackupAtUtc, DateTime startedAtUtc)
    {
        return catchUpOnStartup && lastBackupAtUtc.HasValue ? lastBackupAtUtc.Value : startedAtUtc;
    }

    /// <summary>
    /// Decides whether a cron schedule has an occurrence in the interval (<paramref name="anchorUtc"/>, <paramref name="nowUtc"/>].
    /// </summary>
    /// <param name="cronExpression">Five-field cron expression, parsed on every call so edits take effect immediately.</param>
    /// <param name="anchorUtc">Time after which the next occurrence is searched. Must have Kind=Utc.</param>
    /// <param name="nowUtc">Current time. Must have Kind=Utc.</param>
    /// <returns><c>true</c> if the schedule is due; <c>false</c> if it is not due or the expression is invalid.</returns>
    /// <exception cref="ArgumentException"><paramref name="anchorUtc"/> is not Kind=Utc.</exception>
    internal static bool IsDue(string cronExpression, DateTime anchorUtc, DateTime nowUtc)
    {
        if (!CronExpression.TryParse(cronExpression, out var cron))
        {
            return false;
        }

        var nextOccurrence = cron.GetNextOccurrence(anchorUtc);
        return nextOccurrence.HasValue && nextOccurrence.Value <= nowUtc;
    }

    /// <summary>
    /// Executes a backup for the specified schedule.
    /// </summary>
    private async Task ExecuteScheduleAsync(BackupSchedule schedule)
    {
        // Rate limiting: don't exceed max concurrent backups
        if (Interlocked.Increment(ref _activeBackups) > _appSettings.MaxConcurrentBackups)
        {
            Interlocked.Decrement(ref _activeBackups);
            _logger.LogWarning(
                "Skipping backup for schedule {ScheduleId} - max concurrent backups reached ({Count})",
                schedule.Id,
                _appSettings.MaxConcurrentBackups);
            return;
        }

        try
        {
            if (_appSettings.DryRun)
            {
                await LogDryRunActionsAsync(schedule);
                return;
            }

            _logger.LogInformation("Starting backup for schedule {ScheduleId}: {ScheduleName}",
                schedule.Id, schedule.Name);

            // Create backup job
            var job = new BackupJob { ScheduleId = schedule.Id };
            job.MarkStarted();

            // Not linked to the host's stopping token: on shutdown, a backup that has already started
            // is allowed to finish its current file (ExecuteAsync waits for it). It is still bounded by its own timeout.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_appSettings.BackupTimeoutSeconds));

            try
            {
                // Execute backup
                var result = await _backupService.ExecuteBackupAsync(schedule, cts.Token);
                job.Result = result;

                if (result.IsSuccess)
                {
                    await HandleSuccessfulBackupAsync(schedule, job, result, cts.Token);
                }
                else
                {
                    job.MarkCompleted((int)BackupStatus.Failed);
                    await PublishFailureAsync(
                        schedule.Id,
                        result.ErrorMessage ?? "Backup did not complete successfully");
                }
            }
            catch (OperationCanceledException)
            {
                // The only token in play here is the per-backup timeout, so this is always a timeout.
                _logger.LogError("Backup timeout for schedule {ScheduleId} after {TimeoutSeconds} seconds",
                    schedule.Id,
                    _appSettings.BackupTimeoutSeconds);
                job.MarkCompleted((int)BackupStatus.Failed);

                await PublishFailureAsync(
                    schedule.Id,
                    $"Backup timed out after {_appSettings.BackupTimeoutSeconds} seconds");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Backup execution failed for schedule {ScheduleId}",
                    schedule.Id);
                job.MarkCompleted((int)BackupStatus.Failed);

                await PublishFailureAsync(schedule.Id, ex.Message);
            }
        }
        catch (Exception ex)
        {
            // This method runs fire-and-forget; any exception escaping here would be
            // an unobserved task exception, so it must be logged instead of thrown.
            _logger.LogError(ex, "Unexpected error while executing schedule {ScheduleId}", schedule.Id);
        }
        finally
        {
            Interlocked.Decrement(ref _activeBackups);
        }
    }

    /// <summary>
    /// Logs the actions a backup run for the schedule would take, without performing any of them.
    /// Rotation candidates are read via <see cref="IRotationService.PreviewRotationAsync"/>, which only reads metadata.
    /// </summary>
    private async Task LogDryRunActionsAsync(BackupSchedule schedule)
    {
        _logger.LogInformation(
            "[DRY RUN] Would back up {DatabasePath} ({BackupMode}) to {Destination} for schedule {ScheduleId}: {ScheduleName}",
            schedule.DatabasePath,
            (Constants.BackupMode)schedule.BackupMode,
            DescribeDryRunDestination(schedule),
            schedule.Id,
            schedule.Name);

        if (schedule.VerifyAfterBackup)
        {
            _logger.LogInformation("[DRY RUN] Would verify the new backup; rotation runs only if verification succeeds");
        }

        var (backupsToDelete, diskSpaceFreed) = await _rotationService.PreviewRotationAsync(schedule.Id);
        var deletions = backupsToDelete.ToList();

        foreach (var backup in deletions)
        {
            _logger.LogInformation(
                "[DRY RUN] Would delete backup {BackupId} at {BackupFilePath} ({BackupFileSizeBytes} bytes)",
                backup.Id,
                backup.BackupFilePath,
                backup.BackupFileSizeBytes);
        }

        _logger.LogInformation(
            "[DRY RUN] Would delete {DeletedCount} old backups freeing {DiskSpaceFreed} bytes for schedule {ScheduleId}",
            deletions.Count,
            diskSpaceFreed,
            schedule.Id);
    }

    /// <summary>
    /// Describes where a backup for the schedule would be written. Local backups mirror the path
    /// built by <c>BackupService</c>; remote backups use the bucket/container and key prefix.
    /// </summary>
    private static string DescribeDryRunDestination(BackupSchedule schedule)
    {
        return schedule.StorageConfiguration switch
        {
            S3Configuration s3 => $"s3://{s3.BucketName}/{s3.ObjectKeyPrefix}",
            AzureConfiguration azure => $"azure://{azure.ContainerName}/{azure.BlobPrefix}",
            _ => Path.Combine(
                AppContext.BaseDirectory,
                "backups",
                string.Concat(schedule.Name.Split(Path.GetInvalidFileNameChars()))),
        };
    }

    private async Task HandleSuccessfulBackupAsync(
        BackupSchedule schedule,
        BackupJob job,
        BackupResult result,
        CancellationToken cancellationToken)
    {
        var sizeMb = result.BackupFileSizeBytes / BytesPerMegabyte;
        var durationSec = result.DurationMilliseconds / 1000.0;
        _logger.LogInformation(
            "Backup completed for {DatabaseName}: {SizeMb:F1} MB in {DurationSec:F1}s — {BackupPath}",
            schedule.Name, sizeMb, durationSec, result.BackupFilePath);

        await VerifyAndRotateAsync(schedule, result, cancellationToken);

        // Update schedule's last backup time
        schedule.LastBackupAt = DateTime.UtcNow;
        await _scheduleService.UpdateScheduleAsync(schedule);

        job.MarkCompleted((int)BackupStatus.Success);

        // The backup is already on disk, so its completion event is published even during shutdown.
        await _eventPublisher.PublishAsync(new BackupCompletedEvent
        {
            Result = result,
            Duration = TimeSpan.FromMilliseconds(result.DurationMilliseconds),
            ScheduleCronExpression = schedule.CronExpression
        }, CancellationToken.None);
    }

    private async Task<bool> VerifyAndRotateAsync(
        BackupSchedule schedule,
        BackupResult result,
        CancellationToken cancellationToken)
    {
        if (!schedule.VerifyAfterBackup)
        {
            // No verification, still execute rotation
            await RunRotationAsync(schedule.Id);
            return true;
        }

        _logger.LogInformation("Starting verification for backup {BackupId}", result.Id);
        var verification = await _verificationService.VerifyBackupAsync(result, cancellationToken);

        if (verification.IsSuccessful)
        {
            result.Status = (int)BackupStatus.VerifiedSuccess;
            result.IsVerified = true;
            result.VerifiedAt = DateTime.UtcNow;
            _logger.LogInformation("Verification successful for backup {BackupId}", result.Id);

            // Execute rotation only after successful verification
            await RunRotationAsync(schedule.Id);
        }
        else
        {
            result.Status = (int)BackupStatus.VerificationFailed;
            _logger.LogError("Verification failed for backup {BackupId}: {Reason}",
                result.Id, verification.StatusMessage);

            // Do NOT rotate when verification fails - preserve all existing backups
            _logger.LogWarning("Skipping rotation for schedule {ScheduleId} due to verification failure", schedule.Id);
        }

        await _eventPublisher.PublishAsync(new RestoreVerificationCompletedEvent
        {
            BackupResultId = result.Id,
            IsValid = verification.IsSuccessful,
            ValidationMessage = verification.StatusMessage
        }, cancellationToken);

        return verification.IsSuccessful;
    }

    private async Task RunRotationAsync(Guid scheduleId)
    {
        var deletedCount = await _rotationService.ExecuteRotationAsync(scheduleId);
        if (deletedCount > 0)
        {
            _logger.LogInformation("Rotation deleted {DeletedCount} old backups for schedule {ScheduleId}",
                deletedCount, scheduleId);
        }
    }

    /// <summary>
    /// Publishes a failure event. Uses no cancellation token so that the failure is still reported
    /// when the worker is shutting down or the backup has just timed out.
    /// </summary>
    private Task PublishFailureAsync(Guid scheduleId, string message)
    {
        return _eventPublisher.PublishAsync(new BackupFailedEvent
        {
            ScheduleId = scheduleId,
            ErrorMessage = message
        }, CancellationToken.None);
    }
}
