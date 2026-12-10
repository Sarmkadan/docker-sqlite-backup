#nullable enable
// Author: Vladyslav Zaiets

using System.IO.Compression;
using System.Security.Cryptography;
using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Events;
using DockerSqliteBackup.Exceptions;
using DockerSqliteBackup.Utilities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

using ArgumentNullException = DockerSqliteBackup.Exceptions.ArgumentNullException;
using ArgumentException = DockerSqliteBackup.Exceptions.ArgumentException;

namespace DockerSqliteBackup.Services;

/// <summary>
/// Service for verifying backup integrity and restoration.
/// </summary>
public sealed class VerificationService : IVerificationService
{
    // Temporary restore layout
    private const string TempDirectoryPrefix = "sqlite-verify-";
    private const string RestoreCheckFileName = "restore-check.sqlite";

    // SQLite statements and connection options
    private const string ReadOnlyConnectionOptions = "Mode=ReadOnly;";
    private const string IntegrityCheckCommandText = "PRAGMA integrity_check";
    private const string IntegrityCheckPassedResult = "ok";
    private const string ListTablesCommandText = "SELECT name FROM sqlite_master WHERE type='table'";
    private const string CountRowsCommandPrefix = "SELECT COUNT(*) FROM \"";
    private const string CountRowsCommandSuffix = "\"";

    // Verification outcome messages
    private const string VerificationSuccessMessage = "Backup verification successful";
    private const string VerificationFailedMessagePrefix = "Verification failed: ";
    private const string ChecksumMismatchMessagePrefix = "Checksum mismatch for backup file: ";
    private const string IntegrityCheckFailedMessage = "Database integrity check failed";
    private const string IntegrityCheckNotPerformedMessage = "Failed to perform database integrity check";
    private const string DatabaseFileNotFoundMessage = "Database file not found for integrity check";
    private const string DatabasePathWhitespaceMessage = "Database path cannot be null or whitespace.";
    private const string EncryptionKeyMissingMessage =
        "Backup file is encrypted but no valid decryption key is configured. " +
        "Set BACKUP_ENCRYPTION_KEY or AppSettings__EncryptionKey.";

    private readonly IBackupRepository _repository;
    private readonly AppSettings _appSettings;
    private readonly ILogger<VerificationService> _logger;
    private readonly IBackupEventPublisher? _eventPublisher;

    /// <summary>
    /// Initializes a new instance of the <see cref="VerificationService"/> class.
    /// </summary>
    /// <param name="repository">The backup repository.</param>
    /// <param name="appSettings">The application settings.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="eventPublisher">The event publisher (optional).</param>
    public VerificationService(
        IBackupRepository repository,
        AppSettings appSettings,
        ILogger<VerificationService> logger,
        IBackupEventPublisher? eventPublisher = null)
    {
        System.ArgumentNullException.ThrowIfNull(repository);
        System.ArgumentNullException.ThrowIfNull(appSettings);
        System.ArgumentNullException.ThrowIfNull(logger);

        _repository = repository;
        _appSettings = appSettings;
        _logger = logger;
        _eventPublisher = eventPublisher;
    }

