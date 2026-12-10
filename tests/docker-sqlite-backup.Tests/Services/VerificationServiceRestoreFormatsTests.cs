#nullable enable
// Author: Vladyslav Zaiets

using System.IO.Compression;
using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Services;
using DockerSqliteBackup.Utilities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace DockerSqliteBackup.Tests.Services;

/// <summary>
/// Contains tests for the restore formats handled by <see cref="VerificationService.RestoreToTemporaryAsync"/>.
/// </summary>
[Collection(EncryptionKeyEnvironmentCollection.Name)]
public class VerificationServiceRestoreFormatsTests : IDisposable
{
    private const int ExpectedRowCount = 2;

    private readonly string _workDirectory;
    private readonly List<string> _restoredDirectories = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="VerificationServiceRestoreFormatsTests"/> class
    /// and creates a directory for the source database and backup files.
    /// </summary>
    public VerificationServiceRestoreFormatsTests()
    {
        _workDirectory = Path.Combine(Path.GetTempPath(), "sqlite-restore-formats-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(_workDirectory);
    }

    [Theory]
    [InlineData(".sqlite")]
    [InlineData(".sqlite.gz")]
    [InlineData(".sqlite.enc")]
    [InlineData(".sqlite.enc.gz")]
    [InlineData(".sqlite.gz.enc")]
    public async Task RestoreToTemporaryAsync_EachBackupShape_RestoresIntegrityCheckedDatabase(string fileSuffix)
    {
        // Arrange
        var key = EncryptionUtility.GenerateBase64Key();
        var sourceDb = CreateSourceDatabase(Path.Combine(_workDirectory, $"source-{Guid.NewGuid()}.sqlite"));
        var backupPath = await BuildBackupFileAsync(sourceDb, fileSuffix, key);
        var service = CreateService(key);
        var backup = new BackupResult { Id = Guid.NewGuid(), BackupFilePath = backupPath };

        // Act
        var restoredPath = await service.RestoreToTemporaryAsync(backup);
        RegisterForCleanup(restoredPath);
        var (isValid, errors) = await service.PerformIntegrityCheckAsync(restoredPath);

        // Assert
        Assert.True(isValid, errors);
        Assert.Equal(ExpectedRowCount, CountRows(restoredPath));
        Assert.EndsWith("restore-check.sqlite", restoredPath);
    }

    [Theory]
    [InlineData(".sqlite.enc")]
    [InlineData(".sqlite.enc.gz")]
    [InlineData(".sqlite.gz.enc")]
    public async Task RestoreToTemporaryAsync_WrongKey_DoesNotProduceValidDatabase(string fileSuffix)
    {
        // Arrange
        var encryptionKey = EncryptionUtility.GenerateBase64Key();
        var wrongKey = EncryptionUtility.GenerateBase64Key();
        var sourceDb = CreateSourceDatabase(Path.Combine(_workDirectory, $"source-{Guid.NewGuid()}.sqlite"));
        var backupPath = await BuildBackupFileAsync(sourceDb, fileSuffix, encryptionKey);
        var service = CreateService(wrongKey);
        var backup = new BackupResult { Id = Guid.NewGuid(), BackupFilePath = backupPath };

        // Act & Assert
        // AES-CBC without a MAC cannot detect a wrong key, so the failure surfaces as a
        // padding, gzip or SQLite error rather than as an invalid integrity result.
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            var restoredPath = await service.RestoreToTemporaryAsync(backup);
            RegisterForCleanup(restoredPath);
            await service.PerformIntegrityCheckAsync(restoredPath);
        });
    }

    /// <summary>
    /// Applies each suffix segment after <c>.sqlite</c> in left-to-right order, so the first
    /// segment is the innermost layer. For example <c>.sqlite.gz.enc</c> is gzipped, then encrypted.
    /// </summary>
    private async Task<string> BuildBackupFileAsync(string sourceDb, string fileSuffix, string encryptionKey)
    {
        var current = sourceDb;
        var layers = fileSuffix.Split('.', StringSplitOptions.RemoveEmptyEntries).Skip(1);

        foreach (var layer in layers)
        {
            var next = current + "." + layer;
            switch (layer)
            {
                case "gz":
                    await using (var input = File.OpenRead(current))
                    await using (var gzip = new GZipStream(File.Create(next), CompressionLevel.Optimal))
                    {
                        await input.CopyToAsync(gzip);
                    }
                    break;
                case "enc":
                    await EncryptionUtility.EncryptFileAsync(current, next, encryptionKey);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(fileSuffix), layer, "Unknown layer.");
            }

            current = next;
        }

        return current;
    }

    private string CreateSourceDatabase(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE Items (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL);" +
                              "INSERT INTO Items (Name) VALUES ('first'), ('second');";
        command.ExecuteNonQuery();

        return path;
    }

    private static int CountRows(string databasePath)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;");
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Items";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static VerificationService CreateService(string encryptionKey)
    {
        var appSettings = new AppSettings { EncryptionKey = encryptionKey };
        return new VerificationService(
            new Mock<IBackupRepository>().Object,
            appSettings,
            new Mock<ILogger<VerificationService>>().Object);
    }

    private void RegisterForCleanup(string restoredPath)
    {
        var directory = Path.GetDirectoryName(restoredPath);
        if (directory is not null)
        {
            _restoredDirectories.Add(directory);
        }
    }

    /// <summary>
    /// Deletes the work directory and every temporary restore directory created by the tests.
    /// </summary>
    public void Dispose()
    {
        foreach (var directory in _restoredDirectories.Where(Directory.Exists))
        {
            Directory.Delete(directory, recursive: true);
        }

        if (Directory.Exists(_workDirectory))
        {
            Directory.Delete(_workDirectory, recursive: true);
        }
    }
}
