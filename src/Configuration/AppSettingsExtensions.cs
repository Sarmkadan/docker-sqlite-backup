#nullable enable

using System;
using System.IO;
using System.Linq;
using DockerSqliteBackup.Constants;

namespace DockerSqliteBackup.Configuration;

/// <summary>
/// Extension methods for <see cref="AppSettings"/> that provide convenient functionality
/// for common operations like validation, configuration checks, and default value handling.
/// </summary>
public static class AppSettingsExtensions
{
    /// <summary>
    /// Determines whether backup verification is enabled based on the setting and provided override.
    /// </summary>
    /// <param name="settings">The application settings. Cannot be <see langword="null"/>.</param>
    /// <param name="overrideValue">Optional override value. If provided, this value takes precedence.</param>
    /// <returns>True if verification should be enabled; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="settings"/> is <see langword="null"/>.</exception>
    public static bool IsVerificationEnabled(this AppSettings settings, bool? overrideValue = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return overrideValue ?? settings.EnableVerificationByDefault;
    }

    /// <summary>
    /// Determines whether S3 storage is enabled based on the setting and provided override.
    /// </summary>
    /// <param name="settings">The application settings. Cannot be <see langword="null"/>.</param>
    /// <param name="overrideValue">Optional override value. If provided, this value takes precedence.</param>
    /// <returns>True if S3 storage should be enabled; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="settings"/> is <see langword="null"/>.</exception>
    public static bool IsS3StorageEnabled(this AppSettings settings, bool? overrideValue = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return overrideValue ?? settings.EnableS3StorageByDefault;
    }

    /// <summary>
    /// Gets the notification emails as a comma-separated string.
    /// </summary>
    /// <param name="settings">The application settings. Cannot be <see langword="null"/>.</param>
    /// <returns>A comma-separated string of notification emails, or <see langword="null"/> if no emails are configured.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="settings"/> is <see langword="null"/>.</exception>
    public static string? GetNotificationEmailsAsString(this AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.NotificationEmails?.Length > 0
            ? string.Join(", ", settings.NotificationEmails)
            : null;
    }

    /// <summary>
    /// Determines whether encryption is properly configured.
    /// </summary>
    /// <param name="settings">The application settings. Cannot be <see langword="null"/>.</param>
    /// <returns>True if encryption is enabled and a key is provided; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="settings"/> is <see langword="null"/>.</exception>
    public static bool IsEncryptionConfigured(this AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.EnableEncryption && !string.IsNullOrWhiteSpace(settings.EncryptionKey);
    }

    /// <summary>
    /// Gets the effective compression setting, considering the default and any override.
    /// </summary>
    /// <param name="settings">The application settings. Cannot be <see langword="null"/>.</param>
    /// <param name="overrideValue">Optional override value. If provided, this value takes precedence.</param>
    /// <returns>True if compression should be enabled; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="settings"/> is <see langword="null"/>.</exception>
    public static bool ShouldCompressBackups(this AppSettings settings, bool? overrideValue = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return overrideValue ?? settings.CompressBackups;
    }

    /// <summary>
    /// Calculates the cutoff instant before which backups are considered outside the configured retention window.
    /// </summary>
    /// <param name="settings">The application settings. Cannot be <see langword="null"/>.</param>
    /// <param name="nowUtc">The reference point in UTC. Backups created before the returned value are past retention.</param>
    /// <returns>The UTC instant <see cref="AppSettings.RetentionDays"/> before <paramref name="nowUtc"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="settings"/> is <see langword="null"/>.</exception>
    public static DateTime GetRetentionCutoffUtc(this AppSettings settings, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return nowUtc.AddDays(-settings.RetentionDays);
    }

    /// <summary>
    /// Resolves the root directory for local backups from <see cref="AppSettings.LocalStoragePath"/>.
    /// </summary>
    /// <param name="settings">The application settings. Cannot be <see langword="null"/>.</param>
    /// <returns>
    /// The path as configured when it is absolute. A relative path is combined with <see cref="AppContext.BaseDirectory"/>,
    /// so the default <c>backups</c> resolves to <c>&lt;AppContext.BaseDirectory&gt;/backups</c>.
    /// A null or whitespace value falls back to <c>backups</c>. The directory is not created.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="settings"/> is <see langword="null"/>.</exception>
    public static string GetLocalBackupRoot(this AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var configured = string.IsNullOrWhiteSpace(settings.LocalStoragePath)
            ? BackupConstants.BackupsDirectoryName
            : settings.LocalStoragePath;

        return Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(AppContext.BaseDirectory, configured);
    }

    /// <summary>
    /// Validates that the AppSettings object has all required values properly configured.
    /// </summary>
    /// <param name="settings">The application settings to validate. Cannot be <see langword="null"/>.</param>
    /// <param name="throwOnError">Whether to throw an exception if validation fails.</param>
    /// <returns>True if all validations pass; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="settings"/> is <see langword="null"/>.</exception>
    /// <exception cref="Exceptions.InvalidConfigurationException">Thrown if validation fails and <paramref name="throwOnError"/> is true.</exception>
    public static bool Validate(this AppSettings settings, bool throwOnError = false)
    {
        ArgumentNullException.ThrowIfNull(settings);

        bool isValid = true;

        // Validate encryption configuration if enabled
        if (settings.EnableEncryption && string.IsNullOrWhiteSpace(settings.EncryptionKey))
        {
            isValid = false;
            if (throwOnError)
            {
                throw new Exceptions.InvalidConfigurationException(
                    nameof(AppSettings.EncryptionKey),
                    "Encryption is enabled but no EncryptionKey is provided. Either set EnableEncryption to false or provide a valid EncryptionKey.");
            }
        }

        // Validate notification emails array
        if (settings.NotificationEmails == null)
        {
            isValid = false;
            if (throwOnError)
            {
                throw new Exceptions.InvalidConfigurationException(
                    nameof(AppSettings.NotificationEmails),
                    "NotificationEmails cannot be null.");
            }
        }

        return isValid;
    }
}