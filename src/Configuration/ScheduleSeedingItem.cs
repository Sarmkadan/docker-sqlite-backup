#nullable enable
// Author: Vladyslav Zaiets

namespace DockerSqliteBackup.Configuration;

/// <summary>
/// One entry of the <c>Schedules</c> configuration array.
/// </summary>
public sealed class ScheduleSeedingItem
{
    /// <summary>
    /// Key that identifies the schedule across restarts. Matched case-insensitively against existing schedules and
    /// required to be unique within the array. It is also the backup subdirectory name, so it must be a valid directory name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Path to the SQLite file to back up. Written to the schedule on every startup, so changing it here changes the
    /// source of an existing schedule. The file does not have to exist at startup; a missing file fails the backup run.
    /// </summary>
    public string DatabasePath { get; set; } = string.Empty;

    /// <summary>
    /// Five-field cron expression that decides when the backup runs. Checked at startup; a different value replaces
    /// the stored expression of an existing schedule.
    /// </summary>
    public string CronExpression { get; set; } = string.Empty;

    /// <summary>
    /// Whether each backup is verified after it is written. <c>null</c> uses <c>AppSettings.EnableVerificationByDefault</c>.
    /// Applied only when the schedule is created.
    /// </summary>
    public bool? VerifyAfterBackup { get; set; }

    /// <summary>
    /// Days a backup is kept, from 1 to 3650. <c>null</c> uses <c>AppSettings.RetentionDays</c>. Applied only when the
    /// schedule is created; it also sets the <c>MaxAgeDays</c> of the rotation policy saved at that time.
    /// </summary>
    public int? RetentionDays { get; set; }

    /// <summary>
    /// Maximum number of backups kept, at least 1. <c>null</c> uses <c>AppSettings.MaxBackupCount</c>. Applied only when
    /// the schedule is created; it also sets the <c>MaxBackupCount</c> of the rotation policy saved at that time.
    /// </summary>
    public int? MaxBackupCount { get; set; }
}
