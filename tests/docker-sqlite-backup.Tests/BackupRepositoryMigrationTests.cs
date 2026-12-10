// Author: Vladyslav Zaiets

using Xunit;
using Moq;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;
using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using FluentAssertions;

namespace DockerSqliteBackup.Tests
{
    public class BackupRepositoryMigrationTests : IDisposable
    {
        // Schema text as it was before BackupMode / compression / base-result columns existed.
        private const string OldSchedulesTable = @"
            CREATE TABLE IF NOT EXISTS BackupSchedules (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL UNIQUE,
                Description TEXT,
                DatabasePath TEXT NOT NULL,
                CronExpression TEXT NOT NULL,
                IsActive INTEGER NOT NULL DEFAULT 1,
                CreatedAt TEXT NOT NULL,
                LastModifiedAt TEXT NOT NULL,
                LastBackupAt TEXT,
                RetentionDays INTEGER NOT NULL,
                MaxBackupCount INTEGER NOT NULL,
                NotificationEmails TEXT,
                VerifyAfterBackup INTEGER NOT NULL DEFAULT 1,
                StorageType INTEGER NOT NULL DEFAULT 0
            )";

        private const string OldBackupResultsTable = @"
            CREATE TABLE IF NOT EXISTS BackupResults (
                Id TEXT PRIMARY KEY,
                ScheduleId TEXT NOT NULL,
                BackupJobId TEXT NOT NULL,
                Status INTEGER NOT NULL,
                BackupFilePath TEXT,
                BackupFileSizeBytes INTEGER NOT NULL DEFAULT 0,
                Checksum TEXT,
                StartedAt TEXT NOT NULL,
                CompletedAt TEXT,
                DurationMilliseconds INTEGER NOT NULL DEFAULT 0,
                ErrorMessage TEXT,
                StackTrace TEXT,
                IsVerified INTEGER NOT NULL DEFAULT 0,
                VerifiedAt TEXT,
                Notes TEXT,
                IsStoredInS3 INTEGER NOT NULL DEFAULT 0,
                IsStoredLocally INTEGER NOT NULL DEFAULT 1,
                S3ObjectKey TEXT,
                FOREIGN KEY (ScheduleId) REFERENCES BackupSchedules(Id)
            )";

        private readonly string _dbPath;
        private readonly string _connectionString;
        private readonly Mock<ILogger<BackupRepository>> _loggerMock;
        private readonly BackupRepository _repository;

        public BackupRepositoryMigrationTests()
        {
            _dbPath = $"test_migration_{Guid.NewGuid()}.db";
            _connectionString = $"Data Source={_dbPath}";
            _loggerMock = new Mock<ILogger<BackupRepository>>();
            _repository = new BackupRepository(_connectionString, _loggerMock.Object);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }

        [Fact]
        public async Task CreateScheduleAsync_RoundTripsBackupMode()
        {
            await _repository.InitializeAsync();
            var schedule = new BackupSchedule
            {
                Name = $"schedule-{Guid.NewGuid()}",
                DatabasePath = "/data/app.db",
                BackupMode = (int)Constants.BackupMode.Incremental
            };

            await _repository.CreateScheduleAsync(schedule);

            var loaded = await _repository.GetScheduleAsync(schedule.Id);
            loaded.Should().NotBeNull();
            loaded!.BackupMode.Should().Be((int)Constants.BackupMode.Incremental);

            var active = (await _repository.GetActiveSchedulesAsync()).Single(s => s.Id == schedule.Id);
            active.BackupMode.Should().Be((int)Constants.BackupMode.Incremental);
        }

        [Fact]
        public async Task CreateBackupResultAsync_RoundTripsAllNewFields()
        {
            await _repository.InitializeAsync();
            var schedule = await CreateScheduleAsync();
            var baseId = Guid.NewGuid();
            var result = new BackupResult
            {
                ScheduleId = schedule.Id,
                BackupJobId = Guid.NewGuid(),
                StartedAt = DateTime.UtcNow,
                BackupMode = (int)Constants.BackupMode.Incremental,
                BaseBackupResultId = baseId,
                OriginalFileSizeBytes = 4096,
                CompressionRatio = 2.5
            };

            await _repository.CreateBackupResultAsync(result);

            var loaded = await _repository.GetBackupResultAsync(result.Id);
            loaded.Should().NotBeNull();
            loaded!.BackupMode.Should().Be((int)Constants.BackupMode.Incremental);
            loaded.BaseBackupResultId.Should().Be(baseId);
            loaded.OriginalFileSizeBytes.Should().Be(4096);
            loaded.CompressionRatio.Should().Be(2.5);

            var history = await _repository.GetBackupHistoryAsync(result.ScheduleId, 10);
            history.Should().ContainSingle(r => r.Id == result.Id)
                .Which.BaseBackupResultId.Should().Be(baseId);
        }

        [Fact]
        public async Task UpdateBackupResultAsync_PersistsNewFieldsAndClearsNullableOnes()
        {
            await _repository.InitializeAsync();
            var schedule = await CreateScheduleAsync();
            var result = new BackupResult
            {
                ScheduleId = schedule.Id,
                BackupJobId = Guid.NewGuid(),
                StartedAt = DateTime.UtcNow,
                BackupMode = (int)Constants.BackupMode.Incremental,
                BaseBackupResultId = Guid.NewGuid(),
                OriginalFileSizeBytes = 1024,
                CompressionRatio = 1.5
            };
            await _repository.CreateBackupResultAsync(result);

            result.BackupMode = (int)Constants.BackupMode.Full;
            result.BaseBackupResultId = null;
            result.OriginalFileSizeBytes = null;
            result.CompressionRatio = null;
            await _repository.UpdateBackupResultAsync(result);

            var loaded = await _repository.GetBackupResultAsync(result.Id);
            loaded!.BackupMode.Should().Be((int)Constants.BackupMode.Full);
            loaded.BaseBackupResultId.Should().BeNull();
            loaded.OriginalFileSizeBytes.Should().BeNull();
            loaded.CompressionRatio.Should().BeNull();
        }

