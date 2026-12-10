#nullable enable
// Author: Vladyslav Zaiets

using System;
using System.IO;
using DockerSqliteBackup.Configuration;
using FluentAssertions;
using Xunit;

namespace DockerSqliteBackup.Tests.Configuration
{
    /// <summary>
    /// Verifies that <see cref="AppSettingsOptionsValidator"/> rejects compression levels outside 0-9.
    /// </summary>
    public class AppSettingsOptionsValidatorTests : IDisposable
    {
        private readonly string _backupDirectory;

        public AppSettingsOptionsValidatorTests()
        {
            _backupDirectory = Path.Combine(Path.GetTempPath(), $"options-validator-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_backupDirectory);
        }

        public void Dispose()
        {
            if (Directory.Exists(_backupDirectory))
            {
                Directory.Delete(_backupDirectory, recursive: true);
            }
        }

        /// <summary>
        /// Tests that a compression level outside 0-9 fails validation and the failure names the property.
        /// </summary>
        [Theory]
        [InlineData(10)]
        [InlineData(-1)]
        public void Validate_WithCompressionLevelOutsideRange_FailsNamingProperty(int level)
        {
            // Arrange
            var settings = CreateSettings();
            settings.CompressionLevel = level;

            // Act
            var result = new AppSettingsOptionsValidator().Validate(null, settings);

            // Assert
            result.Failed.Should().BeTrue();
            result.Failures.Should().ContainSingle()
                .Which.Should().Contain(nameof(AppSettings.CompressionLevel))
                .And.Contain(level.ToString());
        }

        /// <summary>
        /// Tests that the default compression level and the 0-9 boundaries pass validation.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(6)]
        [InlineData(9)]
        public void Validate_WithCompressionLevelInRange_Succeeds(int level)
        {
            // Arrange
            var settings = CreateSettings();
            settings.CompressionLevel = level;

            // Act
            var result = new AppSettingsOptionsValidator().Validate(null, settings);

            // Assert
            result.Succeeded.Should().BeTrue();
        }

        private AppSettings CreateSettings() => new()
        {
            LocalStoragePath = _backupDirectory
        };
    }
}
