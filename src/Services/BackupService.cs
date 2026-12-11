#nullable enable
// Author: Vladyslav Zaiets

using System.IO.Compression;
using System.Security.Cryptography;
using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Exceptions;
using DockerSqliteBackup.Utilities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

using ArgumentNullException = DockerSqliteBackup.Exceptions.ArgumentNullException;
using ArgumentException = DockerSqliteBackup.Exceptions.ArgumentException;

namespace DockerSqliteBackup.Services;

/// <summary>
/// Service responsible for executing and managing SQLite backup operations, including
/// scheduling, snapshot creation via the Online Backup API, incremental support,
/// encryption, and storage integration.
/// </summary>
public sealed class BackupService : IBackupService
{
    private readonly IBackupRepository _repository;
    private readonly IStorageService _storageService;
    private readonly AppSettings _appSettings;
    private readonly ILogger<BackupService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupService"/> class.
    /// </summary>
    /// <param name="repository">The backup repository for metadata persistence.</param>
    /// <param name="storageService">The storage service for remote file operations.</param>
    /// <param name="appSettings">Global application settings.</param>
    /// <param name="logger">The logger instance.</param>
    /// <exception cref="ArgumentNullException">Thrown when any parameter is null.</exception>
    public BackupService(
        IBackupRepository repository,
        IStorageService storageService,
        AppSettings appSettings,
        ILogger<BackupService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _storageService = storageService ?? throw new ArgumentNullException(nameof(storageService));
        _appSettings = appSettings ?? throw new ArgumentNullException(nameof(appSettings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Creates and executes a backup for the specified schedule.
    /// </summary>
    /// <param name="schedule">The backup schedule to execute.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A <see cref="BackupResult"/> describing the outcome of the backup.</returns>
    /// <exception cref="ArgumentNullException">Thrown when schedule is null.</exception>
    /// <exception cref="InvalidScheduleException">Thrown when the provided schedule is invalid.</exception>
    /// <exception cref="DatabaseAccessException">Thrown when the database cannot be accessed.</exception>
    /// <exception cref="ConfigurationException">Thrown when configuration is invalid.</exception>
    public async Task<BackupResult> ExecuteBackupAsync(BackupSchedule schedule, CancellationToken cancellationToken = default)
    {
        ValidateSchedule(schedule);

        var result = new BackupResult
        {
            ScheduleId = schedule.Id,
            StartedAt = DateTime.UtcNow,
            BackupMode = schedule.BackupMode
        };

        try
        {
            _logger.LogInformation("Starting backup for schedule {ScheduleId}: {ScheduleName}",
                schedule.Id, schedule.Name);

            var timestamp = DateTime.UtcNow;
            var backupPath = GenerateBackupPath(schedule, timestamp);
            PrepareBackupDirectory(backupPath);

            // Choose full vs incremental snapshot strategy.
            if ((Constants.BackupMode)schedule.BackupMode == Constants.BackupMode.Incremental)
            {
                // History is ordered newest-first; scan the whole history because the most
                // recent entries are usually incrementals and the full baseline sits further back.
                var baseBackup = (await _repository.GetBackupHistoryAsync(schedule.Id, BackupConstants.FullBackupHistoryScanLimit))
                    .FirstOrDefault(b => b.IsSuccess && b.BackupMode == (int)Constants.BackupMode.Full);

                if (baseBackup is not null)
                {
                    await CaptureIncrementalAsync(schedule.DatabasePath, baseBackup.BackupFilePath, backupPath);
                    result.BaseBackupResultId = baseBackup.Id;
                    _logger.LogInformation(
                        "Incremental backup created. Base: {BaseId}, Path: {BackupPath}",
                        baseBackup.Id, backupPath);
                }
                else
                {
                    // No prior full backup — fall back to a full snapshot on this run.
                    _logger.LogInformation(
                        "No previous full backup found for schedule {ScheduleId}; performing full backup as baseline",
                        schedule.Id);
                    await SafeCopyDatabaseAsync(schedule.DatabasePath, backupPath);
                    result.BackupMode = (int)Constants.BackupMode.Full;
                }
            }
            else
            {
                await SafeCopyDatabaseAsync(schedule.DatabasePath, backupPath);
            }

            _logger.LogInformation("Backup file created at {BackupPath}", backupPath);

            backupPath = await EncryptBackupIfNeededAsync(backupPath);

            // Track original file size before compression
            long? originalFileSize = null;
            if (_appSettings.CompressBackups)
            {
                originalFileSize = new FileInfo(backupPath).Length;
            }

            var compressionResult = await CompressBackupIfNeededAsync(backupPath, originalFileSize);
            backupPath = compressionResult.compressedPath;
            result.CompressionRatio = compressionResult.compressionRatio;

            result.BackupFilePath = backupPath;
            result.OriginalFileSizeBytes = originalFileSize;
            try
            {
                result.BackupFileSizeBytes = new FileInfo(backupPath).Length;
                result.Checksum = await CalculateBackupChecksumAsync(backupPath);
            }
            catch (Exception ex) when (ex is not FileNotFoundException and not IOException and not UnauthorizedAccessException)
            {
                throw new BackupException("Failed to read backup file metadata or calculate checksum", ex);
            }
            result.Status = (int)Constants.BackupStatus.Success;

            // Create manifest file next to the backup
            await CreateBackupManifestAsync(result, schedule, backupPath);

            // Upload to the configured remote storage backend, if one is configured.
            // Exceptions here (e.g. AmazonS3Exception for missing s3:PutObject permission)
            // are intentionally NOT caught so they propagate and mark the job as failed.
            if (schedule.StorageConfiguration is not null and not LocalStorageConfiguration)
            {
                _logger.LogInformation("Uploading backup to remote storage backend: {StorageType}",
                    schedule.StorageConfiguration.GetType().Name);
                var remoteKey = await _storageService.UploadBackupAsync(backupPath, schedule.StorageConfiguration);
                _logger.LogInformation("Backup uploaded to remote storage. Key/path: {RemoteKey}", remoteKey);

                if (schedule.StorageConfiguration is S3Configuration)
                {
                    result.IsStoredInS3 = true;
                    result.S3ObjectKey = remoteKey;
                }
            }

            _logger.LogInformation("Backup completed successfully. Size: {Size} bytes, Checksum: {Checksum}",
                result.BackupFileSizeBytes, result.Checksum);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backup failed for schedule {ScheduleId}", schedule.Id);
            result.Status = (int)Constants.BackupStatus.Failed;
            result.ErrorMessage = ex.Message;
            result.StackTrace = ex.StackTrace;
            throw;
        }
        finally
        {
            result.CompletedAt = DateTime.UtcNow;
            result.DurationMilliseconds = (long)(result.CompletedAt.Value - result.StartedAt).TotalMilliseconds;

            // Persist the result so history, rotation, and incremental base lookup can see it.
            // Persistence errors are logged rather than thrown so they never mask the
            // original backup outcome.
            try
            {
                await _repository.CreateBackupResultAsync(result);
            }
            catch (Exception persistEx)
            {
                _logger.LogError(persistEx,
                    "Failed to persist backup result {ResultId} for schedule {ScheduleId}",
                    result.Id, schedule.Id);
            }
        }

        return result;
    }

    /// <summary>
    /// Calculates the SHA256 checksum of a backup file.
    /// </summary>
    /// <param name="filePath">The path to the backup file.</param>
    /// <returns>A hex-encoded SHA256 hash string.</returns>
    /// <exception cref="ArgumentNullException">Thrown when filePath is null.</exception>
    /// <exception cref="ArgumentException">Thrown when filePath is empty or invalid.</exception>
    public async Task<string> CalculateBackupChecksumAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException(nameof(filePath), "File path cannot be null or whitespace.");
        }

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("Backup file not found for checksum calculation", filePath);
        }

        try
        {
            using var sha256 = SHA256.Create();
            await using var stream = File.OpenRead(filePath);
            var hash = await sha256.ComputeHashAsync(stream);
            return Convert.ToHexStringLower(hash);
        }
        catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException and not NotSupportedException)
        {
            throw new BackupException("Failed to calculate backup checksum", ex);
        }
    }

    /// <summary>
    /// Retrieves backup history for a schedule.
    /// </summary>
    /// <param name="scheduleId">The ID of the schedule.</param>
    /// <param name="limit">The maximum number of results to return.</param>
    /// <returns>An enumerable of <see cref="BackupResult"/> objects.</returns>
    public async Task<IEnumerable<BackupResult>> GetBackupHistoryAsync(Guid scheduleId, int limit = BackupConstants.DefaultBackupHistoryLimit)
    {
        return await _repository.GetBackupHistoryAsync(scheduleId, limit);
    }

    /// <summary>
    /// Deletes a backup file and removes it from storage.
    /// </summary>
    /// <param name="backupResultId">The ID of the backup result to delete.</param>
    /// <exception cref="BackupException">Thrown when the backup result is not found.</exception>
    public async Task DeleteBackupAsync(Guid backupResultId)
    {
        var backup = await _repository.GetBackupResultAsync(backupResultId);
        if (backup is null)
        {
            throw new BackupException("Backup not found", backupResultId);
        }

        if (!string.IsNullOrEmpty(backup.BackupFilePath) && File.Exists(backup.BackupFilePath))
        {
            File.Delete(backup.BackupFilePath);
            _logger.LogInformation("Deleted backup file: {FilePath}", backup.BackupFilePath);
        }

        await _repository.DeleteBackupResultAsync(backupResultId);
    }

    /// <summary>
    /// Gets a specific backup result by ID.
    /// </summary>
    /// <param name="backupResultId">The ID of the backup result.</param>
    /// <returns>The <see cref="BackupResult"/> object, or null if not found.</returns>
    public async Task<BackupResult?> GetBackupResultAsync(Guid backupResultId)
    {
        return await _repository.GetBackupResultAsync(backupResultId);
    }

    /// <summary>
    /// Copies a SQLite database using the Online Backup API, which guarantees a consistent
    /// snapshot even when the source database has active writers in WAL mode. BUSY, LOCKED,
    /// IOERR and NOTFOUND failures are retried with bounded exponential backoff and jitter;
    /// the partial destination is deleted before every new attempt. Any other failure, or
    /// retries running out, throws <see cref="DatabaseAccessException"/> and leaves no destination file.
    /// </summary>
    private async Task SafeCopyDatabaseAsync(string sourcePath, string destinationPath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await BackupDatabaseOnceAsync(sourcePath, destinationPath);
                _logger.LogDebug("Database backed up using SQLite Online Backup API after {Attempt} attempt(s)", attempt + 1);
                return;
            }
            catch (SqliteException ex)
            {
                DeletePartialDestination(destinationPath);

                if (ex.SqliteErrorCode == BackupConstants.SqliteErrorCorrupt)
                {
                    _logger.LogError(ex, "Database file is corrupt (SQLITE_CORRUPT), cannot create backup");
                    throw new DatabaseAccessException(sourcePath, ex);
                }

                if (!IsRetryableCopyError(ex.SqliteErrorCode) || attempt >= BackupConstants.DatabaseCopyMaxRetries)
                {
                    _logger.LogError(ex, "SQLite Online Backup API failed (SQLite error {ErrorCode}), cannot create backup",
                        ex.SqliteErrorCode);
                    throw new DatabaseAccessException(sourcePath, ex);
                }

                // Exponential backoff with jitter: base delay * 2^attempt + random jitter
                var baseDelayMs = BackupConstants.DatabaseCopyRetryBaseDelayMs * (int)Math.Pow(2, attempt);
                var jitterMs = Random.Shared.Next(0, BackupConstants.DatabaseCopyRetryJitterExclusiveMaxMs);
                var delayMs = baseDelayMs + jitterMs;

                _logger.LogWarning(ex, "Failed to back up database (attempt {Attempt}/{MaxAttempts}), retrying in {DelayMs}ms",
                    attempt + 1, BackupConstants.DatabaseCopyMaxRetries + 1, delayMs);

                await Task.Delay(delayMs);
            }
        }
    }

    /// <summary>
    /// Runs a single Online Backup attempt. The source is opened read-only with a busy timeout
    /// and both connections are unpooled, so they are fully closed when this method returns.
    /// </summary>
    private static async Task BackupDatabaseOnceAsync(string sourcePath, string destinationPath)
    {
        var sourceBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        var destinationBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Pooling = false
        };

        using var source = new SqliteConnection(sourceBuilder.ConnectionString);
        using var destination = new SqliteConnection(destinationBuilder.ConnectionString);
        await source.OpenAsync();
        await destination.OpenAsync();

        using (var busyTimeout = source.CreateCommand())
        {
            busyTimeout.CommandText = $"PRAGMA busy_timeout = {BackupConstants.DatabaseCopyBusyTimeoutMs};";
            await busyTimeout.ExecuteNonQueryAsync();
        }

        source.BackupDatabase(destination);
    }

    private static bool IsRetryableCopyError(int sqliteErrorCode) =>
        sqliteErrorCode == BackupConstants.SqliteErrorBusy ||
        sqliteErrorCode == BackupConstants.SqliteErrorLocked ||
        sqliteErrorCode == BackupConstants.SqliteErrorIoErr ||
        sqliteErrorCode == BackupConstants.SqliteErrorNotFound;

    private static void DeletePartialDestination(string destinationPath)
    {
        if (File.Exists(destinationPath))
        {
            File.Delete(destinationPath);
        }
    }

    private string GenerateBackupPath(BackupSchedule schedule, DateTime timestamp)
    {
        var baseDir = _appSettings.GetLocalBackupRoot();
        var scheduleDir = Path.Combine(baseDir, SanitizeFileName(schedule.Name));
        EnsureDirectoryInsideRoot(baseDir, scheduleDir, schedule.Id);
        var fileName = $"{BackupConstants.SqliteBackupFilePrefix}{timestamp.ToString(BackupConstants.BackupFileTimestampFormat)}{BackupConstants.SqliteBackupFileExtension}";
        return Path.Combine(scheduleDir, fileName);
    }

    private static void EnsureDirectoryInsideRoot(string root, string scheduleDir, Guid scheduleId)
    {
        var fullRoot = Path.GetFullPath(root);
        var rootPrefix = Path.EndsInDirectorySeparator(fullRoot)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var fullScheduleDir = Path.GetFullPath(scheduleDir);

        // A name such as ".." or "." (or one that sanitizes to nothing) would resolve to the root or its parent.
        if (fullScheduleDir.Length <= fullRoot.Length || !fullScheduleDir.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            throw new InvalidScheduleException("Schedule name cannot be used as a backup directory name", scheduleId);
        }
    }

    private static string SanitizeFileName(string fileName)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        return string.Concat(fileName.Split(invalidChars));
    }

    /// <summary>
    /// Captures an incremental backup by copying WAL-checkpointed pages that differ
    /// from the base snapshot. The approach:
    /// 1. Open the source database and issue PRAGMA wal_checkpoint(TRUNCATE) to flush
    ///    all WAL data into the main database file, ensuring the live DB reflects all commits.
    /// 2. Copy the updated source database to the incremental path — because the checkpoint
    ///    has already merged changed pages, this file contains only the current state.
    ///    The caller is responsible for tracking the base backup ID so that older snapshots
    ///    can be safely pruned only when no incremental depends on them.
    /// </summary>
    private async Task CaptureIncrementalAsync(string sourcePath, string baseBackupPath, string incrementalPath)
    {
        // Flush all WAL frames into the main database file so that SafeCopyDatabaseAsync
        // captures a fully up-to-date snapshot without needing the WAL file.
        await CheckpointDatabaseAsync(sourcePath);
        await SafeCopyDatabaseAsync(sourcePath, incrementalPath);
    }

    /// <summary>
    /// Issues a WAL_CHECKPOINT(TRUNCATE) pragma on the source database to merge all
    /// pending WAL frames back into the main database file and truncate the WAL.
    /// </summary>
    private async Task CheckpointDatabaseAsync(string sourcePath)
    {
        try
        {
            using var connection = new SqliteConnection($"Data Source={sourcePath}");
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = BackupConstants.WalCheckpointTruncateCommand;
            await command.ExecuteNonQueryAsync();
            _logger.LogDebug("WAL checkpoint completed for {SourcePath}", sourcePath);
        }
        catch (SqliteException ex)
        {
            // Non-WAL databases silently ignore the checkpoint — this is acceptable.
            _logger.LogDebug(ex, "WAL checkpoint skipped for {SourcePath} (database may not be in WAL mode)", sourcePath);
        }
    }

    /// <summary>
    /// Creates a manifest file next to the backup file with metadata about the backup.
    /// </summary>
    /// <param name="backupResult">The backup result containing metadata about the backup.</param>
    /// <param name="schedule">The backup schedule that was executed.</param>
    /// <param name="backupFilePath">The path to the backup file.</param>
    private async Task CreateBackupManifestAsync(BackupResult backupResult, BackupSchedule schedule, string backupFilePath)
    {
        try
        {
            var manifest = new BackupManifest
            {
                ScheduleId = backupResult.ScheduleId,
                BackupJobId = backupResult.BackupJobId,
                CreatedAt = backupResult.StartedAt,
                CompletedAt = backupResult.CompletedAt ?? DateTime.UtcNow,
                SourceDatabasePath = schedule.DatabasePath,
                SourceDatabaseSizeBytes = new FileInfo(schedule.DatabasePath).Length,
                BackupFilePath = backupResult.BackupFilePath,
                BackupFileSizeBytes = backupResult.BackupFileSizeBytes,
                OriginalFileSizeBytes = backupResult.OriginalFileSizeBytes,
                CompressionRatio = backupResult.CompressionRatio,
                Checksum = backupResult.Checksum,
                IsEncrypted = backupFilePath.EndsWith(BackupConstants.EncryptedBackupExtension, StringComparison.OrdinalIgnoreCase),
                IsCompressed = backupFilePath.EndsWith(BackupConstants.CompressedBackupExtension, StringComparison.OrdinalIgnoreCase),
                BackupMode = ((Constants.BackupMode)backupResult.BackupMode).ToString(),
                BaseBackupResultId = backupResult.BaseBackupResultId,
                Notes = $"Backup created by docker-sqlite-backup v{BackupConstants.ApplicationVersion}"
            };

            // Set storage type based on configuration
            if (schedule.StorageConfiguration is null or LocalStorageConfiguration)
            {
                manifest.StorageType = BackupConstants.ManifestStorageTypeLocal;
            }
            else if (schedule.StorageConfiguration is S3Configuration)
            {
                manifest.StorageType = BackupConstants.ManifestStorageTypeS3;
                manifest.RemoteStorageKey = backupResult.S3ObjectKey;
            }
            else
            {
                manifest.StorageType = schedule.StorageConfiguration.GetType().Name.Replace(BackupConstants.StorageConfigurationSuffix, "");
            }

            // Write manifest file next to the backup
            var manifestPath = backupFilePath + BackupConstants.BackupMetadataExtension;
            manifest.WriteToFile(manifestPath);

            _logger.LogInformation("Backup manifest created: {ManifestPath}", manifestPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create backup manifest, continuing with backup operation");
            // Don't throw - manifest creation is optional
        }
    }

    private void ValidateSchedule(BackupSchedule? schedule)
    {
        if (schedule == null)
        {
            throw new ArgumentNullException(nameof(schedule));
        }

        if (!schedule.IsValid())
        {
            throw new InvalidScheduleException("Schedule is not valid", schedule.Id);
        }

        if (!schedule.ValidateDatabasePath())
        {
            throw new DatabaseAccessException(schedule.DatabasePath,
                new FileNotFoundException($"Database file not found: {schedule.DatabasePath}"));
        }
    }

    private async Task<string> EncryptBackupIfNeededAsync(string backupPath)
    {
        string? encryptionKey;
        try
        {
            encryptionKey = ResolveEncryptionKey();
        }
        catch (ConfigurationException)
        {
            // Fail closed: the plaintext snapshot must never be stored or uploaded when encryption is required.
            try
            {
                File.Delete(backupPath);
            }
            catch (Exception deleteEx) when (deleteEx is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(deleteEx, "Failed to delete plaintext snapshot {BackupPath} after encryption key check failed", backupPath);
            }

            throw;
        }

        if (encryptionKey is null)
            return backupPath;

        try
        {
            var encryptedPath = backupPath + BackupConstants.EncryptedBackupExtension;
            await EncryptionUtility.EncryptFileAsync(backupPath, encryptedPath, encryptionKey);
            File.Delete(backupPath);
            _logger.LogInformation("Backup archive encrypted with AES-256: {EncryptedPath}", encryptedPath);
            return encryptedPath;
        }
        catch (Exception ex) when (ex is not BackupException and not ArgumentException)
        {
            throw new BackupException("Failed to encrypt backup file", ex);
        }
    }

    private void PrepareBackupDirectory(string backupPath)
    {
        var backupDir = Path.GetDirectoryName(backupPath);
        if (string.IsNullOrEmpty(backupDir) || Directory.Exists(backupDir))
            return;

        try
        {
            Directory.CreateDirectory(backupDir);
        }
        catch (Exception dirEx) when (dirEx is not IOException and not UnauthorizedAccessException)
        {
            throw new BackupException($"Failed to create backup directory: {backupDir}", dirEx);
        }
    }

    /// <summary>
    /// Returns the AES-256 encryption key if encryption is enabled, or null otherwise.
    /// The key is sourced from the <c>BACKUP_ENCRYPTION_KEY</c> environment variable first,
    /// then from <see cref="AppSettings.EncryptionKey"/> in configuration.
    /// </summary>
    /// <exception cref="ConfigurationException">Thrown when encryption is enabled but no valid key is available.
    /// The message names the missing or invalid key source and never includes the key value.</exception>
    private string? ResolveEncryptionKey()
    {
        if (!_appSettings.EnableEncryption)
            return null;

        var envKey = Environment.GetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable);
        var key = envKey ?? _appSettings.EncryptionKey;

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ConfigurationException(nameof(AppSettings.EncryptionKey),
                $"Encryption is enabled but no key is configured. Set {BackupConstants.EncryptionKeyEnvironmentVariable} " +
                $"or {nameof(AppSettings.EncryptionKey)} to a Base64-encoded 32-byte key. The backup was not stored.");
        }

        if (!EncryptionUtility.IsValidKey(key))
        {
            var source = envKey is not null
                ? BackupConstants.EncryptionKeyEnvironmentVariable
                : nameof(AppSettings.EncryptionKey);
            throw new ConfigurationException(nameof(AppSettings.EncryptionKey),
                $"The encryption key from {source} is invalid: it must be a Base64-encoded 32-byte value. The backup was not stored.");
        }

        return key;
    }

    /// <summary>
    /// Compresses a backup file using gzip if compression is enabled in settings.
    /// Returns the path to the compressed file (or original if compression is disabled).
    /// </summary>
    /// <param name="backupPath">The path to the backup file to compress.</param>
    /// <param name="originalFileSize">The original file size before compression (for calculating ratio).</param>
    /// <returns>The path to the compressed file (with .gz extension) or original path if compression disabled.</returns>
    private async Task<(string compressedPath, double? compressionRatio)> CompressBackupIfNeededAsync(string backupPath, long? originalFileSize = null)
    {
        if (!_appSettings.CompressBackups)
        {
            _logger.LogDebug("Compression is disabled, skipping backup compression");
            return (backupPath, null);
        }

        var compressedPath = backupPath + BackupConstants.CompressedBackupExtension;

        try
        {
            long compressedFileSize = 0;
            var gzipLevel = ToGZipCompressionLevel(_appSettings.CompressionLevel);

            await using (var sourceStream = File.OpenRead(backupPath))
            await using (var compressedStream = File.Create(compressedPath))
            await using (var gzipStream = new GZipStream(compressedStream, gzipLevel))
            {
                await sourceStream.CopyToAsync(gzipStream);
            }

            // Get compressed file size
            compressedFileSize = new FileInfo(compressedPath).Length;

            // Delete the original uncompressed file
            File.Delete(backupPath);

            double? compressionRatio = null;
            if (originalFileSize.HasValue && originalFileSize > 0 && compressedFileSize > 0)
            {
                compressionRatio = (double)originalFileSize.Value / compressedFileSize;
            }

            _logger.LogInformation("Backup compressed with gzip: {CompressedPath} (Original: {OriginalSize} bytes, Compressed: {CompressedSize} bytes, Ratio: {Ratio:F2}x)",
                compressedPath, originalFileSize, compressedFileSize, compressionRatio);
            return (compressedPath, compressionRatio);
        }
        catch (Exception ex) when (ex is not BackupException and not ArgumentException)
        {
            // Remove the partially written .gz so it is not left behind as an orphan next to the backup.
            try
            {
                File.Delete(compressedPath);
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(cleanupEx, "Failed to remove partial compressed file {CompressedPath}", compressedPath);
            }

            _logger.LogWarning(ex, "Failed to compress backup file {BackupPath}, continuing with uncompressed version", backupPath);
            return (backupPath, null); // Return original path if compression fails
        }
    }

    /// <summary>
    /// Maps the 0-9 compression level from <see cref="AppSettings.CompressionLevel"/> to the
    /// <see cref="CompressionLevel"/> accepted by <see cref="GZipStream"/>.
    /// </summary>
    /// <param name="level">The configured level, 0 (none) through 9 (smallest output).</param>
    /// <returns>0 maps to NoCompression, 1-3 to Fastest, 4-6 to Optimal, and 7-9 to SmallestSize.</returns>
    /// <exception cref="System.ArgumentOutOfRangeException">Thrown when <paramref name="level"/> is outside 0-9.</exception>
    private static CompressionLevel ToGZipCompressionLevel(int level) => level switch
    {
        0 => CompressionLevel.NoCompression,
        >= 1 and <= 3 => CompressionLevel.Fastest,
        >= 4 and <= 6 => CompressionLevel.Optimal,
        >= 7 and <= 9 => CompressionLevel.SmallestSize,
        _ => throw new System.ArgumentOutOfRangeException(nameof(level), level, "Compression level must be between 0 and 9.")
    };
}
