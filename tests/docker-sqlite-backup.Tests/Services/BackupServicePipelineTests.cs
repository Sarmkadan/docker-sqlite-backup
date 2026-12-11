#nullable enable
// Author: Vladyslav Zaiets

using System.Security.Cryptography;
using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Exceptions;
using DockerSqliteBackup.Services;
using DockerSqliteBackup.Utilities;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace DockerSqliteBackup.Tests.Services;

/// <summary>
/// Covers the end-to-end backup pipeline of <see cref="BackupService"/> (snapshot, manifest, storage upload,
/// persistence and failure handling) and its public checksum and delete helpers, using a real temporary SQLite database.
/// </summary>
[Collection(EncryptionKeyEnvironmentCollection.Name)]
public class BackupServicePipelineTests : IDisposable
{
    private readonly string _workDirectory;
    private readonly string _dbPath;
    private readonly string _scheduleName;
    private readonly string _scheduleBackupDirectory;
    private readonly string? _savedEnvKey;
    private readonly Mock<IBackupRepository> _repositoryMock = new();
    private readonly Mock<IStorageService> _storageMock = new();

    public BackupServicePipelineTests()
    {
        _savedEnvKey = Environment.GetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable);
        Environment.SetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable, null);

        _workDirectory = Path.Combine(Path.GetTempPath(), $"backup-pipeline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workDirectory);

        _dbPath = Path.Combine(_workDirectory, "source.db");
        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY, value TEXT NOT NULL); " +
                                  "INSERT INTO items (value) VALUES ('a'), ('b'), ('c');";
            command.ExecuteNonQuery();
        }

        // Unique per test so the snapshot directory under AppContext.BaseDirectory is not shared with other tests.
        _scheduleName = $"BackupPipeline-{Guid.NewGuid():N}";
        _scheduleBackupDirectory = Path.Combine(AppContext.BaseDirectory, BackupConstants.BackupsDirectoryName, _scheduleName);

        _repositoryMock
            .Setup(r => r.CreateBackupResultAsync(It.IsAny<BackupResult>()))
            .ReturnsAsync((BackupResult result) => result);
        _repositoryMock
            .Setup(r => r.GetBackupHistoryAsync(It.IsAny<Guid>(), It.IsAny<int>()))
            .ReturnsAsync(Array.Empty<BackupResult>());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Environment.SetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable, _savedEnvKey);

        if (Directory.Exists(_workDirectory))
        {
            Directory.Delete(_workDirectory, recursive: true);
        }

        if (Directory.Exists(_scheduleBackupDirectory))
        {
            Directory.Delete(_scheduleBackupDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteBackupAsync_Success_PersistsSingleSuccessfulResultWithChecksum()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var schedule = CreateSchedule();
        BackupResult? persisted = null;
        _repositoryMock
            .Setup(r => r.CreateBackupResultAsync(It.IsAny<BackupResult>()))
            .Callback<BackupResult>(r => persisted = r)
            .ReturnsAsync((BackupResult result) => result);

        // Act
        var result = await service.ExecuteBackupAsync(schedule);

        // Assert
        _repositoryMock.Verify(r => r.CreateBackupResultAsync(It.IsAny<BackupResult>()), Times.Once);
        persisted.Should().BeSameAs(result);
        result.Status.Should().Be((int)Constants.BackupStatus.Success);
        result.CompletedAt.Should().NotBeNull();
        result.DurationMilliseconds.Should().BeGreaterThanOrEqualTo(0);

        var expectedChecksum = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(result.BackupFilePath)));
        result.Checksum.Should().Be(expectedChecksum);
    }

    [Fact]
    public async Task ExecuteBackupAsync_Success_WritesManifestMatchingResult()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var schedule = CreateSchedule();

        // Act
        var result = await service.ExecuteBackupAsync(schedule);

        // Assert
        var manifestPath = result.BackupFilePath + BackupConstants.BackupMetadataExtension;
        File.Exists(manifestPath).Should().BeTrue();

        var manifest = BackupManifestExtensions.ReadFromFile(manifestPath);
        manifest.Should().NotBeNull();
        manifest!.ScheduleId.Should().Be(result.ScheduleId);
        manifest.Checksum.Should().Be(result.Checksum);
        manifest.BackupFileSizeBytes.Should().Be(result.BackupFileSizeBytes);
        manifest.StorageType.Should().Be("Local");
        manifest.BackupMode.Should().Be(((Constants.BackupMode)result.BackupMode).ToString());
    }

    [Fact]
    public async Task ExecuteBackupAsync_MissingDatabase_ThrowsDatabaseAccessException()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var schedule = CreateSchedule();
        schedule.DatabasePath = Path.Combine(_workDirectory, "does-not-exist.db");

        // Act
        Func<Task> act = () => service.ExecuteBackupAsync(schedule);

        // Assert
        await act.Should().ThrowAsync<DatabaseAccessException>();
    }

    [Fact]
    public async Task ExecuteBackupAsync_EmptyScheduleName_ThrowsInvalidScheduleException()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var schedule = CreateSchedule();
        schedule.Name = string.Empty;

        // Act
        Func<Task> act = () => service.ExecuteBackupAsync(schedule);

        // Assert
        await act.Should().ThrowAsync<InvalidScheduleException>();
        _repositoryMock.Verify(r => r.CreateBackupResultAsync(It.IsAny<BackupResult>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteBackupAsync_UploadThrowsForS3_PropagatesAndPersistsFailedResult()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var schedule = CreateSchedule(new S3Configuration { BucketName = "test-bucket" });
        BackupResult? persisted = null;
        _repositoryMock
            .Setup(r => r.CreateBackupResultAsync(It.IsAny<BackupResult>()))
            .Callback<BackupResult>(r => persisted = r)
            .ReturnsAsync((BackupResult result) => result);
        _storageMock
            .Setup(s => s.UploadBackupAsync(It.IsAny<string>(), It.IsAny<StorageConfiguration>()))
            .ThrowsAsync(new InvalidOperationException("simulated upload failure"));

        // Act
        Func<Task> act = () => service.ExecuteBackupAsync(schedule);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("simulated upload failure");
        persisted.Should().NotBeNull();
        persisted!.Status.Should().Be((int)Constants.BackupStatus.Failed);
        persisted.ErrorMessage.Should().Be("simulated upload failure");
    }

    [Fact]
    public async Task ExecuteBackupAsync_S3UploadSucceeds_MarksResultAsStoredInS3()
    {
        // Arrange
        const string remoteKey = "backups/pipeline-test.sqlite";
        var service = CreateService(new AppSettings());
        var schedule = CreateSchedule(new S3Configuration { BucketName = "test-bucket" });
        _storageMock
            .Setup(s => s.UploadBackupAsync(It.IsAny<string>(), It.IsAny<StorageConfiguration>()))
            .ReturnsAsync(remoteKey);

        // Act
        var result = await service.ExecuteBackupAsync(schedule);

        // Assert
        result.IsStoredInS3.Should().BeTrue();
        result.S3ObjectKey.Should().Be(remoteKey);
        _storageMock.Verify(s => s.UploadBackupAsync(result.BackupFilePath, schedule.StorageConfiguration!), Times.Once);
    }

    [Fact]
    public async Task ExecuteBackupAsync_LocalStorageConfiguration_DoesNotCallStorageService()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var schedule = CreateSchedule(new LocalStorageConfiguration());

        // Act
        var result = await service.ExecuteBackupAsync(schedule);

        // Assert
        result.IsStoredInS3.Should().BeFalse();
        _storageMock.Verify(s => s.UploadBackupAsync(It.IsAny<string>(), It.IsAny<StorageConfiguration>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteBackupAsync_NoStorageConfiguration_DoesNotCallStorageService()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var schedule = CreateSchedule();
        schedule.StorageConfiguration = null;

        // Act
        var result = await service.ExecuteBackupAsync(schedule);

        // Assert
        result.IsStoredInS3.Should().BeFalse();
        _storageMock.Verify(s => s.UploadBackupAsync(It.IsAny<string>(), It.IsAny<StorageConfiguration>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteBackupAsync_IncrementalWithEmptyHistory_FallsBackToFull()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var schedule = CreateSchedule(backupMode: Constants.BackupMode.Incremental);

        // Act
        var result = await service.ExecuteBackupAsync(schedule);

        // Assert
        result.BackupMode.Should().Be((int)Constants.BackupMode.Full);
        result.BaseBackupResultId.Should().BeNull();
        result.Status.Should().Be((int)Constants.BackupStatus.Success);
    }

    [Fact]
    public async Task ExecuteBackupAsync_IncrementalWithPriorFullBackup_LinksBaseBackupResult()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var schedule = CreateSchedule(backupMode: Constants.BackupMode.Incremental);
        var baseBackup = new BackupResult
        {
            ScheduleId = schedule.Id,
            Status = (int)Constants.BackupStatus.Success,
            BackupMode = (int)Constants.BackupMode.Full,
            BackupFilePath = Path.Combine(_workDirectory, "base.sqlite")
        };
        _repositoryMock
            .Setup(r => r.GetBackupHistoryAsync(schedule.Id, It.IsAny<int>()))
            .ReturnsAsync(new[] { baseBackup });

        // Act
        var result = await service.ExecuteBackupAsync(schedule);

        // Assert
        result.BackupMode.Should().Be((int)Constants.BackupMode.Incremental);
        result.BaseBackupResultId.Should().Be(baseBackup.Id);
        result.Status.Should().Be((int)Constants.BackupStatus.Success);
    }

    [Fact]
    public async Task ExecuteBackupAsync_EncryptionEnabled_ProducesDecryptableEncryptedFile()
    {
        // Arrange
        var key = EncryptionUtility.GenerateBase64Key();
        var service = CreateService(new AppSettings { EnableEncryption = true, EncryptionKey = key });
        var schedule = CreateSchedule();

        // Act
        var result = await service.ExecuteBackupAsync(schedule);

        // Assert
        result.BackupFilePath.Should().EndWith(BackupConstants.EncryptedBackupExtension);
        File.Exists(result.BackupFilePath).Should().BeTrue();
        File.Exists(result.BackupFilePath[..^BackupConstants.EncryptedBackupExtension.Length]).Should().BeFalse();

        var decryptedPath = Path.Combine(_workDirectory, "decrypted.sqlite");
        await EncryptionUtility.DecryptFileAsync(result.BackupFilePath, decryptedPath, key);

        using var connection = new SqliteConnection($"Data Source={decryptedPath};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        command.ExecuteScalar().Should().Be("ok");
    }

    [Fact]
    public async Task ExecuteBackupAsync_ResultPersistenceFails_StillReturnsSuccessfulResult()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var schedule = CreateSchedule();
        _repositoryMock
            .Setup(r => r.CreateBackupResultAsync(It.IsAny<BackupResult>()))
            .ThrowsAsync(new InvalidOperationException("simulated database failure"));

        // Act
        var result = await service.ExecuteBackupAsync(schedule);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be((int)Constants.BackupStatus.Success);
        File.Exists(result.BackupFilePath).Should().BeTrue();
    }

    [Fact]
    public async Task CalculateBackupChecksumAsync_WhitespacePath_ThrowsArgumentException()
    {
        // Arrange
        var service = CreateService(new AppSettings());

        // Act
        Func<Task> act = () => service.CalculateBackupChecksumAsync("   ");

        // Assert
        await act.Should().ThrowAsync<DockerSqliteBackup.Exceptions.ArgumentException>();
    }

    [Fact]
    public async Task CalculateBackupChecksumAsync_MissingFile_ThrowsFileNotFoundException()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var missingPath = Path.Combine(_workDirectory, "missing.sqlite");

        // Act
        Func<Task> act = () => service.CalculateBackupChecksumAsync(missingPath);

        // Assert
        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public async Task DeleteBackupAsync_ExistingBackup_RemovesFileAndRepositoryRow()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var backupFile = Path.Combine(_workDirectory, "to-delete.sqlite");
        await File.WriteAllTextAsync(backupFile, "placeholder");
        var backup = new BackupResult { BackupFilePath = backupFile };
        _repositoryMock
            .Setup(r => r.GetBackupResultAsync(backup.Id))
            .ReturnsAsync(backup);

        // Act
        await service.DeleteBackupAsync(backup.Id);

        // Assert
        File.Exists(backupFile).Should().BeFalse();
        _repositoryMock.Verify(r => r.DeleteBackupResultAsync(backup.Id), Times.Once);
    }

    [Fact]
    public async Task DeleteBackupAsync_UnknownId_ThrowsBackupException()
    {
        // Arrange
        var service = CreateService(new AppSettings());
        var unknownId = Guid.NewGuid();
        _repositoryMock
            .Setup(r => r.GetBackupResultAsync(unknownId))
            .ReturnsAsync((BackupResult?)null);

        // Act
        Func<Task> act = () => service.DeleteBackupAsync(unknownId);

        // Assert
        await act.Should().ThrowAsync<BackupException>();
        _repositoryMock.Verify(r => r.DeleteBackupResultAsync(It.IsAny<Guid>()), Times.Never);
    }

    private BackupService CreateService(AppSettings appSettings) =>
        new(_repositoryMock.Object, _storageMock.Object, appSettings, NullLogger<BackupService>.Instance);

    private BackupSchedule CreateSchedule(
        StorageConfiguration? storageConfiguration = null,
        Constants.BackupMode backupMode = Constants.BackupMode.Full) =>
        new()
        {
            Name = _scheduleName,
            DatabasePath = _dbPath,
            CronExpression = "0 2 * * *",
            BackupMode = (int)backupMode,
            StorageConfiguration = storageConfiguration ?? new LocalStorageConfiguration()
        };
}
