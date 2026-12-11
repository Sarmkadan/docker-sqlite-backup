// Author: Vladyslav Zaiets

using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Data;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace DockerSqliteBackup.Tests.Services
{
    /// <summary>
    /// Verifies <see cref="ScheduleSeedingService"/> and its options validation against a real SQLite file.
    /// </summary>
    public class ScheduleSeedingServiceTests : IDisposable
    {
        private const string ScheduleName = "orders";
        private const string DatabasePath = "/data/orders.db";
        private const string DailyCron = "0 2 * * *";

        private readonly string _dbPath;
        private readonly BackupRepository _repository;
        private readonly ScheduleService _scheduleService;
        private readonly RotationService _rotationService;
        private readonly AppSettings _appSettings = new();

        public ScheduleSeedingServiceTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"schedule_seed_{Guid.NewGuid():N}.db");
            var connectionString = $"Data Source={_dbPath};Pooling=False";
            _repository = new BackupRepository(connectionString, new Mock<ILogger<BackupRepository>>().Object);
            _scheduleService = new ScheduleService(_repository, new Mock<ILogger<ScheduleService>>().Object);
            _rotationService = new RotationService(_repository, new Mock<ILogger<RotationService>>().Object);
        }

        public void Dispose()
        {
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }

        [Fact]
        public async Task StartAsync_FirstStart_CreatesScheduleAndRotationPolicy()
        {
            var seeder = CreateSeeder(CreateItem(ScheduleName, DatabasePath, DailyCron));

            await seeder.StartAsync(CancellationToken.None);

            var schedules = (await _repository.GetAllSchedulesAsync()).ToList();
            schedules.Should().ContainSingle();
            var schedule = schedules[0];
            schedule.Name.Should().Be(ScheduleName);
            schedule.DatabasePath.Should().Be(DatabasePath);
            schedule.CronExpression.Should().Be(DailyCron);
            schedule.VerifyAfterBackup.Should().Be(_appSettings.EnableVerificationByDefault);
            schedule.RetentionDays.Should().Be(_appSettings.RetentionDays);
            schedule.MaxBackupCount.Should().Be(_appSettings.MaxBackupCount);

            var policy = await _repository.GetRotationPolicyAsync(schedule.Id);
            policy.Should().NotBeNull();
            policy!.Strategy.Should().Be((int)RotationStrategy.Combined);
            policy.MaxAgeDays.Should().Be(_appSettings.RetentionDays);
            policy.MaxBackupCount.Should().Be(_appSettings.MaxBackupCount);
            policy.MinimumBackupCount.Should().Be(3);
        }

        [Fact]
        public async Task StartAsync_SecondStart_IsIdempotent()
        {
            var item = CreateItem(ScheduleName, DatabasePath, DailyCron);
            await CreateSeeder(item).StartAsync(CancellationToken.None);
            var first = (await _repository.GetAllSchedulesAsync()).Single();
            var firstPolicy = await _repository.GetRotationPolicyAsync(first.Id);

            await CreateSeeder(item).StartAsync(CancellationToken.None);

            var schedules = (await _repository.GetAllSchedulesAsync()).ToList();
            schedules.Should().ContainSingle();
            schedules[0].Id.Should().Be(first.Id);
            schedules[0].LastModifiedAt.Should().Be(first.LastModifiedAt);

            var policy = await _repository.GetRotationPolicyAsync(first.Id);
            policy.Should().NotBeNull();
            policy!.Id.Should().Be(firstPolicy!.Id);
        }

        [Fact]
        public async Task StartAsync_ChangedCron_UpdatesExistingScheduleAndPreservesIdAndLastBackupAt()
        {
            await CreateSeeder(CreateItem(ScheduleName, DatabasePath, DailyCron)).StartAsync(CancellationToken.None);
            var original = (await _repository.GetAllSchedulesAsync()).Single();
            var lastBackupAt = new DateTime(2026, 6, 1, 2, 0, 0, DateTimeKind.Utc);
            original.LastBackupAt = lastBackupAt;
            await _repository.UpdateScheduleAsync(original);

            const string newCron = "30 4 * * 1-5";
            const string newPath = "/data/orders-v2.db";
            await CreateSeeder(CreateItem(ScheduleName, newPath, newCron)).StartAsync(CancellationToken.None);

            var schedules = (await _repository.GetAllSchedulesAsync()).ToList();
            schedules.Should().ContainSingle();
            var updated = schedules[0];
            updated.Id.Should().Be(original.Id);
            updated.CronExpression.Should().Be(newCron);
            updated.DatabasePath.Should().Be(newPath);
            updated.LastBackupAt.Should().Be(lastBackupAt);
        }

        [Fact]
        public async Task StartAsync_ExistingCustomPolicy_IsKept()
        {
            await _repository.InitializeAsync();
            var schedule = await _scheduleService.CreateScheduleAsync(ScheduleName, DatabasePath);
            var custom = new RotationPolicy
            {
                ScheduleId = schedule.Id,
                Strategy = (int)RotationStrategy.MaxAge,
                MaxAgeDays = 90,
                MaxBackupCount = 25,
                MinimumBackupCount = 5,
            };
            await _rotationService.SaveRotationPolicyAsync(custom);

            await CreateSeeder(CreateItem(ScheduleName, DatabasePath, DailyCron, retentionDays: 7, maxBackupCount: 4))
                .StartAsync(CancellationToken.None);

            var policy = await _rotationService.GetRotationPolicyAsync(schedule.Id);
            policy.Should().NotBeNull();
            policy!.Id.Should().Be(custom.Id);
            policy.Strategy.Should().Be((int)RotationStrategy.MaxAge);
            policy.MaxAgeDays.Should().Be(90);
            policy.MaxBackupCount.Should().Be(25);
            policy.MinimumBackupCount.Should().Be(5);
        }

        [Fact]
        public void AddBackupOptions_InvalidCron_FailsValidationNamingEntry()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddBackupOptions(BuildConfiguration(new Dictionary<string, string?>
            {
                ["Schedules:0:Name"] = ScheduleName,
                ["Schedules:0:DatabasePath"] = DatabasePath,
                ["Schedules:0:CronExpression"] = "not a cron",
            }));
            services.AddBackupServices(new AppSettings { DatabasePath = _dbPath });
            using var provider = services.BuildServiceProvider();

            Action act = () => _ = provider.GetRequiredService<IOptions<ScheduleSeedingOptions>>().Value;

            act.Should().Throw<OptionsValidationException>()
                .WithMessage("*Schedules[0].CronExpression*not a cron*");
        }

        [Fact]
        public void AddBackupOptions_IndexedConfigurationKeys_BindScheduleArray()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddBackupOptions(BuildConfiguration(new Dictionary<string, string?>
            {
                ["Schedules:0:Name"] = ScheduleName,
                ["Schedules:0:DatabasePath"] = DatabasePath,
                ["Schedules:0:CronExpression"] = DailyCron,
                ["Schedules:0:RetentionDays"] = "14",
                ["Schedules:1:Name"] = "users",
                ["Schedules:1:DatabasePath"] = "/data/users.db",
                ["Schedules:1:CronExpression"] = "15 3 * * *",
                ["Schedules:1:VerifyAfterBackup"] = "false",
            }));
            services.AddBackupServices(new AppSettings { DatabasePath = _dbPath });
            using var provider = services.BuildServiceProvider();

            var schedules = provider.GetRequiredService<IOptions<ScheduleSeedingOptions>>().Value.Schedules;

            schedules.Should().HaveCount(2);
            schedules[0].Name.Should().Be(ScheduleName);
            schedules[0].RetentionDays.Should().Be(14);
            schedules[0].VerifyAfterBackup.Should().BeNull();
            schedules[1].Name.Should().Be("users");
            schedules[1].VerifyAfterBackup.Should().BeFalse();
        }

        private ScheduleSeedingService CreateSeeder(params ScheduleSeedingItem[] items) =>
            new(
                _repository,
                _scheduleService,
                _rotationService,
                _appSettings,
                Options.Create(new ScheduleSeedingOptions { Schedules = items }),
                new Mock<ILogger<ScheduleSeedingService>>().Object);

        private static ScheduleSeedingItem CreateItem(
            string name,
            string databasePath,
            string cron,
            int? retentionDays = null,
            int? maxBackupCount = null) => new()
            {
                Name = name,
                DatabasePath = databasePath,
                CronExpression = cron,
                RetentionDays = retentionDays,
                MaxBackupCount = maxBackupCount,
            };

        private static IConfiguration BuildConfiguration(Dictionary<string, string?> settings) =>
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }
}
