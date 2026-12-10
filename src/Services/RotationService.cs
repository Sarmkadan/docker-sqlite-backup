#nullable enable
// Author: Vladyslav Zaiets

using System.Diagnostics;

using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Exceptions;
using Microsoft.Extensions.Logging;

using ArgumentNullException = DockerSqliteBackup.Exceptions.ArgumentNullException;

namespace DockerSqliteBackup.Services;

/// <summary>
/// Service for managing backup rotation and cleanup.
/// </summary>
public sealed class RotationService : IRotationService
{
    private const string EmptyScheduleIdMessage = "Schedule ID cannot be empty.";
    private const string InvalidPolicyMessage = "Rotation policy configuration is invalid";
    private const string SavePolicyFailedMessage = "Failed to save rotation policy";

    private readonly IBackupRepository _repository;
    private readonly ILogger<RotationService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RotationService"/> class.
    /// </summary>
    /// <param name="repository">The repository used to access backup data and rotation policies.</param>
    /// <param name="logger">The logger instance for recording rotation operations.</param>
    public RotationService(
        IBackupRepository repository,
        ILogger<RotationService> logger)
    {
        System.ArgumentNullException.ThrowIfNull(repository);
        System.ArgumentNullException.ThrowIfNull(logger);

        _repository = repository;
        _logger = logger;
    }

    /// <summary>
    /// Executes the rotation policy for a schedule, deleting old backups.
    /// </summary>
    /// <param name="scheduleId">The identifier of the backup schedule to rotate.</param>
    /// <returns>
    /// A task that resolves to the number of backups that were deleted as a result of the rotation.
    /// </returns>
    public async Task<int> ExecuteRotationAsync(Guid scheduleId)
    {
        if (scheduleId == Guid.Empty)
        {
            throw new System.ArgumentException(EmptyScheduleIdMessage, nameof(scheduleId));
        }

        using var scope = _logger.BeginScope("Rotation for schedule {ScheduleId}", scheduleId);
        var stopwatch = Stopwatch.StartNew();

        var policy = await _repository.GetRotationPolicyAsync(scheduleId);
        if (policy is null || policy.Strategy == (int)Constants.RotationStrategy.NoRotation)
        {
            _logger.LogInformation("No rotation policy or rotation disabled for schedule {ScheduleId}", scheduleId);
            return 0;
        }

        var backups = await GetBackupsForRotationAsync(scheduleId, policy);
        var backupsToDelete = backups.ToList();

        _logger.LogDebug(
            "Applying rotation policy strategy {PolicyStrategy} to {CandidateBackupCount} candidate backups",
            policy.Strategy,
            backupsToDelete.Count);

        int deletedCount = 0;
        foreach (var backup in backupsToDelete)
        {
            try
            {
                if (!string.IsNullOrEmpty(backup.BackupFilePath) && File.Exists(backup.BackupFilePath))
                {
                    File.Delete(backup.BackupFilePath);
                }

                await _repository.DeleteBackupResultAsync(backup.Id);
                deletedCount++;
                _logger.LogDebug(
                    "Deleted backup {BackupId} at {BackupFilePath} with size {BackupFileSizeBytes} bytes",
                    backup.Id,
                    backup.BackupFilePath,
                    backup.BackupFileSizeBytes);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete backup {BackupId} during rotation", backup.Id);
            }
        }

        policy.LastRotatedAt = DateTime.UtcNow;
        await _repository.SaveRotationPolicyAsync(policy);

        stopwatch.Stop();
        _logger.LogInformation(
            "Rotation completed. Deleted {DeletedCount} backups in {ElapsedMilliseconds} ms",
            deletedCount,
            stopwatch.ElapsedMilliseconds);

        return deletedCount;
    }

    /// <summary>
    /// Gets the rotation policy for a schedule.
    /// </summary>
    /// <param name="scheduleId">The identifier of the backup schedule.</param>
    /// <returns>
    /// A task that resolves to the <see cref="RotationPolicy"/> associated with the schedule,
    /// or <c>null</c> if no policy is defined.
    /// </returns>
    public async Task<RotationPolicy?> GetRotationPolicyAsync(Guid scheduleId)
    {
        return await _repository.GetRotationPolicyAsync(scheduleId);
    }

    /// <summary>
    /// Creates or updates the rotation policy for a schedule.
    /// </summary>
    /// <param name="policy">The rotation policy to save.</param>
    /// <returns>
    /// A task that resolves to the saved <see cref="RotationPolicy"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="policy"/> is null.</exception>
    /// <exception cref="ValidationException">Thrown when policy configuration is invalid.</exception>
    /// <exception cref="RotationException">Thrown when saving the policy fails.</exception>
    public async Task<RotationPolicy> SaveRotationPolicyAsync(RotationPolicy policy)
    {
        System.ArgumentNullException.ThrowIfNull(policy);

        if (!policy.IsValid())
        {
            throw new ValidationException(nameof(policy), InvalidPolicyMessage);
        }

        policy.LastModifiedAt = DateTime.UtcNow;

        try
        {
            var saved = await _repository.SaveRotationPolicyAsync(policy);
            _logger.LogInformation("Rotation policy saved for schedule {ScheduleId}", policy.ScheduleId);
            return saved;
        }
        catch (Exception ex)
        {
            throw new RotationException(SavePolicyFailedMessage, ex);
        }
    }

