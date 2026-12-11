// Author: Vladyslav Zaiets

using System.Security.Cryptography;
using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Constants;
using DockerSqliteBackup.Utilities;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace DockerSqliteBackup.Tests.Configuration
{
    /// <summary>
    /// Verifies that invalid <c>AppSettings</c> values abort host startup with an
    /// <see cref="OptionsValidationException"/> naming the offending property.
    /// </summary>
    [Collection(EncryptionKeyEnvironmentCollection.Name)]
    public class AppSettingsStartupValidationTests : IDisposable
    {
        private const string IntervalKey = "AppSettings:ScheduleCheckIntervalSeconds";
        private const string BackupDirectoryKey = "AppSettings:LocalStoragePath";
        private const string EnableEncryptionKey = "AppSettings:EnableEncryption";
        private const string EncryptionKeyKey = "AppSettings:EncryptionKey";

        private readonly string _backupDirectory;
        private readonly string? _savedEnvKey;

        public AppSettingsStartupValidationTests()
        {
            _backupDirectory = Path.Combine(Path.GetTempPath(), $"startup-validation-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_backupDirectory);

            // Start every test without the environment key; the env var takes precedence over configuration.
            _savedEnvKey = Environment.GetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable);
            Environment.SetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable, null);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable, _savedEnvKey);

            if (Directory.Exists(_backupDirectory))
            {
                Directory.Delete(_backupDirectory, recursive: true);
            }
        }

        /// <summary>
        /// Tests that enabling encryption without any key aborts startup and names the key settings.
        /// </summary>
        [Fact]
        public async Task StartAsync_EncryptionEnabledWithoutKey_ThrowsOptionsValidationExceptionNamingKey()
        {
            // Arrange
            var settings = ValidSettings();
            settings[EnableEncryptionKey] = "true";
            using var host = BuildHost(settings);

            // Act
            Func<Task> act = () => host.StartAsync();

            // Assert
            var error = await act.Should().ThrowAsync<OptionsValidationException>();
            error.Which.Failures.Should().ContainSingle(f => f.Contains("EncryptionKey") && f.Contains(BackupConstants.EncryptionKeyEnvironmentVariable));
        }

        /// <summary>
        /// Tests that a Base64 key that decodes to 16 bytes (AES-128 size) aborts startup, and the failure does not echo the key.
        /// </summary>
        [Fact]
        public async Task StartAsync_EncryptionEnabledWithSixteenByteKey_ThrowsWithoutEchoingKey()
        {
            // Arrange
            var shortKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var settings = ValidSettings();
            settings[EnableEncryptionKey] = "true";
            settings[EncryptionKeyKey] = shortKey;
            using var host = BuildHost(settings);

            // Act
            Func<Task> act = () => host.StartAsync();

            // Assert
            var error = await act.Should().ThrowAsync<OptionsValidationException>();
            error.Which.Failures.Should().ContainSingle(f => f.Contains("EncryptionKey") && f.Contains("invalid"));
            error.Which.Failures.Should().NotContain(f => f.Contains(shortKey));
        }

        /// <summary>
        /// Tests that an invalid environment key aborts startup even when the configured key is valid,
        /// because the environment variable takes precedence.
        /// </summary>
        [Fact]
        public async Task StartAsync_EncryptionEnabledWithInvalidEnvironmentKey_ThrowsOptionsValidationException()
        {
            // Arrange
            Environment.SetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable, "not-a-key");
            var settings = ValidSettings();
            settings[EnableEncryptionKey] = "true";
            settings[EncryptionKeyKey] = EncryptionUtility.GenerateBase64Key();
            using var host = BuildHost(settings);

            // Act
            Func<Task> act = () => host.StartAsync();

            // Assert
            var error = await act.Should().ThrowAsync<OptionsValidationException>();
            error.Which.Failures.Should().ContainSingle(f => f.Contains(BackupConstants.EncryptionKeyEnvironmentVariable));
        }

        /// <summary>
        /// Tests that a valid key from configuration lets the host start.
        /// </summary>
        [Fact]
        public async Task StartAsync_EncryptionEnabledWithGeneratedConfigurationKey_Succeeds()
        {
            // Arrange
            var settings = ValidSettings();
            settings[EnableEncryptionKey] = "true";
            settings[EncryptionKeyKey] = EncryptionUtility.GenerateBase64Key();
            using var host = BuildHost(settings);

            // Act
            Func<Task> act = () => host.StartAsync();

            // Assert
            await act.Should().NotThrowAsync();
            await host.StopAsync();
        }

        /// <summary>
        /// Tests that a valid key from the environment variable lets the host start without a configured key.
        /// </summary>
        [Fact]
        public async Task StartAsync_EncryptionEnabledWithGeneratedEnvironmentKey_Succeeds()
        {
            // Arrange
            Environment.SetEnvironmentVariable(BackupConstants.EncryptionKeyEnvironmentVariable, EncryptionUtility.GenerateBase64Key());
            var settings = ValidSettings();
            settings[EnableEncryptionKey] = "true";
            using var host = BuildHost(settings);

            // Act
            Func<Task> act = () => host.StartAsync();

            // Assert
            await act.Should().NotThrowAsync();
            await host.StopAsync();
        }

        /// <summary>
        /// Tests that a valid configuration starts the host without raising a validation error.
        /// </summary>
        [Fact]
        public async Task StartAsync_WithValidSettings_Succeeds()
        {
            // Arrange
            using var host = BuildHost(ValidSettings());

            // Act
            Func<Task> act = () => host.StartAsync();

            // Assert
            await act.Should().NotThrowAsync();
            await host.StopAsync();
        }

        /// <summary>
        /// Tests that a non-positive schedule check interval aborts startup and names the property.
        /// </summary>
        [Theory]
        [InlineData("0")]
        [InlineData("-5")]
        public async Task StartAsync_WithNonPositiveInterval_ThrowsOptionsValidationExceptionNamingProperty(string interval)
        {
            // Arrange
            var settings = ValidSettings();
            settings[IntervalKey] = interval;
            using var host = BuildHost(settings);

            // Act
            Func<Task> act = () => host.StartAsync();

            // Assert
            var error = await act.Should().ThrowAsync<OptionsValidationException>();
            error.Which.Failures.Should().ContainSingle(f => f.Contains("ScheduleCheckIntervalSeconds"));
            error.WithMessage("*ScheduleCheckIntervalSeconds*");
        }

        /// <summary>
        /// Tests that a backup directory that does not exist aborts startup and names the property.
        /// </summary>
        [Fact]
        public async Task StartAsync_WithMissingBackupDirectory_ThrowsOptionsValidationExceptionNamingProperty()
        {
            // Arrange
            var missingDirectory = Path.Combine(_backupDirectory, "does-not-exist");
            var settings = ValidSettings();
            settings[BackupDirectoryKey] = missingDirectory;
            using var host = BuildHost(settings);

            // Act
            Func<Task> act = () => host.StartAsync();

            // Assert
            var error = await act.Should().ThrowAsync<OptionsValidationException>();
            error.Which.Failures.Should().ContainSingle(f => f.Contains("LocalStoragePath") && f.Contains("does not exist"));
            error.WithMessage("*LocalStoragePath*");
        }

        /// <summary>
        /// Tests that a blank backup directory aborts startup and names the property.
        /// </summary>
        [Fact]
        public async Task StartAsync_WithBlankBackupDirectory_ThrowsOptionsValidationExceptionNamingProperty()
        {
            // Arrange
            var settings = ValidSettings();
            settings[BackupDirectoryKey] = "   ";
            using var host = BuildHost(settings);

            // Act
            Func<Task> act = () => host.StartAsync();

            // Assert
            var error = await act.Should().ThrowAsync<OptionsValidationException>();
            error.Which.Failures.Should().ContainSingle(f => f.Contains("LocalStoragePath"));
        }

        /// <summary>
        /// Tests that a backup directory that exists but cannot be written to aborts startup and names the property.
        /// Root bypasses permission bits, so this scenario is only exercised on Linux when not running privileged.
        /// </summary>
        [Fact]
        public async Task StartAsync_WithReadOnlyBackupDirectory_ThrowsOptionsValidationExceptionNamingProperty()
        {
            // Arrange
            if (!OperatingSystem.IsLinux() || Environment.IsPrivilegedProcess)
            {
                return;
            }

            var settings = ValidSettings();
            settings[BackupDirectoryKey] = _backupDirectory;
            File.SetUnixFileMode(_backupDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            using var host = BuildHost(settings);

            try
            {
                // Act
                Func<Task> act = () => host.StartAsync();

                // Assert
                var error = await act.Should().ThrowAsync<OptionsValidationException>();
                error.Which.Failures.Should().ContainSingle(f => f.Contains("LocalStoragePath") && f.Contains("not writable"));
            }
            finally
            {
                File.SetUnixFileMode(_backupDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        private Dictionary<string, string?> ValidSettings() => new()
        {
            [IntervalKey] = "60",
            [BackupDirectoryKey] = _backupDirectory,
        };

        private static IHost BuildHost(Dictionary<string, string?> settings) =>
            new HostBuilder()
                .ConfigureAppConfiguration(config => config.AddInMemoryCollection(settings))
                .ConfigureServices((context, services) =>
                {
                    services.AddLogging();
                    services.AddBackupOptions(context.Configuration);
                    services.AddBackupServices(new AppSettings());
                })
                .Build();
    }
}
