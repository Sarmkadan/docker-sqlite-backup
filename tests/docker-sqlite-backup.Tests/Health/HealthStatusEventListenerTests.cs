using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Events;
using DockerSqliteBackup.Health;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace DockerSqliteBackup.Tests.Health
{
    /// <summary>
    /// Tests for <see cref="HealthStatusEventListener"/>, using a real <see cref="HealthStatusStore"/>
    /// in a temporary directory to verify how each supported event is persisted, and an end-to-end
    /// check that the persisted snapshot drives <see cref="DockerHealthCheckEvaluator"/>.
    /// </summary>
    public class HealthStatusEventListenerTests : IDisposable
    {
        private readonly string _tempDirectory =
            Path.Combine(Path.GetTempPath(), "health-status-listener-tests-" + Guid.NewGuid().ToString("N"));

        private readonly Mock<ILogger<HealthStatusEventListener>> _loggerMock = new();

        /// <summary>
        /// Creates a listener backed by a real store at <c>status.json</c> inside the temporary directory.
        /// </summary>
        private (HealthStatusEventListener Listener, HealthStatusStore Store) CreateSut()
        {
            var store = new HealthStatusStore(Path.Combine(_tempDirectory, "status.json"));
            return (new HealthStatusEventListener(store, _loggerMock.Object), store);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempDirectory))
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
        }

        [Fact]
        public void Constructor_NullStore_ThrowsArgumentNullException()
        {
            var act = () => new HealthStatusEventListener(null!, _loggerMock.Object);

            act.Should().Throw<ArgumentNullException>().WithParameterName("store");
        }

        [Fact]
        public void Constructor_NullLogger_ThrowsArgumentNullException()
        {
            var store = new HealthStatusStore(Path.Combine(_tempDirectory, "status.json"));

            var act = () => new HealthStatusEventListener(store, null!);

            act.Should().Throw<ArgumentNullException>().WithParameterName("logger");
        }

        [Fact]
        public async Task HandleAsync_BackupCompletedEvent_SetsCompletionTimeAndCronExpression()
        {
            var (listener, store) = CreateSut();
            var completed = new BackupCompletedEvent { ScheduleCronExpression = "0 0 */6 * * *" };

            await listener.HandleAsync(completed);

            var snapshot = store.Load();
            snapshot.Should().NotBeNull();
            snapshot!.LastBackupCompletedAt.Should().Be(completed.OccurredAt);
            snapshot.LastBackupCompletedCronExpression.Should().Be("0 0 */6 * * *");
        }

        [Fact]
        public async Task HandleAsync_BackupFailedEvent_SetsFailureTimeAndMessage()
        {
            var (listener, store) = CreateSut();
            var failed = new BackupFailedEvent { ErrorMessage = "Disk full" };

            await listener.HandleAsync(failed);

            var snapshot = store.Load();
            snapshot.Should().NotBeNull();
            snapshot!.LastBackupFailedAt.Should().Be(failed.OccurredAt);
            snapshot.LastBackupFailedMessage.Should().Be("Disk full");
        }

        [Fact]
        public async Task HandleAsync_RestoreVerificationCompletedEvent_MapsIsValidAndMessage()
        {
            var (listener, store) = CreateSut();
            var verified = new RestoreVerificationCompletedEvent
            {
                IsValid = true,
                ValidationMessage = "Checksum and integrity check passed"
            };

            await listener.HandleAsync(verified);

            var snapshot = store.Load();
            snapshot.Should().NotBeNull();
            snapshot!.LastRestoreVerificationAt.Should().Be(verified.OccurredAt);
            snapshot.LastRestoreVerificationPassed.Should().BeTrue();
            snapshot.LastRestoreVerificationMessage.Should().Be("Checksum and integrity check passed");
        }

        [Fact]
        public async Task HandleAsync_RestoreVerificationCompletedEvent_InvalidResult_RecordsFailure()
        {
            var (listener, store) = CreateSut();
            var verified = new RestoreVerificationCompletedEvent
            {
                IsValid = false,
                ValidationMessage = "Row counts differ"
            };

            await listener.HandleAsync(verified);

            var snapshot = store.Load();
            snapshot!.LastRestoreVerificationPassed.Should().BeFalse();
            snapshot.LastRestoreVerificationMessage.Should().Be("Row counts differ");
        }

        [Fact]
        public async Task HandleAsync_RestoreVerificationFailedEvent_RecordsFailedStageAndMessage()
        {
            var (listener, store) = CreateSut();
            var failed = new RestoreVerificationFailedEvent
            {
                FailureStage = RestoreVerificationFailureStage.IntegrityCheckFailed,
                ExceptionMessage = "database disk image is malformed"
            };

            await listener.HandleAsync(failed);

            var snapshot = store.Load();
            snapshot.Should().NotBeNull();
            snapshot!.LastRestoreVerificationAt.Should().Be(failed.OccurredAt);
            snapshot.LastRestoreVerificationPassed.Should().BeFalse();
            snapshot.LastRestoreVerificationMessage
                .Should().Be("[IntegrityCheckFailed] database disk image is malformed");
        }

        [Fact]
        public async Task HandleAsync_UnrelatedEvent_LeavesExistingFileUntouched()
        {
            var (listener, store) = CreateSut();
            store.Save(new HealthStatusSnapshot { LastBackupCompletedAt = DateTime.UtcNow.AddHours(-1) });
            var before = File.ReadAllText(store.StatusFilePath);

            await listener.HandleAsync(new BackupRetryEvent { AttemptNumber = 2, PreviousError = "timeout" });

            File.ReadAllText(store.StatusFilePath).Should().Be(before);
        }

        [Fact]
        public async Task HandleAsync_UnrelatedEvent_DoesNotCreateFile()
        {
            var (listener, store) = CreateSut();

            await listener.HandleAsync(new BackupRetryEvent { AttemptNumber = 2 });

            File.Exists(store.StatusFilePath).Should().BeFalse();
        }

        [Fact]
        public void HandleAsync_NullEvent_ThrowsArgumentNullException()
        {
            var (listener, _) = CreateSut();

            Action act = () => listener.HandleAsync(null!);

            act.Should().Throw<ArgumentNullException>();
        }

        [Fact]
        public async Task HandleAsync_StoreIOException_IsLoggedAndNotThrown()
        {
            // The store's parent "directory" is a regular file, so creating it fails with an IOException.
            var blocker = Path.Combine(_tempDirectory, "blocker");
            Directory.CreateDirectory(_tempDirectory);
            File.WriteAllText(blocker, "I am a file, not a directory");
            var store = new HealthStatusStore(Path.Combine(blocker, "status.json"));
            var listener = new HealthStatusEventListener(store, _loggerMock.Object);

            var act = () => listener.HandleAsync(new BackupCompletedEvent());

            await act.Should().NotThrowAsync();
            _loggerMock.Verify(
                l => l.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<IOException>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Once);
        }

        [Fact]
        public void GetSupportedEventTypes_ReturnsExactlyTheFourHandledTypes()
        {
            var (listener, _) = CreateSut();

            listener.GetSupportedEventTypes().Should().BeEquivalentTo(
                "backup.completed",
                "backup.failed",
                "restore.verification.completed",
                "restore.verification.failed");
        }

        [Theory]
        [InlineData("backup.completed", true)]
        [InlineData("backup.failed", true)]
        [InlineData("restore.verification.completed", true)]
        [InlineData("restore.verification.failed", true)]
        [InlineData("backup.started", false)]
        [InlineData("backup.retry", false)]
        [InlineData("BACKUP.COMPLETED", false)]
        public void CanHandle_AgreesWithSupportedEventTypes(string eventType, bool expected)
        {
            var (listener, _) = CreateSut();

            listener.CanHandle(eventType).Should().Be(expected);
            listener.GetSupportedEventTypes().Contains(eventType).Should().Be(expected);
        }

        [Fact]
        public void CanHandle_NullEventType_ThrowsArgumentNullException()
        {
            var (listener, _) = CreateSut();

            var act = () => listener.CanHandle(null!);

            act.Should().Throw<ArgumentNullException>();
        }

        [Fact]
        public async Task HandleAsync_FailureAfterSuccess_ThenSuccess_EvaluatesUnhealthyThenHealthy()
        {
            var (listener, store) = CreateSut();
            var settings = new AppSettings
            {
                ScheduleCheckIntervalSeconds = 60,
                HealthCheckGraceFactor = 1.5
            };

            await listener.HandleAsync(new BackupCompletedEvent { ScheduleCronExpression = "0 * * * * *" });
            var afterSuccess = DockerHealthCheckEvaluator.Evaluate(store.Load(), settings);

            // Events stamp OccurredAt on construction; a short pause keeps the ordering strict.
            await Task.Delay(TimeSpan.FromMilliseconds(20));
            await listener.HandleAsync(new BackupFailedEvent { ErrorMessage = "Disk full" });
            var afterFailure = DockerHealthCheckEvaluator.Evaluate(store.Load(), settings);

            await Task.Delay(TimeSpan.FromMilliseconds(20));
            await listener.HandleAsync(new BackupCompletedEvent { ScheduleCronExpression = "0 * * * * *" });
            var afterRecovery = DockerHealthCheckEvaluator.Evaluate(store.Load(), settings);

            afterSuccess.IsHealthy.Should().BeTrue();
            afterFailure.IsHealthy.Should().BeFalse();
            afterFailure.Reason.Should().Contain("Last backup failed").And.Contain("Disk full");
            afterRecovery.IsHealthy.Should().BeTrue();
        }
    }
}