        [Fact]
        public async Task InitializeAsync_OnOldSchema_AddsMissingColumnsAndKeepsExistingRows()
        {
            var scheduleId = Guid.NewGuid();
            var resultId = Guid.NewGuid();
            await CreateOldSchemaDatabaseAsync(scheduleId, resultId);

            await _repository.InitializeAsync();

            (await GetColumnNamesAsync("BackupSchedules")).Should().Contain("BackupMode");
            var resultColumns = await GetColumnNamesAsync("BackupResults");
            resultColumns.Should().Contain(new[] { "BackupMode", "BaseBackupResultId", "OriginalFileSizeBytes", "CompressionRatio" });

            var schedule = await _repository.GetScheduleAsync(scheduleId);
            schedule.Should().NotBeNull();
            schedule!.Name.Should().Be("legacy-schedule");
            schedule.Description.Should().BeEmpty();
            schedule.BackupMode.Should().Be((int)Constants.BackupMode.Full);

            var result = await _repository.GetBackupResultAsync(resultId);
            result.Should().NotBeNull();
            result!.BackupFilePath.Should().Be("/backups/legacy.full.db");
            result.Checksum.Should().Be("abc123");
            result.ErrorMessage.Should().BeNull();
            result.StackTrace.Should().BeNull();
            result.Notes.Should().BeEmpty();
            result.S3ObjectKey.Should().BeNull();
            result.BackupMode.Should().Be((int)Constants.BackupMode.Full);
            result.BaseBackupResultId.Should().BeNull();
            result.OriginalFileSizeBytes.Should().BeNull();
            result.CompressionRatio.Should().BeNull();
        }

        [Fact]
        public async Task InitializeAsync_CalledTwice_IsNoOp()
        {
            var scheduleId = Guid.NewGuid();
            var resultId = Guid.NewGuid();
            await CreateOldSchemaDatabaseAsync(scheduleId, resultId);

            await _repository.InitializeAsync();
            var schedulesColumnsAfterFirst = await GetColumnNamesAsync("BackupSchedules");
            var resultsColumnsAfterFirst = await GetColumnNamesAsync("BackupResults");

            await _repository.InitializeAsync();

            (await GetColumnNamesAsync("BackupSchedules")).Should().Equal(schedulesColumnsAfterFirst);
            (await GetColumnNamesAsync("BackupResults")).Should().Equal(resultsColumnsAfterFirst);
            (await _repository.GetScheduleAsync(scheduleId)).Should().NotBeNull();
            (await _repository.GetBackupResultAsync(resultId)).Should().NotBeNull();
        }

        private async Task<BackupSchedule> CreateScheduleAsync()
        {
            var schedule = new BackupSchedule
            {
                Name = $"schedule-{Guid.NewGuid()}",
                DatabasePath = "/data/app.db"
            };
            return await _repository.CreateScheduleAsync(schedule);
        }

        private async Task CreateOldSchemaDatabaseAsync(Guid scheduleId, Guid resultId)
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();

            await ExecuteAsync(connection, OldSchedulesTable);
            await ExecuteAsync(connection, OldBackupResultsTable);

            await ExecuteAsync(connection, @"
                INSERT INTO BackupSchedules
                (Id, Name, Description, DatabasePath, CronExpression, IsActive, CreatedAt, LastModifiedAt,
                 LastBackupAt, RetentionDays, MaxBackupCount, NotificationEmails, VerifyAfterBackup, StorageType)
                VALUES ($id, 'legacy-schedule', NULL, '/data/app.db', '0 2 * * *', 1,
                        '2026-01-01 00:00:00', '2026-01-01 00:00:00', NULL, 30, 10, NULL, 1, 0)",
                ("$id", scheduleId.ToString()));

            await ExecuteAsync(connection, @"
                INSERT INTO BackupResults
                (Id, ScheduleId, BackupJobId, Status, BackupFilePath, BackupFileSizeBytes, Checksum,
                 StartedAt, CompletedAt, DurationMilliseconds, ErrorMessage, StackTrace, IsVerified,
                 VerifiedAt, Notes, IsStoredInS3, IsStoredLocally, S3ObjectKey)
                VALUES ($id, $scheduleId, $jobId, 2, '/backups/legacy.full.db', 100, 'abc123',
                        '2026-01-01 00:00:00', '2026-01-01 00:00:05', 5, NULL, NULL, 0,
                        NULL, NULL, 0, 1, NULL)",
                ("$id", resultId.ToString()),
                ("$scheduleId", scheduleId.ToString()),
                ("$jobId", Guid.NewGuid().ToString()));
        }

        private static async Task ExecuteAsync(SqliteConnection connection, string commandText, params (string Name, string Value)[] parameters)
        {
            using var command = connection.CreateCommand();
            command.CommandText = commandText;
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }
            await command.ExecuteNonQueryAsync();
        }

        private async Task<List<string>> GetColumnNamesAsync(string table)
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info({table})";

            var names = new List<string>();
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                names.Add(reader.GetString(reader.GetOrdinal("name")));
            }
            return names;
        }
    }
}
