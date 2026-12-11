#nullable enable
// Author: Vladyslav Zaiets

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Exceptions;
using DockerSqliteBackup.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace DockerSqliteBackup.Tests.Services
{
    /// <summary>
    /// Verifies that local backups are written under the directory resolved from <see cref="AppSettings.LocalStoragePath"/>.
    /// </summary>
    public class BackupServiceLocalStorageTests : IDisposable
    {
        private readonly string _workDirectory;
        private readonly string _dbPath;
        private readonly Mock<IBackupRepository> _repositoryMock;
        private readonly Mock<IStorageService> _storageServiceMock;
        private readonly string _relativeRoot;

        public BackupServiceLocalStorageTests()
        {
            _workDirectory = Path.Combine(Path.GetTempPath(), $"backup-local-storage-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_workDirectory);
            _dbPath = Path.Combine(_workDirectory, "source.db");
            CreateSourceDatabase(_dbPath);

            // Relative to AppContext.BaseDirectory; unique per test run so it never collides with real backups.
            _relativeRoot = $"local-storage-test-{Guid.NewGuid():N}";

            _repositoryMock = new Mock<IBackupRepository>();
            _storageServiceMock = new Mock<IStorageService>();
            _repositoryMock
                .Setup(r => r.CreateBackupResultAsync(It.IsAny<BackupResult>()))
                .ReturnsAsync((BackupResult result) => result);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();

            var relativeDirectory = Path.Combine(AppContext.BaseDirectory, _relativeRoot);
            if (Directory.Exists(relativeDirectory))
            {
                Directory.Delete(relativeDirectory, recursive: true);
            }

            if (Directory.Exists(_workDirectory))
            {
                Directory.Delete(_workDirectory, recursive: true);
            }
        }

        [Fact]
        public async Task ExecuteBackupAsync_AbsoluteLocalStoragePath_WritesUnderScheduleDirectory()
        {
            // Arrange
            var root = Path.Combine(_workDirectory, "storage");
            var service = CreateService(root);
            var schedule = CreateSchedule("Daily");

            // Act
            var result = await service.ExecuteBackupAsync(schedule, CancellationToken.None);

            // Assert
            result.Status.Should().Be((int)DockerSqliteBackup.Constants.BackupStatus.Success);
            var expectedDirectory = Path.Combine(root, "Daily");
            Path.GetDirectoryName(result.BackupFilePath!).Should().Be(expectedDirectory);
            File.Exists(result.BackupFilePath).Should().BeTrue();
        }

        [Fact]
        public async Task ExecuteBackupAsync_RelativeLocalStoragePath_ResolvesUnderBaseDirectory()
        {
            // Arrange
            var service = CreateService(_relativeRoot);
            var schedule = CreateSchedule("Hourly");

            // Act
            var result = await service.ExecuteBackupAsync(schedule, CancellationToken.None);

            // Assert
            result.Status.Should().Be((int)DockerSqliteBackup.Constants.BackupStatus.Success);
            var expectedDirectory = Path.Combine(AppContext.BaseDirectory, _relativeRoot, "Hourly");
            Path.GetDirectoryName(result.BackupFilePath!).Should().Be(expectedDirectory);
            File.Exists(result.BackupFilePath).Should().BeTrue();
        }

        [Theory]
        [InlineData("../escape")]
        [InlineData("nested/../../escape")]
        [InlineData("a/b/c")]
        public async Task ExecuteBackupAsync_ScheduleNameWithPathSeparators_StaysInsideRoot(string scheduleName)
        {
            // Arrange
            var root = Path.Combine(_workDirectory, "storage");
            var service = CreateService(root);
            var schedule = CreateSchedule(scheduleName);

            // Act
            var result = await service.ExecuteBackupAsync(schedule, CancellationToken.None);

            // Assert
            result.Status.Should().Be((int)DockerSqliteBackup.Constants.BackupStatus.Success);
            result.BackupFilePath.Should().StartWith(root + Path.DirectorySeparatorChar);
            var scheduleDirectory = Path.GetDirectoryName(result.BackupFilePath!);
            Path.GetDirectoryName(scheduleDirectory!).Should().Be(root);
        }

        [Fact]
        public async Task ExecuteBackupAsync_ScheduleNameParentReference_ThrowsAndWritesNothing()
        {
            // Arrange
            var root = Path.Combine(_workDirectory, "storage");
            var service = CreateService(root);
            var schedule = CreateSchedule("..");

            // Act
            Func<Task> act = () => service.ExecuteBackupAsync(schedule, CancellationToken.None);

            // Assert
            await act.Should().ThrowAsync<InvalidScheduleException>();
            Directory.Exists(root).Should().BeFalse();
            Directory.GetFiles(_workDirectory, "*.sqlite", SearchOption.AllDirectories).Should().BeEmpty();
        }

        private BackupService CreateService(string localStoragePath)
        {
            var settings = new AppSettings
            {
                CompressBackups = false,
                EnableEncryption = false,
                LocalStoragePath = localStoragePath
            };

            return new BackupService(
                _repositoryMock.Object,
                _storageServiceMock.Object,
                settings,
                Mock.Of<ILogger<BackupService>>());
        }

        private BackupSchedule CreateSchedule(string name) => new BackupSchedule
        {
            Id = Guid.NewGuid(),
            Name = name,
            DatabasePath = _dbPath,
            CronExpression = "0 0 * * *",
            CreatedAt = DateTime.UtcNow,
            LastModifiedAt = DateTime.UtcNow,
            BackupMode = (int)DockerSqliteBackup.Constants.BackupMode.Full,
            StorageConfiguration = new LocalStorageConfiguration()
        };

        private static void CreateSourceDatabase(string path)
        {
            using var connection = new SqliteConnection($"Data Source={path}");
            connection.Open();

            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE Items (Id INTEGER PRIMARY KEY, Value TEXT NOT NULL);" +
                                  "INSERT INTO Items (Value) VALUES ('a'), ('b'), ('c');";
            command.ExecuteNonQuery();
        }
    }
}
