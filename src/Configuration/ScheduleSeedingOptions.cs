#nullable enable
// Author: Vladyslav Zaiets

namespace DockerSqliteBackup.Configuration;

/// <summary>
/// Schedules declared in configuration that are created or updated at startup.
/// Bound from the <c>Schedules</c> section. Schedules that exist in the database but are not listed here are left untouched.
/// </summary>
public sealed class ScheduleSeedingOptions
{
    /// <summary>
    /// Configuration key of the schedule array. Environment variables use the same path, for example
    /// <c>BACKUP_Schedules__0__Name</c>.
    /// </summary>
    public const string SectionName = "Schedules";

    /// <summary>
    /// The schedules to seed, in configuration order. An empty array means nothing is created or updated.
    /// </summary>
    public ScheduleSeedingItem[] Schedules { get; set; } = [];
}
