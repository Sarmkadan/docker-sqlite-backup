using System.Globalization;
using DockerSqliteBackup.Health;
using FluentAssertions;
using Xunit;

namespace DockerSqliteBackup.Tests.Health
{
    /// <summary>
    /// Tests for <see cref="HealthStatusStore"/>, covering path resolution, load fallbacks,
    /// atomic save behaviour, read-modify-write updates and concurrent access.
    /// </summary>
    public class HealthStatusStoreTests : IDisposable
    {
        private readonly string _tempDirectory =
            Path.Combine(Path.GetTempPath(), "health-status-store-tests-" + Guid.NewGuid().ToString("N"));

        /// <summary>
        /// Creates a store backed by <c>status.json</c> inside the per-test temporary directory.
        /// </summary>
        private HealthStatusStore CreateStore() => new(Path.Combine(_tempDirectory, "status.json"));

        /// <summary>
        /// Returns the full path of the status file inside the per-test temporary directory.
        /// </summary>
        private string StatusFile => Path.Combine(_tempDirectory, "status.json");

        public void Dispose()
        {
            if (Directory.Exists(_tempDirectory))
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
        }

        [Fact]
        public void Constructor_NullPath_ThrowsArgumentException()
        {
            var act = () => new HealthStatusStore(null!);

            act.Should().Throw<ArgumentException>();
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void Constructor_WhitespacePath_ThrowsArgumentException(string path)
        {
            var act = () => new HealthStatusStore(path);

            act.Should().Throw<ArgumentException>();
        }

        [Fact]
        public void Constructor_RelativePath_ResolvesAgainstBaseDirectory()
        {
            var sut = new HealthStatusStore("health-status-relative.json");

            sut.StatusFilePath.Should().Be(Path.Combine(AppContext.BaseDirectory, "health-status-relative.json"));
        }

        [Fact]
        public void Constructor_RootedPath_KeepsPathUnchanged()
        {
            var sut = new HealthStatusStore(StatusFile);

            sut.StatusFilePath.Should().Be(StatusFile);
        }

        [Fact]
        public void Load_MissingFile_ReturnsNull()
        {
            var sut = CreateStore();

            sut.Load().Should().BeNull();
        }

        [Fact]
        public void Load_InvalidJson_ReturnsNull()
        {
            Directory.CreateDirectory(_tempDirectory);
            File.WriteAllText(StatusFile, "{ this is not json");

            var sut = CreateStore();

            sut.Load().Should().BeNull();
        }

        [Fact]
        public void Load_EmptyFile_ReturnsNull()
        {
            Directory.CreateDirectory(_tempDirectory);
            File.WriteAllText(StatusFile, string.Empty);

            var sut = CreateStore();

            sut.Load().Should().BeNull();
        }

        [Fact]
        public void Save_NullSnapshot_ThrowsArgumentNullException()
        {
            var sut = CreateStore();

            var act = () => sut.Save(null!);

            act.Should().Throw<ArgumentNullException>();
        }

        [Fact]
        public void Save_MissingParentDirectory_CreatesDirectory()
        {
            var nested = Path.Combine(_tempDirectory, "nested", "deeper", "status.json");
            var sut = new HealthStatusStore(nested);

            sut.Save(new HealthStatusSnapshot());

            File.Exists(nested).Should().BeTrue();
        }

        [Fact]
        public void Save_ThenLoad_RoundTripsEveryProperty()
        {
            var completedAt = new DateTime(2026, 12, 10, 8, 30, 15, DateTimeKind.Utc).AddTicks(1234567);
            var failedAt = new DateTime(2026, 12, 9, 22, 5, 1, DateTimeKind.Utc).AddTicks(7654321);
            var verifiedAt = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
            var snapshot = new HealthStatusSnapshot
            {
                LastBackupCompletedAt = completedAt,
                LastBackupCompletedCronExpression = "0 0 */6 * * *",
                LastBackupFailedAt = failedAt,
                LastBackupFailedMessage = "Disk full",
                LastRestoreVerificationAt = verifiedAt,
                LastRestoreVerificationPassed = false,
                LastRestoreVerificationMessage = "[IntegrityCheckFailed] database disk image is malformed"
            };
            var sut = CreateStore();

            sut.Save(snapshot);
            var loaded = sut.Load();

            loaded.Should().NotBeNull();
            loaded!.LastBackupCompletedAt.Should().Be(completedAt);
            loaded.LastBackupCompletedCronExpression.Should().Be("0 0 */6 * * *");
            loaded.LastBackupFailedAt.Should().Be(failedAt);
            loaded.LastBackupFailedMessage.Should().Be("Disk full");
            loaded.LastRestoreVerificationAt.Should().Be(verifiedAt);
            loaded.LastRestoreVerificationPassed.Should().BeFalse();
            loaded.LastRestoreVerificationMessage.Should().Be("[IntegrityCheckFailed] database disk image is malformed");
        }

        [Fact]
        public void Save_NullableProperties_RoundTripAsNull()
        {
            var sut = CreateStore();

            sut.Save(new HealthStatusSnapshot { LastRestoreVerificationPassed = true });
            var loaded = sut.Load();

            loaded.Should().NotBeNull();
            loaded!.LastBackupCompletedAt.Should().BeNull();
            loaded.LastBackupCompletedCronExpression.Should().BeNull();
            loaded.LastBackupFailedAt.Should().BeNull();
            loaded.LastBackupFailedMessage.Should().BeNull();
            loaded.LastRestoreVerificationAt.Should().BeNull();
            loaded.LastRestoreVerificationPassed.Should().BeTrue();
            loaded.LastRestoreVerificationMessage.Should().BeNull();
        }

        [Fact]
        public void Save_ExistingFile_OverwritesContent()
        {
            var sut = CreateStore();
            sut.Save(new HealthStatusSnapshot { LastBackupFailedMessage = "first" });

            sut.Save(new HealthStatusSnapshot { LastBackupFailedMessage = "second" });

            sut.Load()!.LastBackupFailedMessage.Should().Be("second");
        }

        [Fact]
        public void Save_Success_LeavesNoTempFilesBehind()
        {
            var sut = CreateStore();

            sut.Save(new HealthStatusSnapshot { LastBackupCompletedAt = DateTime.UtcNow });

            Directory.GetFiles(_tempDirectory, "*.tmp-*").Should().BeEmpty();
        }

        [Fact]
        public void Update_MissingFile_StartsFromFreshSnapshotAndAppliesMutation()
        {
            var sut = CreateStore();

            sut.Update(snapshot => snapshot.LastBackupFailedMessage = "created by update");

            var loaded = sut.Load();
            loaded.Should().NotBeNull();
            loaded!.LastBackupFailedMessage.Should().Be("created by update");
            loaded.LastBackupCompletedAt.Should().BeNull();
            loaded.LastRestoreVerificationPassed.Should().BeNull();
        }

        [Fact]
        public void Update_ExistingFile_PreservesUntouchedFields()
        {
            var completedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
            var sut = CreateStore();
            sut.Save(new HealthStatusSnapshot { LastBackupCompletedAt = completedAt });

            sut.Update(snapshot => snapshot.LastBackupFailedMessage = "boom");

            var loaded = sut.Load()!;
            loaded.LastBackupCompletedAt.Should().Be(completedAt);
            loaded.LastBackupFailedMessage.Should().Be("boom");
        }

        [Fact]
        public void Update_NullMutation_ThrowsArgumentNullException()
        {
            var sut = CreateStore();

            var act = () => sut.Update(null!);

            act.Should().Throw<ArgumentNullException>();
        }

        [Fact]
        public void Update_InvalidJsonFile_StartsFromFreshSnapshot()
        {
            Directory.CreateDirectory(_tempDirectory);
            File.WriteAllText(StatusFile, "not json at all");
            var sut = CreateStore();

            sut.Update(snapshot => snapshot.LastRestoreVerificationPassed = true);

            var loaded = sut.Load();
            loaded.Should().NotBeNull();
            loaded!.LastRestoreVerificationPassed.Should().BeTrue();
            loaded.LastBackupFailedAt.Should().BeNull();
        }

        [Fact]
        public void Update_ParallelDistinctFields_KeepsEveryFieldAndValidFile()
        {
            var completedAt = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
            var failedAt = new DateTime(2026, 12, 10, 8, 1, 0, DateTimeKind.Utc);
            var verifiedAt = new DateTime(2026, 12, 10, 8, 2, 0, DateTimeKind.Utc);
            var sut = CreateStore();

            var mutations = new Action<HealthStatusSnapshot>[]
            {
                s => s.LastBackupCompletedAt = completedAt,
                s => s.LastBackupCompletedCronExpression = "0 0 * * * *",
                s => s.LastBackupFailedAt = failedAt,
                s => s.LastBackupFailedMessage = "Disk full",
                s => s.LastRestoreVerificationAt = verifiedAt,
                s => s.LastRestoreVerificationPassed = true,
                s => s.LastRestoreVerificationMessage = "ok"
            };

            Parallel.For(0, 50, i => sut.Update(mutations[i % mutations.Length]));

            var loaded = sut.Load();
            loaded.Should().NotBeNull();
            loaded!.LastBackupCompletedAt.Should().Be(completedAt);
            loaded.LastBackupCompletedCronExpression.Should().Be("0 0 * * * *");
            loaded.LastBackupFailedAt.Should().Be(failedAt);
            loaded.LastBackupFailedMessage.Should().Be("Disk full");
            loaded.LastRestoreVerificationAt.Should().Be(verifiedAt);
            loaded.LastRestoreVerificationPassed.Should().BeTrue();
            loaded.LastRestoreVerificationMessage.Should().Be("ok");
            Directory.GetFiles(_tempDirectory, "*.tmp-*").Should().BeEmpty();
        }

        [Fact]
        public void Update_ParallelIncrements_LosesNoUpdates()
        {
            // The snapshot has no integer counter, so the verification message holds the count.
            var sut = CreateStore();

            Parallel.For(0, 50, _ => sut.Update(snapshot =>
            {
                var current = int.Parse(snapshot.LastRestoreVerificationMessage ?? "0", CultureInfo.InvariantCulture);
                snapshot.LastRestoreVerificationMessage = (current + 1).ToString(CultureInfo.InvariantCulture);
            }));

            var loaded = sut.Load();
            loaded.Should().NotBeNull();
            loaded!.LastRestoreVerificationMessage.Should().Be("50");
            Directory.GetFiles(_tempDirectory, "*.tmp-*").Should().BeEmpty();
        }
    }
}
