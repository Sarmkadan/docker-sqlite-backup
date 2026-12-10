using Xunit;
using Moq;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using FluentAssertions;

namespace DockerSqliteBackup.Tests
{
    public class BackupRepositoryTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly string _connectionString;
        private readonly Mock<ILogger<BackupRepository>> _loggerMock;
        private readonly BackupRepository _repository;

        public BackupRepositoryTests()
        {
            _dbPath = $"test_{Guid.NewGuid()}.db";
            _connectionString = $"Data Source={_dbPath}";
            _loggerMock = new Mock<ILogger<BackupRepository>>();
            _repository = new BackupRepository(_connectionString, _loggerMock.Object);
        }

        public void Dispose()
        {
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }

        [Fact]
        public async Task InitializeAsync_CreatesTables()
        {
            await _repository.InitializeAsync();
            
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='BackupSchedules'";
            var result = await command.ExecuteScalarAsync();
            
            result.Should().Be("BackupSchedules");
        }

        [Fact]
        public async Task HealthCheckAsync_ReturnsTrue_WhenConnectionIsSuccessful()
        {
            await _repository.InitializeAsync();
            var isHealthy = await _repository.HealthCheckAsync();
            
            isHealthy.Should().BeTrue();
        }

        [Fact]
        public async Task CreateScheduleAsync_SavesScheduleSuccessfully()
        {
            await _repository.InitializeAsync();
            var schedule = new BackupSchedule 
            { 
                Id = Guid.NewGuid(), 
                Name = "TestSchedule", 
                DatabasePath = "/path/to/db", 
                CronExpression = "* * * * *", 
                CreatedAt = DateTime.UtcNow, 
                LastModifiedAt = DateTime.UtcNow 
            };

            await _repository.CreateScheduleAsync(schedule);
            var savedSchedule = await _repository.GetScheduleAsync(schedule.Id);
            
            savedSchedule.Should().NotBeNull();
            savedSchedule!.Name.Should().Be(schedule.Name);
        }

        [Fact]
        public async Task GetScheduleAsync_ReturnsNull_WhenScheduleNotFound()
        {
            await _repository.InitializeAsync();
            var result = await _repository.GetScheduleAsync(Guid.NewGuid());
            
            result.Should().BeNull();
        }

        [Fact]
        public async Task CreateBackupResultAsync_SavesResultSuccessfully()
        {
            await _repository.InitializeAsync();
            var scheduleId = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            
            // Create and save schedule first due to foreign key constraint
            var schedule = new BackupSchedule 
            { 
                Id = scheduleId, 
                Name = "ResultTestSchedule", 
                DatabasePath = "/path/to/db", 
                CronExpression = "* * * * *", 
                CreatedAt = DateTime.UtcNow, 
                LastModifiedAt = DateTime.UtcNow 
            };
            await _repository.CreateScheduleAsync(schedule);

            var result = new BackupResult 
            { 
                Id = Guid.NewGuid(), 
                ScheduleId = scheduleId, 
                BackupJobId = jobId, 
                StartedAt = DateTime.UtcNow 
            };

            await _repository.CreateBackupResultAsync(result);
            
            result.Should().NotBeNull();
        }

        [Fact]
        public async Task DeleteBackupResultAsync_RemovesResultAndItsVerifications()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule());
            var result = await _repository.CreateBackupResultAsync(CreateBackupResult(schedule.Id));
            await _repository.SaveRestoreVerificationAsync(new RestoreVerification { BackupResultId = result.Id, IsSuccessful = true });

            await _repository.DeleteBackupResultAsync(result.Id);

            (await CountRowsAsync("BackupResults", "Id", result.Id)).Should().Be(0);
            (await CountRowsAsync("RestoreVerifications", "BackupResultId", result.Id)).Should().Be(0);
        }

        [Fact]
        public async Task DeleteScheduleAsync_RemovesScheduleAndAllDependentRows()
        {
            await _repository.InitializeAsync();
            var schedule = await _repository.CreateScheduleAsync(CreateSchedule());
            var result = await _repository.CreateBackupResultAsync(CreateBackupResult(schedule.Id));
            await _repository.SaveRestoreVerificationAsync(new RestoreVerification { BackupResultId = result.Id, IsSuccessful = true });
            await _repository.SaveRotationPolicyAsync(new RotationPolicy { ScheduleId = schedule.Id });
            await _repository.CreateBackupJobAsync(new BackupJob { ScheduleId = schedule.Id });

            await _repository.DeleteScheduleAsync(schedule.Id);

            (await _repository.GetScheduleAsync(schedule.Id)).Should().BeNull();
            (await CountRowsAsync("BackupResults", "ScheduleId", schedule.Id)).Should().Be(0);
            (await CountRowsAsync("RestoreVerifications", "BackupResultId", result.Id)).Should().Be(0);
            (await CountRowsAsync("RotationPolicies", "ScheduleId", schedule.Id)).Should().Be(0);
            (await CountRowsAsync("BackupJobs", "ScheduleId", schedule.Id)).Should().Be(0);
        }

        private static BackupSchedule CreateSchedule() => new()
        {
            Id = Guid.NewGuid(),
            Name = $"Schedule-{Guid.NewGuid()}",
            DatabasePath = "/path/to/db",
            CronExpression = "* * * * *",
            CreatedAt = DateTime.UtcNow,
            LastModifiedAt = DateTime.UtcNow
        };

        private static BackupResult CreateBackupResult(Guid scheduleId) => new()
        {
            Id = Guid.NewGuid(),
            ScheduleId = scheduleId,
            BackupJobId = Guid.NewGuid(),
            StartedAt = DateTime.UtcNow
        };

        private async Task<int> CountRowsAsync(string table, string column, Guid id)
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {column}=@id";
            command.Parameters.AddWithValue("@id", id.ToString());
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }
    }
}
