using Xunit;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;
using Moq;
using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using FluentAssertions;

namespace DockerSqliteBackup.Tests
{
    /// <summary>
    /// Round-trip tests that exercise <see cref="BackupRepository"/> against a real SQLite file.
    /// </summary>
    public class BackupRepositoryRoundTripTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly string _connectionString;
        private readonly BackupRepository _repository;

        public BackupRepositoryRoundTripTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"repo_roundtrip_{Guid.NewGuid()}.db");
            _connectionString = $"Data Source={_dbPath};Pooling=False";
            _repository = new BackupRepository(_connectionString, new Mock<ILogger<BackupRepository>>().Object);
        }

        public void Dispose()
        {
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }

        [Fact]
        public async Task UpdateScheduleAsync_PersistsAllMappedFields()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule("Original"));

            schedule.Name = "Renamed";
            schedule.Description = "Updated description";
            schedule.DatabasePath = "/data/other.db";
            schedule.CronExpression = "30 4 * * 1-5";
            schedule.IsActive = false;
            schedule.LastBackupAt = new DateTime(2026, 3, 4, 5, 6, 7, 123, DateTimeKind.Utc);
            schedule.RetentionDays = 90;
            schedule.MaxBackupCount = 25;
            schedule.NotificationEmails = "ops@example.test,dba@example.test";
            schedule.VerifyAfterBackup = false;
            schedule.StorageType = 2;
            await _repository.UpdateScheduleAsync(schedule);

            var stored = await _repository.GetScheduleAsync(schedule.Id);

            stored.Should().NotBeNull();
            stored!.Name.Should().Be("Renamed");
            stored.Description.Should().Be("Updated description");
            stored.DatabasePath.Should().Be("/data/other.db");
            stored.CronExpression.Should().Be("30 4 * * 1-5");
            stored.IsActive.Should().BeFalse();
            stored.LastBackupAt.Should().Be(new DateTime(2026, 3, 4, 5, 6, 7, 123, DateTimeKind.Utc));
            stored.RetentionDays.Should().Be(90);
            stored.MaxBackupCount.Should().Be(25);
            stored.NotificationEmails.Should().Be("ops@example.test,dba@example.test");
            stored.VerifyAfterBackup.Should().BeFalse();
            stored.StorageType.Should().Be(2);
        }

        [Fact]
        public async Task GetActiveSchedulesAsync_ReturnsOnlyActiveSchedulesOrderedByName()
        {
            await _repository.InitializeAsync();
            await _repository.CreateScheduleAsync(CreateSchedule("Charlie", createdAt: At(1), isActive: true));
            await _repository.CreateScheduleAsync(CreateSchedule("Alpha", createdAt: At(3), isActive: false));
            await _repository.CreateScheduleAsync(CreateSchedule("Bravo", createdAt: At(2), isActive: true));

            var active = (await _repository.GetActiveSchedulesAsync()).ToList();

            active.Select(s => s.Name).Should().Equal("Bravo", "Charlie");
            active.Should().OnlyContain(s => s.IsActive);
        }

        [Fact]
        public async Task GetAllSchedulesAsync_ReturnsAllSchedulesOrderedByCreatedAtDescending()
        {
            await _repository.InitializeAsync();
            await _repository.CreateScheduleAsync(CreateSchedule("Charlie", createdAt: At(1), isActive: true));
            await _repository.CreateScheduleAsync(CreateSchedule("Alpha", createdAt: At(3), isActive: false));
            await _repository.CreateScheduleAsync(CreateSchedule("Bravo", createdAt: At(2), isActive: true));

            var all = (await _repository.GetAllSchedulesAsync()).ToList();

            all.Select(s => s.Name).Should().Equal("Alpha", "Bravo", "Charlie");
        }

        [Fact]
        public async Task CreateScheduleAsync_DuplicateName_ThrowsUniqueConstraintException()
        {
            await _repository.InitializeAsync();
            await _repository.CreateScheduleAsync(CreateSchedule("SameName"));

            var act = () => _repository.CreateScheduleAsync(CreateSchedule("SameName"));

            // SQLITE_CONSTRAINT (19) is what the UNIQUE constraint on BackupSchedules.Name raises.
            await act.Should().ThrowAsync<SqliteException>().Where(e => e.SqliteErrorCode == 19);
        }

        [Fact]
        public async Task UpdateBackupResultAsync_PersistsStatusAndVerificationFields()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule());
            var result = await _repository.CreateBackupResultAsync(CreateBackupResult(schedule.Id, At(10)));

            result.Status = (int)BackupStatus.VerifiedSuccess;
            result.IsVerified = true;
            result.VerifiedAt = new DateTime(2026, 5, 6, 7, 8, 9, 456, DateTimeKind.Utc);
            await _repository.UpdateBackupResultAsync(result);

            var stored = await _repository.GetBackupResultAsync(result.Id);

            stored.Should().NotBeNull();
            stored!.Status.Should().Be((int)BackupStatus.VerifiedSuccess);
            stored.IsVerified.Should().BeTrue();
            stored.VerifiedAt.Should().Be(new DateTime(2026, 5, 6, 7, 8, 9, 456, DateTimeKind.Utc));
        }

        [Fact]
        public async Task GetBackupHistoryAsync_FiltersByScheduleAndOrdersByStartedAtDescending()
        {
            await _repository.InitializeAsync();
            var target = await _repository.CreateScheduleAsync(CreateSchedule());
            var other = await _repository.CreateScheduleAsync(CreateSchedule());
            var oldest = await _repository.CreateBackupResultAsync(CreateBackupResult(target.Id, At(1)));
            var newest = await _repository.CreateBackupResultAsync(CreateBackupResult(target.Id, At(3)));
            var middle = await _repository.CreateBackupResultAsync(CreateBackupResult(target.Id, At(2)));
            await _repository.CreateBackupResultAsync(CreateBackupResult(other.Id, At(4)));

            var history = (await _repository.GetBackupHistoryAsync(target.Id, 10)).ToList();

            history.Select(r => r.Id).Should().Equal(newest.Id, middle.Id, oldest.Id);
            history.Should().OnlyContain(r => r.ScheduleId == target.Id);
        }

        [Fact]
        public async Task GetBackupHistoryAsync_HonoursLimit()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule());
            var newest = await _repository.CreateBackupResultAsync(CreateBackupResult(schedule.Id, At(3)));
            var middle = await _repository.CreateBackupResultAsync(CreateBackupResult(schedule.Id, At(2)));
            await _repository.CreateBackupResultAsync(CreateBackupResult(schedule.Id, At(1)));

            var history = (await _repository.GetBackupHistoryAsync(schedule.Id, 2)).ToList();

            history.Select(r => r.Id).Should().Equal(newest.Id, middle.Id);
        }

        [Fact]
        public async Task GetBackupHistoryAsync_WithFullScanLimit_ReturnsEveryResult()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule());
            for (var i = 1; i <= 3; i++)
            {
                await _repository.CreateBackupResultAsync(CreateBackupResult(schedule.Id, At(i)));
            }

            var history = await _repository.GetBackupHistoryAsync(schedule.Id, BackupConstants.FullBackupHistoryScanLimit);

            history.Should().HaveCount(3);
        }

        [Fact]
        public async Task SaveRotationPolicyAsync_InsertsThenUpdatesKeepingOriginalId()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule());
            var first = await _repository.SaveRotationPolicyAsync(new RotationPolicy { ScheduleId = schedule.Id, MaxBackupCount = 5 });

            var second = new RotationPolicy
            {
                ScheduleId = schedule.Id,
                MaxBackupCount = 12,
                MaxAgeDays = 60,
                MinimumBackupCount = 2,
                VerifyBeforeDeletion = true,
                DeleteFailedBackups = false,
                LastRotatedAt = new DateTime(2026, 7, 8, 9, 10, 11, DateTimeKind.Utc)
            };
            await _repository.SaveRotationPolicyAsync(second);

            var stored = await _repository.GetRotationPolicyAsync(schedule.Id);

            stored.Should().NotBeNull();
            stored!.Id.Should().Be(first.Id);
            stored.MaxBackupCount.Should().Be(12);
            stored.MaxAgeDays.Should().Be(60);
            stored.MinimumBackupCount.Should().Be(2);
            stored.VerifyBeforeDeletion.Should().BeTrue();
            stored.DeleteFailedBackups.Should().BeFalse();
            stored.LastRotatedAt.Should().Be(new DateTime(2026, 7, 8, 9, 10, 11, DateTimeKind.Utc));
        }

        [Fact]
        public async Task GetRotationPolicyAsync_ReturnsNull_WhenAbsent()
        {
            await _repository.InitializeAsync();

            var result = await _repository.GetRotationPolicyAsync(Guid.NewGuid());

            result.Should().BeNull();
        }

        [Fact]
        public async Task SaveRestoreVerificationAsync_RoundTripsAllFieldsNewestFirst()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule());
            var backup = await _repository.CreateBackupResultAsync(CreateBackupResult(schedule.Id, At(1)));

            var older = CreateVerification(backup.Id, At(2));
            older.IsSuccessful = false;
            older.StatusMessage = "Integrity check failed";
            older.CompletedAt = null;
            older.DurationMilliseconds = 0;
            older.RecordCount = 0;
            older.DatabaseSizeBytes = 0;
            older.IntegrityCheckPassed = false;
            older.IntegrityCheckErrors = "row 4 missing from index";
            older.TemporaryDirectory = "/tmp/verify-older";
            older.ErrorMessage = "page 7 is corrupt";
            await _repository.SaveRestoreVerificationAsync(older);

            var newer = CreateVerification(backup.Id, At(5));
            await _repository.SaveRestoreVerificationAsync(newer);

            var history = (await _repository.GetVerificationHistoryAsync(backup.Id)).ToList();

            history.Select(v => v.Id).Should().Equal(newer.Id, older.Id);

            var actual = history[1];
            actual.BackupResultId.Should().Be(backup.Id);
            actual.IsSuccessful.Should().BeFalse();
            actual.StatusMessage.Should().Be("Integrity check failed");
            actual.StartedAt.Should().Be(At(2));
            actual.CompletedAt.Should().BeNull();
            actual.DurationMilliseconds.Should().Be(0);
            actual.RecordCount.Should().Be(0);
            actual.DatabaseSizeBytes.Should().Be(0);
            actual.IntegrityCheckPassed.Should().BeFalse();
            actual.IntegrityCheckErrors.Should().Be("row 4 missing from index");
            actual.TemporaryDirectory.Should().Be("/tmp/verify-older");
            actual.ErrorMessage.Should().Be("page 7 is corrupt");

            var fullRow = history[0];
            fullRow.IsSuccessful.Should().BeTrue();
            fullRow.StatusMessage.Should().Be(newer.StatusMessage);
            fullRow.CompletedAt.Should().Be(newer.CompletedAt);
            fullRow.DurationMilliseconds.Should().Be(newer.DurationMilliseconds);
            fullRow.RecordCount.Should().Be(newer.RecordCount);
            fullRow.DatabaseSizeBytes.Should().Be(newer.DatabaseSizeBytes);
            fullRow.IntegrityCheckPassed.Should().BeTrue();
            fullRow.IntegrityCheckErrors.Should().Be(newer.IntegrityCheckErrors);
            fullRow.TemporaryDirectory.Should().Be(newer.TemporaryDirectory);
            fullRow.ErrorMessage.Should().Be(newer.ErrorMessage);
        }

        [Fact]
        public async Task BackupJob_RoundTripsWithNullStartedAtAndCompletedAt()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule());
            var job = new BackupJob
            {
                ScheduleId = schedule.Id,
                Status = (int)BackupStatus.Pending,
                CreatedAt = At(1),
                StartedAt = null,
                CompletedAt = null,
                RetryCount = 0,
                MaxRetries = 4,
                IsProcessing = false
            };
            await _repository.CreateBackupJobAsync(job);

            var stored = await _repository.GetBackupJobAsync(job.Id);

            stored.Should().NotBeNull();
            stored!.ScheduleId.Should().Be(schedule.Id);
            stored.Status.Should().Be((int)BackupStatus.Pending);
            stored.CreatedAt.Should().Be(At(1));
            stored.StartedAt.Should().BeNull();
            stored.CompletedAt.Should().BeNull();
            stored.RetryCount.Should().Be(0);
            stored.MaxRetries.Should().Be(4);
            stored.IsProcessing.Should().BeFalse();
        }

        [Fact]
        public async Task UpdateBackupJobAsync_PersistsStartedAtCompletedAtAndProgress()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule());
            var job = new BackupJob { ScheduleId = schedule.Id, CreatedAt = At(1) };
            await _repository.CreateBackupJobAsync(job);

            job.Status = (int)BackupStatus.Failed;
            job.StartedAt = At(2);
            job.CompletedAt = At(3);
            job.RetryCount = 2;
            job.IsProcessing = false;
            await _repository.UpdateBackupJobAsync(job);

            var stored = await _repository.GetBackupJobAsync(job.Id);

            stored.Should().NotBeNull();
            stored!.Status.Should().Be((int)BackupStatus.Failed);
            stored.StartedAt.Should().Be(At(2));
            stored.CompletedAt.Should().Be(At(3));
            stored.RetryCount.Should().Be(2);
            stored.IsProcessing.Should().BeFalse();
        }

        [Fact]
        public async Task GetBackupJobAsync_ReturnsNull_WhenAbsent()
        {
            await _repository.InitializeAsync();

            var result = await _repository.GetBackupJobAsync(Guid.NewGuid());

            result.Should().BeNull();
        }

        [Fact]
        public async Task DateTimes_ReadBackAsUtcEqualToStoredInstant_WhenWrittenAsLocal()
        {
            await _repository.InitializeAsync();
            var localCreated = new DateTime(2026, 6, 1, 12, 0, 0, 500, DateTimeKind.Local);
            var localStarted = new DateTime(2026, 6, 2, 3, 30, 0, 250, DateTimeKind.Local);
            var localVerified = new DateTime(2026, 6, 3, 18, 45, 30, 750, DateTimeKind.Local);

            var schedule = CreateSchedule();
            schedule.CreatedAt = localCreated;
            schedule.LastBackupAt = localStarted;
            await _repository.CreateScheduleAsync(schedule);

            var backup = CreateBackupResult(schedule.Id, localStarted);
            backup.CompletedAt = localVerified;
            backup.IsVerified = true;
            backup.VerifiedAt = localVerified;
            await _repository.CreateBackupResultAsync(backup);

            var storedSchedule = await _repository.GetScheduleAsync(schedule.Id);
            var storedBackup = await _repository.GetBackupResultAsync(backup.Id);

            storedSchedule!.CreatedAt.Kind.Should().Be(DateTimeKind.Utc);
            storedSchedule.CreatedAt.Should().Be(localCreated.ToUniversalTime());
            storedSchedule.LastBackupAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
            storedSchedule.LastBackupAt.Value.Should().Be(localStarted.ToUniversalTime());

            storedBackup!.StartedAt.Kind.Should().Be(DateTimeKind.Utc);
            storedBackup.StartedAt.Should().Be(localStarted.ToUniversalTime());
            storedBackup.CompletedAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
            storedBackup.CompletedAt.Value.Should().Be(localVerified.ToUniversalTime());
            storedBackup.VerifiedAt!.Value.Kind.Should().Be(DateTimeKind.Utc);
            storedBackup.VerifiedAt.Value.Should().Be(localVerified.ToUniversalTime());
        }

        [Fact]
        public async Task NullableDateTimes_SurviveAsNull()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule());
            var backup = await _repository.CreateBackupResultAsync(CreateBackupResult(schedule.Id, At(1)));
            await _repository.SaveRotationPolicyAsync(new RotationPolicy { ScheduleId = schedule.Id, LastRotatedAt = null });

            var storedSchedule = await _repository.GetScheduleAsync(schedule.Id);
            var storedBackup = await _repository.GetBackupResultAsync(backup.Id);
            var storedPolicy = await _repository.GetRotationPolicyAsync(schedule.Id);

            storedSchedule!.LastBackupAt.Should().BeNull();
            storedBackup!.CompletedAt.Should().BeNull();
            storedBackup.VerifiedAt.Should().BeNull();
            storedPolicy!.LastRotatedAt.Should().BeNull();
        }

        [Fact]
        public async Task InitializeAsync_CalledTwiceOnPopulatedDatabase_PreservesData()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule());
            var backup = await _repository.CreateBackupResultAsync(CreateBackupResult(schedule.Id, At(1)));
            await _repository.SaveRestoreVerificationAsync(CreateVerification(backup.Id, At(2)));
            await _repository.SaveRotationPolicyAsync(new RotationPolicy { ScheduleId = schedule.Id });
            await _repository.CreateBackupJobAsync(new BackupJob { ScheduleId = schedule.Id, CreatedAt = At(3) });

            var act = () => _repository.InitializeAsync();

            await act.Should().NotThrowAsync();
            (await _repository.GetScheduleAsync(schedule.Id)).Should().NotBeNull();
            (await _repository.GetBackupResultAsync(backup.Id)).Should().NotBeNull();
            (await _repository.GetVerificationHistoryAsync(backup.Id)).Should().HaveCount(1);
            (await _repository.GetRotationPolicyAsync(schedule.Id)).Should().NotBeNull();
        }

        private static DateTime At(int minutes) =>
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(minutes);

        private static BackupSchedule CreateSchedule(string? name = null, DateTime? createdAt = null, bool isActive = true) => new()
        {
            Id = Guid.NewGuid(),
            Name = name ?? $"Schedule-{Guid.NewGuid()}",
            DatabasePath = "/path/to/db",
            CronExpression = "0 2 * * *",
            IsActive = isActive,
            CreatedAt = createdAt ?? DateTime.UtcNow,
            LastModifiedAt = DateTime.UtcNow
        };

        private static BackupResult CreateBackupResult(Guid scheduleId, DateTime startedAt) => new()
        {
            Id = Guid.NewGuid(),
            ScheduleId = scheduleId,
            BackupJobId = Guid.NewGuid(),
            StartedAt = startedAt
        };

        private static RestoreVerification CreateVerification(Guid backupResultId, DateTime startedAt) => new()
        {
            Id = Guid.NewGuid(),
            BackupResultId = backupResultId,
            IsSuccessful = true,
            StatusMessage = "Restore verified",
            StartedAt = startedAt,
            CompletedAt = startedAt.AddSeconds(42),
            DurationMilliseconds = 42_000,
            RecordCount = 1234,
            DatabaseSizeBytes = 98_304,
            IntegrityCheckPassed = true,
            IntegrityCheckErrors = "",
            TemporaryDirectory = "/tmp/verify-newer",
            ErrorMessage = ""
        };
    }
}