    /// <summary>
    /// Gets all backups that would be deleted by the rotation policy.
    /// </summary>
    /// <param name="scheduleId">The identifier of the backup schedule.</param>
    /// <returns>
    /// A task that resolves to an <see cref="IEnumerable{BackupResult}"/> containing the backups
    /// that would be removed according to the current rotation policy.
    /// </returns>
    public async Task<IEnumerable<BackupResult>> GetBackupsForRotationAsync(Guid scheduleId)
    {
        var policy = await _repository.GetRotationPolicyAsync(scheduleId);

        if (policy is null)
        {
            return Enumerable.Empty<BackupResult>();
        }

        return await GetBackupsForRotationAsync(scheduleId, policy);
    }

    /// <summary>
    /// Selects the backups the given policy would delete, using an already loaded policy.
    /// </summary>
    /// <param name="scheduleId">The identifier of the backup schedule.</param>
    /// <param name="policy">The rotation policy to apply. Must not be <c>null</c>.</param>
    /// <returns>The candidate backups, ordered oldest first.</returns>
    private async Task<List<BackupResult>> GetBackupsForRotationAsync(Guid scheduleId, RotationPolicy policy)
    {
        var history = await _repository.GetBackupHistoryAsync(scheduleId, BackupConstants.FullBackupHistoryScanLimit);

        // Newest first. The first MinimumBackupCount entries are never candidates.
        var backupsList = history.OrderByDescending(b => b.StartedAt).ToList();
        var backupsToDelete = new List<BackupResult>();
        int remainingCount = backupsList.Count;
        int protectedCount = Math.Max(policy.MinimumBackupCount, 0);

        // Walk from oldest to newest so the count rule removes the oldest backups first.
        // Kept candidates (unverified under VerifyBeforeDeletion) do not reduce remainingCount.
        for (int i = backupsList.Count - 1; i >= protectedCount; i--)
        {
            var backup = backupsList[i];

            // Skip failed backups if configured to delete them
            if (policy.DeleteFailedBackups && !backup.IsSuccess)
            {
                backupsToDelete.Add(backup);
                remainingCount--;
                continue;
            }

            // Skip backups that don't meet rotation criteria
            if (!policy.ShouldRotate(remainingCount, backup.StartedAt, !backup.IsSuccess))
            {
                continue;
            }

            // If verification is required before deletion and backup is not verified, skip deletion
            if (policy.VerifyBeforeDeletion && backup.Status != (int)BackupStatus.VerifiedSuccess)
            {
                _logger.LogInformation(
                    "Skipping deletion of backup {BackupId} for schedule {ScheduleId} - backup is not verified and VerifyBeforeDeletion is enabled",
                    backup.Id,
                    scheduleId);
                continue;
            }

            backupsToDelete.Add(backup);
            remainingCount--;
        }

        return backupsToDelete;
    }

    /// <summary>
    /// Calculates the disk space that would be freed by rotation.
    /// </summary>
    /// <param name="scheduleId">The identifier of the backup schedule.</param>
    /// <returns>
    /// A task that resolves to the total number of bytes that would be reclaimed after rotation.
    /// </returns>
    public async Task<long> CalculateDiskSpaceFreedAsync(Guid scheduleId)
    {
        var backupsForRotation = await GetBackupsForRotationAsync(scheduleId);
        return backupsForRotation.Sum(b => b.BackupFileSizeBytes);
    }

    /// <summary>
    /// Previews which backups would be deleted by the rotation policy without actually deleting them.
    /// Returns a tuple containing the list of backups that would be deleted and the total disk space that would be freed.
    /// </summary>
    /// <param name="scheduleId">The identifier of the backup schedule.</param>
    /// <returns>
    /// A task that resolves to a tuple where the first item is an <see cref="IEnumerable{BackupResult}"/>
    /// of the backups that would be deleted, and the second item is the total disk space (in bytes) that would be freed.
    /// </returns>
    public async Task<(IEnumerable<BackupResult> backupsToDelete, long diskSpaceFreed)> PreviewRotationAsync(Guid scheduleId)
    {
        var policy = await _repository.GetRotationPolicyAsync(scheduleId);
        if (policy is null || policy.Strategy == (int)Constants.RotationStrategy.NoRotation)
        {
            _logger.LogInformation("No rotation policy or rotation disabled for schedule {ScheduleId}", scheduleId);
            return (Enumerable.Empty<BackupResult>(), 0);
        }

        var backupsForRotation = await GetBackupsForRotationAsync(scheduleId, policy);
        var backupsToDelete = backupsForRotation.ToList();
        var diskSpaceFreed = backupsToDelete.Sum(b => b.BackupFileSizeBytes);

        _logger.LogInformation(
            "Rotation preview completed for schedule {ScheduleId}. Would delete {DeletedCount} backups, freeing {DiskSpaceFreed} bytes",
            scheduleId,
            backupsToDelete.Count,
            diskSpaceFreed);

        return (backupsToDelete, diskSpaceFreed);
    }
}
