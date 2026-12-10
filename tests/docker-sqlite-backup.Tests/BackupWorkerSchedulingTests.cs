// Author: Vladyslav Zaiets

using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Events;
using DockerSqliteBackup.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace DockerSqliteBackup.Tests
{
    /// <summary>
    /// Tests for the schedule-due decision in <see cref="BackupWorker"/>.
    /// </summary>
    public class BackupWorkerSchedulingTests
    {
        private readonly Mock<IScheduleService> _scheduleServiceMock = new();
        private readonly Mock<IBackupService> _backupServiceMock = new();
        private readonly Mock<IVerificationService> _verificationServiceMock = new();
        private readonly Mock<IRotationService> _rotationServiceMock = new();
        private readonly Mock<IBackupEventPublisher> _eventPublisherMock = new();
        private readonly Mock<ILogger<BackupWorker>> _loggerMock = new();

        private static readonly DateTime WorkerStart = new(2026, 12, 10, 10, 0, 30, DateTimeKind.Utc);

        [Fact]
        public void SeedAnchorUtc_NeverRunWithCatchUpEnabled_UsesLastBackupAt()
        {
            var lastBackup = new DateTime(2026, 12, 9, 2, 0, 5, DateTimeKind.Utc);

            var anchor = BackupWorker.SeedAnchorUtc(catchUpOnStartup: true, lastBackup, WorkerStart);

            anchor.Should().Be(lastBackup);
        }

        [Fact]
        public void SeedAnchorUtc_NeverRunWithCatchUpDisabled_UsesWorkerStart()
        {
            var lastBackup = new DateTime(2026, 12, 9, 2, 0, 5, DateTimeKind.Utc);

            var anchor = BackupWorker.SeedAnchorUtc(catchUpOnStartup: false, lastBackup, WorkerStart);

            anchor.Should().Be(WorkerStart);
        }

        [Fact]
        public void SeedAnchorUtc_CatchUpEnabledButNoBackupRecorded_UsesWorkerStart()
        {
            var anchor = BackupWorker.SeedAnchorUtc(catchUpOnStartup: true, lastBackupAtUtc: null, WorkerStart);

            anchor.Should().Be(WorkerStart);
        }

        [Fact]
        public void IsDue_NeverRunCatchUpDisabled_WaitsForNextOccurrenceAfterStart()
        {
            var anchor = BackupWorker.SeedAnchorUtc(catchUpOnStartup: false, lastBackupAtUtc: null, WorkerStart);

            BackupWorker.IsDue("0 * * * *", anchor, WorkerStart.AddSeconds(20)).Should().BeFalse();
            BackupWorker.IsDue("0 * * * *", anchor, new DateTime(2026, 12, 10, 11, 0, 0, DateTimeKind.Utc)).Should().BeTrue();
        }

        [Fact]
        public void IsDue_MissedOccurrenceAfterLastBackup_IsDueExactlyOnce()
        {
            var lastBackup = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
            var now = new DateTime(2026, 12, 10, 3, 0, 0, DateTimeKind.Utc);

            BackupWorker.IsDue("0 2 * * *", lastBackup, now).Should().BeTrue();

            // After the catch-up run, the worker anchors on the time it fired.
            BackupWorker.IsDue("0 2 * * *", now, now.AddSeconds(5)).Should().BeFalse();
        }

        [Fact]
        public void IsDue_InvalidCronExpression_ReturnsFalseWithoutThrowing()
        {
            var anchor = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
            var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

            BackupWorker.IsDue("not a cron", anchor, now).Should().BeFalse();
            BackupWorker.IsDue("99 * * * *", anchor, now).Should().BeFalse();
        }

        [Fact]
        public void IsDue_ChangedCronExpression_IsEvaluatedAgainstNewExpression()
        {
            var anchor = new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Utc);
            var now = new DateTime(2026, 12, 10, 3, 0, 0, DateTimeKind.Utc);

            BackupWorker.IsDue("0 2 * * *", anchor, now).Should().BeTrue();
            BackupWorker.IsDue("0 5 * * *", anchor, now).Should().BeFalse();
        }

        [Fact]
        public void IsDue_NonUtcAnchor_ThrowsArgumentException()
        {
            var anchor = new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Unspecified);
            var now = new DateTime(2026, 12, 10, 3, 0, 0, DateTimeKind.Utc);

            var act = () => BackupWorker.IsDue("0 2 * * *", anchor, now);

            act.Should().Throw<ArgumentException>();
        }

        /// <summary>
        /// Regression: a schedule that has not run in this process, with a missed occurrence and
        /// CatchUpOnStartup enabled, must be executed by the real polling loop.
        /// </summary>
        [Fact]
        public async Task ExecuteAsync_NeverRunScheduleWithMissedOccurrence_ExecutesBackup()
        {
            var schedule = new BackupSchedule
            {
                Name = "missed",
                DatabasePath = "/data/app.db",
                CronExpression = "* * * * *",
                VerifyAfterBackup = false,
                LastBackupAt = DateTime.UtcNow.AddMinutes(-2)
            };

            _scheduleServiceMock
                .Setup(s => s.GetActiveSchedulesAsync())
                .ReturnsAsync(new[] { schedule });

            _backupServiceMock
                .Setup(b => b.ExecuteBackupAsync(It.IsAny<BackupSchedule>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BackupResult { Status = (int)BackupStatus.Failed });

            var settings = new AppSettings
            {
                CatchUpOnStartup = true,
                ScheduleCheckIntervalSeconds = 1,
                DryRun = false
            };

            var worker = new BackupWorker(
                _scheduleServiceMock.Object,
                _backupServiceMock.Object,
                _verificationServiceMock.Object,
                _rotationServiceMock.Object,
                _eventPublisherMock.Object,
                settings,
                _loggerMock.Object);

            using var cts = new CancellationTokenSource();
            await worker.StartAsync(cts.Token);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline &&
                   _backupServiceMock.Invocations.Count(i => i.Method.Name == nameof(IBackupService.ExecuteBackupAsync)) == 0)
            {
                await Task.Delay(50);
            }

            await worker.StopAsync(CancellationToken.None);

            _loggerMock.Verify(
                l => l.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception?>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Never);

            _backupServiceMock.Verify(
                b => b.ExecuteBackupAsync(schedule, It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }
}
