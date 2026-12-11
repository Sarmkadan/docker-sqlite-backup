using Xunit;
using Moq;
using FluentAssertions;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Services;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Events;
using DockerSqliteBackup.Exceptions;

namespace DockerSqliteBackup.Tests;

public class S3StorageBackendTests
{
    private readonly Mock<ILogger<S3StorageBackend>> _loggerMock;
    private readonly Mock<IBackupEventPublisher> _eventPublisherMock;
    private readonly S3StorageBackend _s3StorageBackend;

    public S3StorageBackendTests()
    {
        _loggerMock = new Mock<ILogger<S3StorageBackend>>();
        _eventPublisherMock = new Mock<IBackupEventPublisher>();
        _s3StorageBackend = new S3StorageBackend(_loggerMock.Object, _eventPublisherMock.Object, Options.Create(new AppSettings()));
    }

    private S3StorageBackend CreateBackend(IAmazonS3 client) =>
        new(_loggerMock.Object, _eventPublisherMock.Object, Options.Create(new AppSettings()), _ => client);

    [Fact]
    public async Task GetAvailableSpaceAsync_ReturnsMaxValue()
    {
        var config = new S3Configuration();
        var result = await _s3StorageBackend.GetAvailableSpaceAsync(config);
        result.Should().Be(long.MaxValue);
    }

    [Fact]
    public async Task UploadBackupAsync_ThrowsArgumentNullException_WhenFilePathIsNull()
    {
        await Assert.ThrowsAsync<System.ArgumentNullException>(() => _s3StorageBackend.UploadBackupAsync(null!, new S3Configuration()));
    }

    [Fact]
    public async Task UploadBackupAsync_ThrowsArgumentException_WhenFilePathIsInvalid()
    {
        var config = new S3Configuration();
        await Assert.ThrowsAsync<System.ArgumentException>(() => _s3StorageBackend.UploadBackupAsync("", config));
    }

    [Fact]
    public async Task UploadBackupAsync_ThrowsLocalStorageException_WhenFileDoesNotExist()
    {
        var config = new S3Configuration();
        await Assert.ThrowsAsync<LocalStorageException>(() => _s3StorageBackend.UploadBackupAsync("nonexistent_file.db", config));
    }

    [Fact]
    public async Task DownloadBackupAsync_ThrowsArgumentNullException_WhenStoragePathIsNull()
    {
        await Assert.ThrowsAsync<System.ArgumentNullException>(() => _s3StorageBackend.DownloadBackupAsync(null!, new S3Configuration()));
    }

    [Fact]
    public async Task DeleteBackupAsync_ThrowsArgumentNullException_WhenStoragePathIsNull()
    {
        await Assert.ThrowsAsync<System.ArgumentNullException>(() => _s3StorageBackend.DeleteBackupAsync(null!, new S3Configuration()));
    }

    [Fact]
    public async Task ListBackupsAsync_ThrowsArgumentNullException_WhenConfigIsNull()
    {
        await Assert.ThrowsAsync<System.ArgumentNullException>(() => _s3StorageBackend.ListBackupsAsync(null!));
    }

    [Fact]
    public async Task TestConnectionAsync_ThrowsArgumentNullException_WhenConfigIsNull()
    {
        await Assert.ThrowsAsync<System.ArgumentNullException>(() => _s3StorageBackend.TestConnectionAsync(null!));
    }

    [Fact]
    public async Task ListBackupsAsync_ReturnsKeysFromAllPages_WhenResultIsTruncated()
    {
        var client = new Mock<IAmazonS3>();
        client.Setup(c => c.ListObjectsV2Async(
                It.Is<ListObjectsV2Request>(r => r.ContinuationToken == null), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListObjectsV2Response
            {
                IsTruncated = true,
                NextContinuationToken = "page-2",
                S3Objects = new List<S3Object>
                {
                    new() { Key = "backups/a.db", Size = 1, LastModified = DateTime.UtcNow },
                    new() { Key = "backups/b.db", Size = 2, LastModified = DateTime.UtcNow }
                }
            });
        client.Setup(c => c.ListObjectsV2Async(
                It.Is<ListObjectsV2Request>(r => r.ContinuationToken == "page-2"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListObjectsV2Response
            {
                IsTruncated = false,
                S3Objects = new List<S3Object>
                {
                    new() { Key = "backups/c.db", Size = 3, LastModified = DateTime.UtcNow }
                }
            });

        var result = await CreateBackend(client.Object).ListBackupsAsync(new S3Configuration { BucketName = "bucket" });

        result.Select(r => r.Path).Should().Equal("backups/a.db", "backups/b.db", "backups/c.db");
    }

    [Fact]
    public async Task ListBackupsAsync_ReturnsEmpty_WhenS3ObjectsIsNull()
    {
        var client = new Mock<IAmazonS3>();
        client.Setup(c => c.ListObjectsV2Async(It.IsAny<ListObjectsV2Request>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListObjectsV2Response { IsTruncated = false, S3Objects = null! });

        var result = await CreateBackend(client.Object).ListBackupsAsync(new S3Configuration { BucketName = "bucket" });

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task TestConnectionAsync_ProbesConfiguredBucket_WithoutListingAllBuckets()
    {
        var client = new Mock<IAmazonS3>();
        client.Setup(c => c.ListObjectsV2Async(It.IsAny<ListObjectsV2Request>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListObjectsV2Response { IsTruncated = false });

        var result = await CreateBackend(client.Object).TestConnectionAsync(new S3Configuration { BucketName = "bucket" });

        result.Should().BeTrue();
        client.Verify(c => c.ListObjectsV2Async(
            It.Is<ListObjectsV2Request>(r => r.BucketName == "bucket" && r.MaxKeys == 1),
            It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.ListBucketsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void BuildClientConfig_EnablesPathStyle_WhenCustomEndpointIsSet()
    {
        var config = new S3Configuration { CustomEndpoint = "https://minio.example.internal:9000" };

        var clientConfig = S3StorageBackend.BuildClientConfig(config);

        clientConfig.ForcePathStyle.Should().BeTrue();
        clientConfig.ServiceURL.Should().StartWith("https://minio.example.internal:9000");
    }

    [Fact]
    public void BuildClientConfig_LeavesPathStyleDisabled_WhenCustomEndpointIsNotSet()
    {
        var clientConfig = S3StorageBackend.BuildClientConfig(new S3Configuration());

        clientConfig.ForcePathStyle.Should().BeFalse();
    }
}
