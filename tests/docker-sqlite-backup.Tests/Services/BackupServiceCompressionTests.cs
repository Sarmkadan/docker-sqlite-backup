#nullable enable
// Author: Vladyslav Zaiets

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace DockerSqliteBackup.Tests.Services
{
    /// <summary>
    /// Runs real backups with compression enabled and checks the produced .gz file against a real SQLite database.
    /// </summary>
    public class BackupServiceCompressionTests : IDisposable
    {
        private readonly string _testDirectory;
        private readonly string _dbPath;
        private readonly Mock<IBackupRepository> _repositoryMock;
        private readonly Mock<IStorageService> _storageServiceMock;
        private readonly BackupSchedule _schedule;
        private readonly BackupService _backupService;

        public BackupServiceCompressionTests()
        {
            _testDirectory = Path.Combine(Path.GetTempPath(), $"backup-compression-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_testDirectory);
            _dbPath = Path.Combine(_testDirectory, "source.db");

            CreateSourceDatabase(_dbPath);

            _repositoryMock = new Mock<IBackupRepository>();
            _storageServiceMock = new Mock<IStorageService>();
            _repositoryMock.Setup(r => r.CreateBackupResultAsync(It.IsAny<BackupResult>()))
                .ReturnsAsync((BackupResult result) => result);

            // Backups are written under AppContext.BaseDirectory/backups/<schedule name>, so a unique name isolates each test.
            _schedule = new BackupSchedule
            {
                Id = Guid.NewGuid(),
                Name = $"CompressionTest-{Guid.NewGuid():N}",
                DatabasePath = _dbPath,
                CronExpression = "0 0 * * *",
                CreatedAt = DateTime.UtcNow,
                LastModifiedAt = DateTime.UtcNow,
                BackupMode = (int)DockerSqliteBackup.Constants.BackupMode.Full,
                StorageConfiguration = new LocalStorageConfiguration()
            };

            var appSettings = new AppSettings
            {
                CompressBackups = true,
                EnableEncryption = false,
                LocalStoragePath = _testDirectory
            };

            _backupService = new BackupService(
                _repositoryMock.Object,
                _storageServiceMock.Object,
                appSettings,
                Mock.Of<ILogger<BackupService>>());
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();

            var backupDirectory = Path.Combine(AppContext.BaseDirectory, DockerSqliteBackup.Constants.BackupConstants.BackupsDirectoryName, _schedule.Name);
            if (Directory.Exists(backupDirectory))
            {
                Directory.Delete(backupDirectory, recursive: true);
            }

            if (Directory.Exists(_testDirectory))
            {
                Directory.Delete(_testDirectory, recursive: true);
            }
        }

        /// <summary>
        /// Tests that a backup with CompressBackups enabled and the default compression level produces a valid
        /// gzip file that decompresses to a usable SQLite database.
        /// </summary>
        [Fact]
        public async Task ExecuteBackupAsync_WithCompressionEnabledAndDefaultLevel_ProducesValidGzipBackup()
        {
            // Act
            var result = await _backupService.ExecuteBackupAsync(_schedule, CancellationToken.None);

            // Assert
            result.Status.Should().Be((int)DockerSqliteBackup.Constants.BackupStatus.Success);
            result.BackupFilePath.Should().EndWith(".gz");
            File.Exists(result.BackupFilePath).Should().BeTrue();
            result.CompressionRatio.Should().NotBeNull();
            result.CompressionRatio.Should().BeGreaterThan(0);

            var decompressedPath = Path.Combine(_testDirectory, "decompressed.db");
            using (var source = File.OpenRead(result.BackupFilePath))
            using (var gzip = new GZipStream(source, CompressionMode.Decompress))
            using (var target = File.Create(decompressedPath))
            {
                await gzip.CopyToAsync(target);
            }

            using var connection = new SqliteConnection($"Data Source={decompressedPath};Mode=ReadOnly");
            connection.Open();

            using var integrityCommand = connection.CreateCommand();
            integrityCommand.CommandText = "PRAGMA integrity_check;";
            ((string?)integrityCommand.ExecuteScalar()).Should().Be("ok");

            using var rowCommand = connection.CreateCommand();
            rowCommand.CommandText = "SELECT COUNT(*) FROM Items;";
            Convert.ToInt64(rowCommand.ExecuteScalar()).Should().Be(SourceRowCount);
        }

        /// <summary>
        /// Tests that a compressed backup leaves only the .gz file and its manifest in the backup directory,
        /// with no uncompressed .db file or zero-byte leftovers.
        /// </summary>
        [Fact]
        public async Task ExecuteBackupAsync_WithCompressionEnabled_LeavesNoOrphanFiles()
        {
            // Act
            var result = await _backupService.ExecuteBackupAsync(_schedule, CancellationToken.None);

            // Assert
            var backupDirectory = Path.GetDirectoryName(result.BackupFilePath)!;
            var files = Directory.GetFiles(backupDirectory);

            var unexpected = files
                .Where(f => f != result.BackupFilePath && !f.EndsWith(DockerSqliteBackup.Constants.BackupConstants.BackupMetadataExtension, StringComparison.Ordinal))
                .ToArray();

            unexpected.Should().BeEmpty();
            files.Should().NotContain(f => new FileInfo(f).Length == 0);
        }

        private const int SourceRowCount = 200;

        private static void CreateSourceDatabase(string path)
        {
            using var connection = new SqliteConnection($"Data Source={path}");
            connection.Open();

            using var command = connection.CreateCommand();
            command.CommandText =
                "CREATE TABLE Items (Id INTEGER PRIMARY KEY, Payload TEXT NOT NULL);" +
                $"WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < {SourceRowCount}) " +
                "INSERT INTO Items (Id, Payload) SELECT n, 'payload-' || n || hex(zeroblob(32)) FROM seq;";
            command.ExecuteNonQuery();
        }
    }
}
