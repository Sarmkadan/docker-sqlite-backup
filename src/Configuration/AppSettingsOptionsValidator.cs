#nullable enable
// Author: Vladyslav Zaiets

using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Utilities;
using Microsoft.Extensions.Options;

namespace DockerSqliteBackup.Configuration;

/// <summary>
/// Validates the startup-critical <see cref="AppSettings"/> values (schedule check interval, local backup
/// directory, gzip compression level, and encryption key when encryption is enabled). Runs when the host starts, so an invalid configuration fails fast with
/// an <see cref="OptionsValidationException"/> naming the offending property.
/// </summary>
public sealed class AppSettingsOptionsValidator : IValidateOptions<AppSettings>
{
    // S3 rejects multipart parts smaller than 5 MiB, except for the last part of an upload.
    private const int MinS3MultipartPartSizeBytes = 5 * 1024 * 1024;

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, AppSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();

        if (options.ScheduleCheckIntervalSeconds <= 0)
        {
            failures.Add(
                $"{nameof(AppSettings.ScheduleCheckIntervalSeconds)} must be a positive number of seconds, but was {options.ScheduleCheckIntervalSeconds}.");
        }

        ValidateBackupDirectory(options.LocalStoragePath, failures);

        if (options.CompressionLevel is < 0 or > 9)
        {
            failures.Add(
                $"{nameof(AppSettings.CompressionLevel)} must be between 0 and 9, but was {options.CompressionLevel}.");
        }

        ValidateEncryptionKey(options, failures);
        ValidateS3PartSize(options, failures);

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateS3PartSize(AppSettings options, List<string> failures)
    {
        // The part size is only used by streaming uploads, so it is checked only when they are enabled.
        if (!options.EnableStreamingS3Uploads || options.S3MultipartPartSizeBytes >= MinS3MultipartPartSizeBytes)
        {
            return;
        }

        failures.Add(
            $"{nameof(AppSettings.S3MultipartPartSizeBytes)} must be at least {MinS3MultipartPartSizeBytes} bytes (5 MiB) " +
            $"when {nameof(AppSettings.EnableStreamingS3Uploads)} is true, but was {options.S3MultipartPartSizeBytes}.");
    }

    private static void ValidateEncryptionKey(AppSettings options, List<string> failures)
    {
        if (!options.EnableEncryption)
        {
            return;
        }

        // Same precedence as BackupService: the environment variable wins over configuration.
        var envKey = Environment.GetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable);
        var key = envKey ?? options.EncryptionKey;

        if (string.IsNullOrWhiteSpace(key))
        {
            failures.Add(
                $"{nameof(AppSettings.EnableEncryption)} is true but no encryption key is configured. " +
                $"Set {BackupConstants.EncryptionKeyEnvironmentVariable} or {nameof(AppSettings.EncryptionKey)} to a Base64-encoded 32-byte key.");
            return;
        }

        if (!EncryptionUtility.IsValidKey(key))
        {
            var source = envKey is not null
                ? BackupConstants.EncryptionKeyEnvironmentVariable
                : nameof(AppSettings.EncryptionKey);
            failures.Add(
                $"The encryption key from {source} is invalid: it must be a Base64-encoded 32-byte value.");
        }
    }

    private static void ValidateBackupDirectory(string? directory, List<string> failures)
    {
        const string property = nameof(AppSettings.LocalStoragePath);

        if (string.IsNullOrWhiteSpace(directory))
        {
            failures.Add($"{property} cannot be null or whitespace.");
            return;
        }

        if (!Directory.Exists(directory))
        {
            failures.Add($"{property} directory does not exist: '{directory}'.");
            return;
        }

        if (!IsDirectoryWritable(directory))
        {
            failures.Add($"{property} directory is not writable: '{directory}'.");
        }
    }

    private static bool IsDirectoryWritable(string directory)
    {
        // Probe by creating a temporary file that is deleted as soon as it is closed.
        var probePath = Path.Combine(directory, $".write-probe-{Guid.NewGuid():N}");

        try
        {
            File.Create(probePath, bufferSize: 1, FileOptions.DeleteOnClose).Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
