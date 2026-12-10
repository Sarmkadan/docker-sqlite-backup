#nullable enable
// Author: Vladyslav Zaiets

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
/// Verifies that <see cref="BackupService"/> fails closed when encryption is enabled but no valid key is available:
/// the backup throws, no plaintext snapshot remains, and nothing is uploaded.
/// </summary>
[Collection(EncryptionKeyEnvironmentCollection.Name)]
public class BackupServiceEncryptionFailClosedTests : IDisposable
{
    private readonly string _workDirectory;
    private readonly string _dbPath;
    private readonly string _scheduleName;
    private readonly string _scheduleBackupDirectory;
    private readonly string? _savedEnvKey;
    private readonly Mock<IBackupRepository> _repositoryMock = new();
    private readonly Mock<IStorageService> _storageMock = new();

    public BackupServiceEncryptionFailClosedTests()
    {
        _savedEnvKey = Environment.GetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable);
        Environment.SetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable, null);

        _workDirectory = Path.Combine(Path.GetTempPath(), $"encryption-fail-closed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workDirectory);

        _dbPath = Path.Combine(_workDirectory, "source.db");
        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY); INSERT INTO items DEFAULT VALUES;";
            command.ExecuteNonQuery();
        }

        // Unique per test so the snapshot directory under AppContext.BaseDirectory is not shared with other tests.
        _scheduleName = $"EncryptionFailClosed-{Guid.NewGuid():N}";
        _scheduleBackupDirectory = Path.Combine(AppContext.BaseDirectory, BackupConstants.BackupsDirectoryName, _scheduleName);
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

    /// <summary>
    /// Tests that enabled encryption without any key throws a <see cref="ConfigurationException"/> naming the key,
    /// leaves no plaintext snapshot behind, and never uploads.
    /// </summary>
    [Fact]
    public async Task ExecuteBackupAsync_EncryptionEnabledWithoutKey_ThrowsWithoutPlaintextOrUpload()
    {
        // Arrange
        var service = CreateService(enableEncryption: true, encryptionKey: null);
        var schedule = CreateS3Schedule();

        // Act
        Func<Task> act = () => service.ExecuteBackupAsync(schedule);

        // Assert
        var error = await act.Should().ThrowAsync<ConfigurationException>();
        error.Which.Message.Should().Contain(BackupConstants.EncryptionKeyEnvironmentVariable);
        AssertNoPlaintextSnapshot();
        _storageMock.Verify(s => s.UploadBackupAsync(It.IsAny<string>(), It.IsAny<StorageConfiguration>()), Times.Never);
        AssertFailedResultPersisted();
    }

    /// <summary>
    /// Tests that an invalid key fails the backup and the exception message never contains the key value.
    /// </summary>
    [Fact]
    public async Task ExecuteBackupAsync_EncryptionEnabledWithInvalidKey_ThrowsWithoutLeakingKey()
    {
        // Arrange
        var invalidKey = Convert.ToBase64String(new byte[16]);
        var service = CreateService(enableEncryption: true, encryptionKey: invalidKey);
        var schedule = CreateS3Schedule();

        // Act
        Func<Task> act = () => service.ExecuteBackupAsync(schedule);

        // Assert
        var error = await act.Should().ThrowAsync<ConfigurationException>();
        error.Which.Message.Should().Contain(nameof(AppSettings.EncryptionKey)).And.NotContain(invalidKey);
        AssertNoPlaintextSnapshot();
        _storageMock.Verify(s => s.UploadBackupAsync(It.IsAny<string>(), It.IsAny<StorageConfiguration>()), Times.Never);
        AssertFailedResultPersisted();
    }

    /// <summary>
    /// Tests that a valid key produces an encrypted snapshot, so the fail-closed path is not triggered for valid configuration.
    /// </summary>
    [Fact]
    public async Task ExecuteBackupAsync_EncryptionEnabledWithValidKey_StoresEncryptedBackup()
    {
        // Arrange
        var service = CreateService(enableEncryption: true, encryptionKey: EncryptionUtility.GenerateBase64Key());
        var schedule = CreateLocalSchedule();

        // Act
        var result = await service.ExecuteBackupAsync(schedule);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.BackupFilePath.Should().EndWith(BackupConstants.EncryptedBackupExtension);
        File.Exists(result.BackupFilePath).Should().BeTrue();
        Directory.GetFiles(_scheduleBackupDirectory, "*.sqlite").Should().BeEmpty();
    }

    private BackupService CreateService(bool enableEncryption, string? encryptionKey)
    {
        var settings = new AppSettings
        {
            CompressBackups = false,
            EnableEncryption = enableEncryption,
            EncryptionKey = encryptionKey,
            LocalStoragePath = _workDirectory
        };

        return new BackupService(_repositoryMock.Object, _storageMock.Object, settings,
            NullLogger<BackupService>.Instance);
    }

    private BackupSchedule CreateS3Schedule() => CreateSchedule(new S3Configuration { BucketName = "test-bucket" });

    private BackupSchedule CreateLocalSchedule() => CreateSchedule(new LocalStorageConfiguration());

    private BackupSchedule CreateSchedule(StorageConfiguration storage) => new()
    {
        Id = Guid.NewGuid(),
        Name = _scheduleName,
        DatabasePath = _dbPath,
        CronExpression = "* * * * *",
        CreatedAt = DateTime.UtcNow,
        LastModifiedAt = DateTime.UtcNow,
        BackupMode = (int)Constants.BackupMode.Full,
        StorageConfiguration = storage
    };

    private void AssertNoPlaintextSnapshot()
    {
        if (Directory.Exists(_scheduleBackupDirectory))
        {
            Directory.GetFiles(_scheduleBackupDirectory, "*.sqlite").Should().BeEmpty();
        }
    }

    private void AssertFailedResultPersisted() =>
        _repositoryMock.Verify(r => r.CreateBackupResultAsync(
            It.Is<BackupResult>(b => b.Status == (int)Constants.BackupStatus.Failed)), Times.Once);
}