    /// <summary>
    /// Verifies a backup by attempting to restore and validate the database.
    /// </summary>
    /// <param name="backup">The backup result to verify.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the verification operation. Returns the verification result.</returns>
    public async Task<RestoreVerification> VerifyBackupAsync(BackupResult backup, CancellationToken cancellationToken = default)
    {
        System.ArgumentNullException.ThrowIfNull(backup);

        var verification = new RestoreVerification
        {
            BackupResultId = backup.Id,
            StartedAt = DateTime.UtcNow
        };

        try
        {
            _logger.LogInformation("Starting verification for backup {BackupId}", backup.Id);

            // Verify checksum first
            if (!await VerifyChecksumAsync(backup.BackupFilePath, backup.Checksum))
            {
                throw new BackupCorruptedException(
                    $"{ChecksumMismatchMessagePrefix}{backup.BackupFilePath}",
                    backup.Id);
            }

            // Restore to temporary location; any non-cancellation failure is classified as a restore failure
            cancellationToken.ThrowIfCancellationRequested();
            string tempPath;
            try
            {
                tempPath = await RestoreToTemporaryAsync(backup);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new RestoreVerificationFailedException(ex.Message, backup.Id, null, ex);
            }
            verification.TemporaryDirectory = Path.GetDirectoryName(tempPath) ?? string.Empty;

            // Perform integrity check; any non-cancellation failure is classified as an integrity check failure
            cancellationToken.ThrowIfCancellationRequested();
            (bool isValid, string? errors) integrityResult;
            try
            {
                integrityResult = await PerformIntegrityCheckAsync(tempPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IntegrityCheckFailedException(ex.Message, backup.Id, null, ex);
            }
            var (isValid, errors) = integrityResult;
            verification.IntegrityCheckPassed = isValid;
            verification.IntegrityCheckErrors = errors;

            if (!isValid)
            {
                throw new IntegrityCheckFailedException(
                    IntegrityCheckFailedMessage,
                    backup.Id,
                    errors);
            }

            // Get database statistics
            cancellationToken.ThrowIfCancellationRequested();
            var fileInfo = new FileInfo(tempPath);
            verification.DatabaseSizeBytes = fileInfo.Length;
            verification.RecordCount = await CountRecordsAsync(tempPath);

            verification.MarkCompleted(true, VerificationSuccessMessage);
            _logger.LogInformation("Backup verification completed successfully for {BackupId}", backup.Id);

            // Events are published without the caller's token so a cancellation after the outcome is known
            // cannot skip the event or the verification row that is saved below.
            if (_eventPublisher is not null)
            {
                await _eventPublisher.PublishAsync(
                    new RestoreVerificationCompletedEvent
                    {
                        BackupResultId = backup.Id,
                        IsValid = true,
                        ValidationMessage = verification.StatusMessage
                    },
                    CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backup verification failed for {BackupId}", backup.Id);
            verification.MarkCompleted(false, $"{VerificationFailedMessagePrefix}{ex.Message}");
            verification.ErrorMessage = ex.Message;

            if (_eventPublisher is not null)
            {
                var failureStage = ex switch
                {
                    IntegrityCheckFailedException => RestoreVerificationFailureStage.IntegrityCheckFailed,
                    RestoreVerificationFailedException => RestoreVerificationFailureStage.RestoreFailed,
                    BackupCorruptedException => RestoreVerificationFailureStage.ChecksumMismatch,
                    _ => RestoreVerificationFailureStage.Unknown
                };

                await _eventPublisher.PublishAsync(
                    new RestoreVerificationFailedEvent
                    {
                        BackupResultId = backup.Id,
                        FailureStage = failureStage,
                        ExceptionMessage = ex.Message
                    },
                    CancellationToken.None);
            }
        }
        finally
        {
            // Clean up temporary files
            try
            {
                if (!string.IsNullOrEmpty(verification.TemporaryDirectory) && Directory.Exists(verification.TemporaryDirectory))
                {
                    // Release pooled connections so the restored file is not held open (required on Windows).
                    SqliteConnection.ClearAllPools();
                    await CleanupTemporaryFilesAsync(verification.TemporaryDirectory);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup temporary files for verification {VerificationId}",
                    verification.Id);
            }
        }

        await _repository.SaveRestoreVerificationAsync(verification);
        return verification;
    }

    /// <summary>
    /// Gets the verification history for a backup.
    /// </summary>
    public async Task<IEnumerable<RestoreVerification>> GetVerificationHistoryAsync(Guid backupResultId)
    {
        return await _repository.GetVerificationHistoryAsync(backupResultId);
    }

    /// <summary>
    /// Performs an integrity check on a SQLite database file.
    /// </summary>
    /// <param name="databasePath">The path to the database file to check.</param>
    /// <returns>A tuple indicating if the database is valid and any error messages.</returns>
    /// <exception cref="ArgumentNullException">Thrown when databasePath is null.</exception>
    /// <exception cref="ArgumentException">Thrown when databasePath is empty or invalid.</exception>
    public async Task<(bool IsValid, string? Errors)> PerformIntegrityCheckAsync(string databasePath)
    {
        if (databasePath == null)
        {
            throw new ArgumentNullException(nameof(databasePath));
        }

        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException(nameof(databasePath), DatabasePathWhitespaceMessage);
        }

        if (!File.Exists(databasePath))
        {
            throw new FileNotFoundException(DatabaseFileNotFoundMessage, databasePath);
        }

        try
        {
            var connectionString = $"Data Source={databasePath};{ReadOnlyConnectionOptions}";
            using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();

            using var command = connection.CreateCommand();
            command.CommandText = IntegrityCheckCommandText;
            var result = (string?)await command.ExecuteScalarAsync();

            return result == IntegrityCheckPassedResult ? (true, null) : (false, result);
        }
        catch (Exception ex) when (ex is not SqliteException and not IOException and not UnauthorizedAccessException)
        {
            throw new VerificationException(IntegrityCheckNotPerformedMessage, ex);
        }
    }

    /// <summary>
    /// Verifies the checksum of a backup file.
    /// </summary>
    public async Task<bool> VerifyChecksumAsync(string filePath, string expectedChecksum)
    {
        if (string.IsNullOrEmpty(expectedChecksum))
        {
            _logger.LogWarning("No expected checksum provided for verification of {FilePath}", filePath);
            return true;
        }

        using var sha256 = SHA256.Create();
        await using var stream = File.OpenRead(filePath);
        var hash = await sha256.ComputeHashAsync(stream);
        var calculatedChecksum = Convert.ToHexStringLower(hash);

        return calculatedChecksum.Equals(expectedChecksum, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Restores a backup to a temporary location for verification.
    /// Trailing <c>.enc</c> (AES-256 decryption) and <c>.gz</c> (gzip decompression) extensions are
    /// peeled off one at a time, in whichever order they appear, so <c>.sqlite.enc.gz</c> and
    /// <c>.sqlite.gz.enc</c> both restore to a plain SQLite file. Intermediate files are written
    /// inside the same temporary directory and removed once the next layer is produced.
    /// </summary>
    /// <exception cref="VerificationException">Thrown when a layer is encrypted and no valid key is configured.</exception>
    public async Task<string> RestoreToTemporaryAsync(BackupResult backup)
    {
        System.ArgumentNullException.ThrowIfNull(backup);

        var tempDir = Path.Combine(Path.GetTempPath(), $"{TempDirectoryPrefix}{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);

        var tempDbPath = Path.Combine(tempDir, RestoreCheckFileName);

        // logicalPath is the original name with peeled extensions removed; it decides the next layer.
        // currentPath is the file that currently holds the bytes of the next layer.
        var logicalPath = backup.BackupFilePath;
        var currentPath = backup.BackupFilePath;
        var layerIndex = 0;

        while (true)
        {
            string nextPath;

            if (logicalPath.EndsWith(BackupConstants.EncryptedBackupExtension, StringComparison.OrdinalIgnoreCase))
            {
                var encryptionKey = Environment.GetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable)
                                    ?? _appSettings.EncryptionKey;

                if (string.IsNullOrWhiteSpace(encryptionKey) || !EncryptionUtility.IsValidKey(encryptionKey))
                {
                    throw new VerificationException(EncryptionKeyMissingMessage, backup.Id);
                }

                nextPath = Path.Combine(tempDir, $"layer-{layerIndex++}.bin");
                _logger.LogInformation("Decrypting encrypted backup for verification: {FilePath}", backup.BackupFilePath);
                await EncryptionUtility.DecryptFileAsync(currentPath, nextPath, encryptionKey);
                logicalPath = logicalPath[..^BackupConstants.EncryptedBackupExtension.Length];
            }
            else if (logicalPath.EndsWith(BackupConstants.CompressedBackupExtension, StringComparison.OrdinalIgnoreCase))
            {
                nextPath = Path.Combine(tempDir, $"layer-{layerIndex++}.bin");
                _logger.LogInformation("Decompressing gzip backup for verification: {FilePath}", backup.BackupFilePath);
                await using (var compressedStream = File.OpenRead(currentPath))
                await using (var gzipStream = new GZipStream(compressedStream, CompressionMode.Decompress))
                await using (var outputStream = File.Create(nextPath))
                {
                    await gzipStream.CopyToAsync(outputStream);
                }
                logicalPath = logicalPath[..^BackupConstants.CompressedBackupExtension.Length];
            }
            else
            {
                break;
            }

            // Never delete the original backup file; only intermediate layers are removed.
            if (currentPath != backup.BackupFilePath)
            {
                File.Delete(currentPath);
            }

            currentPath = nextPath;
        }

        if (currentPath == backup.BackupFilePath)
        {
            await Task.Run(() => File.Copy(backup.BackupFilePath, tempDbPath, overwrite: true));
        }
        else
        {
            File.Move(currentPath, tempDbPath, overwrite: true);
        }

        return tempDbPath;
    }

    /// <summary>
    /// Cleans up temporary files from verification attempts.
    /// </summary>
    public async Task CleanupTemporaryFilesAsync(string tempDirectory)
    {
        System.ArgumentNullException.ThrowIfNull(tempDirectory);

        await Task.Run(() =>
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        });
    }

    /// <summary>
    /// Counts the number of records in all tables in a database.
    /// </summary>
    private async Task<long> CountRecordsAsync(string databasePath)
    {
        try
        {
            var connectionString = $"Data Source={databasePath};{ReadOnlyConnectionOptions}";
            using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();

            long totalRecords = 0;

            using var command = connection.CreateCommand();
            command.CommandText = ListTablesCommandText;
            using var reader = await command.ExecuteReaderAsync();

            var tableNames = new List<string>();
            while (await reader.ReadAsync())
            {
                tableNames.Add(reader.GetString(0));
            }

            foreach (var tableName in tableNames)
            {
                using var countCommand = connection.CreateCommand();
                countCommand.CommandText = $"{CountRowsCommandPrefix}{tableName}{CountRowsCommandSuffix}";
                var count = (long?)await countCommand.ExecuteScalarAsync() ?? 0;
                totalRecords += count;
            }

            return totalRecords;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to count records in database {DatabasePath}", databasePath);
            return 0;
        }
    }
}
