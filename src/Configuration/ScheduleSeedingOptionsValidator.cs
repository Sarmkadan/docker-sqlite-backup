#nullable enable
// Author: Vladyslav Zaiets

using DockerSqliteBackup.Services;
using Microsoft.Extensions.Options;

namespace DockerSqliteBackup.Configuration;

/// <summary>
/// Validates the <see cref="ScheduleSeedingOptions"/> bound from the <c>Schedules</c> configuration section.
/// Names must be non-blank and unique (case-insensitively), database paths must be non-blank, cron expressions must
/// parse per <see cref="IScheduleService.ValidateCronExpression"/>, and the effective retention and count values
/// (item value or <see cref="AppSettings"/> default) must be within the ranges that schedules and rotation policies accept.
/// Runs at host startup, so an invalid entry fails fast with an <see cref="OptionsValidationException"/> naming the entry.
/// </summary>
public sealed class ScheduleSeedingOptionsValidator : IValidateOptions<ScheduleSeedingOptions>
{
    private const int MaxRetentionDays = 3650;

    private readonly IScheduleService _scheduleService;
    private readonly AppSettings _appSettings;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScheduleSeedingOptionsValidator"/> class.
    /// </summary>
    /// <param name="scheduleService">Used to check cron expressions.</param>
    /// <param name="appSettings">Source of the default retention and backup-count values.</param>
    public ScheduleSeedingOptionsValidator(IScheduleService scheduleService, AppSettings appSettings)
    {
        ArgumentNullException.ThrowIfNull(scheduleService);
        ArgumentNullException.ThrowIfNull(appSettings);

        _scheduleService = scheduleService;
        _appSettings = appSettings;
    }

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, ScheduleSeedingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        var seenNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var section = ScheduleSeedingOptions.SectionName;

        for (var index = 0; index < options.Schedules.Length; index++)
        {
            var item = options.Schedules[index];
            var entry = $"{section}[{index}]";

            if (string.IsNullOrWhiteSpace(item.Name))
            {
                failures.Add($"{entry}.Name cannot be null or whitespace.");
            }
            else if (seenNames.TryGetValue(item.Name, out var firstIndex))
            {
                failures.Add($"{entry}.Name '{item.Name}' duplicates {section}[{firstIndex}].Name; schedule names must be unique (case-insensitive).");
            }
            else
            {
                seenNames[item.Name] = index;
            }

            if (string.IsNullOrWhiteSpace(item.DatabasePath))
            {
                failures.Add($"{entry}.DatabasePath cannot be null or whitespace.");
            }

            if (string.IsNullOrWhiteSpace(item.CronExpression))
            {
                failures.Add($"{entry}.CronExpression cannot be null or whitespace.");
            }
            else if (!_scheduleService.ValidateCronExpression(item.CronExpression))
            {
                failures.Add($"{entry}.CronExpression '{item.CronExpression}' is not a valid cron expression.");
            }

            var retentionDays = item.RetentionDays ?? _appSettings.RetentionDays;
            if (retentionDays is < 1 or > MaxRetentionDays)
            {
                failures.Add(
                    $"{entry}.RetentionDays must be between 1 and {MaxRetentionDays}, but was {retentionDays}.");
            }

            var maxBackupCount = item.MaxBackupCount ?? _appSettings.MaxBackupCount;
            if (maxBackupCount < 1)
            {
                failures.Add($"{entry}.MaxBackupCount must be at least 1, but was {maxBackupCount}.");
            }
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
