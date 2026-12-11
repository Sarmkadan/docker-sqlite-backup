#nullable enable

using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using DockerSqliteBackup.Configuration;
using DockerSqliteBackup.Domain;
using DockerSqliteBackup.Events;
using DockerSqliteBackup.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using ArgumentNullException = System.ArgumentNullException;
using ArgumentException = System.ArgumentException;

namespace DockerSqliteBackup.Services;

/// <summary>
/// Storage backend implementation for AWS S3 storage.
/// </summary>
public sealed class S3StorageBackend : IStorageBackend
{
    private readonly ILogger<S3StorageBackend> _logger;
    private readonly IBackupEventPublisher _eventPublisher;
    private readonly IOptions<AppSettings> _appSettings;
    private readonly Func<S3Configuration, IAmazonS3> _clientFactory;

    public S3StorageBackend(ILogger<S3StorageBackend> logger, IBackupEventPublisher eventPublisher, IOptions<AppSettings> appSettings)
        : this(logger, eventPublisher, appSettings, CreateS3Client)
    {
    }

    internal S3StorageBackend(
        ILogger<S3StorageBackend> logger,
        IBackupEventPublisher eventPublisher,
        IOptions<AppSettings> appSettings,
        Func<S3Configuration, IAmazonS3> clientFactory)
    {
        _logger = logger;
        _eventPublisher = eventPublisher;
        _appSettings = appSettings;
        _clientFactory = clientFactory;
    }

    public async Task<string> UploadBackupAsync(string filePath, StorageConfiguration config)
    {
        if (filePath == null)
        {
            throw new ArgumentNullException(nameof(filePath));
        }

        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException(nameof(filePath), "File path cannot be null or whitespace.");
        }

        if (!File.Exists(filePath))
        {
            _logger.LogWarning("File not found: {FilePath}", filePath);
            throw new LocalStorageException($"File not found: {filePath}");
        }

        if (config is not S3Configuration s3Config)
        {
            throw new ArgumentException("Configuration must be S3Configuration for S3StorageBackend", nameof(config));
        }

        try
        {
            _logger.LogInformation("Uploading backup to S3: {FilePath}", filePath);
            return await UploadToS3Async(filePath, s3Config);
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            _logger.LogError(ex, "Failed to upload backup to S3: {FilePath}", filePath);
            throw new S3StorageException("Failed to upload backup to S3", ex);
        }
    }

    public async Task<string> DownloadBackupAsync(string storagePath, StorageConfiguration config)
    {
        if (storagePath == null)
        {
            throw new ArgumentNullException(nameof(storagePath));
        }

        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        if (string.IsNullOrWhiteSpace(storagePath))
        {
            throw new ArgumentException(nameof(storagePath), "Storage path cannot be null or whitespace.");
        }

        if (config is not S3Configuration s3Config)
        {
            throw new ArgumentException("Configuration must be S3Configuration for S3StorageBackend", nameof(config));
        }

        var tempFile = Path.Combine(Path.GetTempPath(), Path.GetFileName(storagePath));

        try
        {
            await DownloadFromS3Async(storagePath, tempFile, s3Config);
            _logger.LogInformation("Successfully downloaded backup from S3: {StoragePath}", storagePath);
            return tempFile;
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw new S3StorageException("Failed to download backup from S3", ex);
        }
    }

    public async Task DeleteBackupAsync(string storagePath, StorageConfiguration config)
    {
        if (storagePath == null)
        {
            throw new ArgumentNullException(nameof(storagePath));
        }

        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        if (config is not S3Configuration s3Config)
        {
            throw new ArgumentException("Configuration must be S3Configuration for S3StorageBackend", nameof(config));
        }

        try
        {
            await DeleteFromS3Async(storagePath, s3Config);
            _logger.LogInformation("Successfully deleted backup from S3: {StoragePath}", storagePath);
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw new S3StorageException("Failed to delete backup from S3", ex);
        }
    }

    public async Task<IEnumerable<(string Path, long Size, DateTime Modified)>> ListBackupsAsync(StorageConfiguration config)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        if (config is not S3Configuration s3Config)
        {
            throw new ArgumentException("Configuration must be S3Configuration for S3StorageBackend", nameof(config));
        }

        try
        {
            return await ListS3BackupsAsync(s3Config);
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw new S3StorageException("Failed to list S3 backups", ex);
        }
    }

    public async Task<bool> TestConnectionAsync(StorageConfiguration config)
    {
        if (config == null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        if (config is not S3Configuration s3Config)
        {
            throw new ArgumentException("Configuration must be S3Configuration for S3StorageBackend", nameof(config));
        }

        try
        {
            // Probe only the configured bucket: ListBuckets needs account-wide permissions that bucket-scoped credentials lack.
            using var client = _clientFactory(s3Config);
            await client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = s3Config.BucketName,
                MaxKeys = 1
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<long> GetAvailableSpaceAsync(StorageConfiguration config)
    {
        // S3 doesn't have a concept of "available space" in the same way as local storage
        // Return long.MaxValue to indicate unlimited space
        await Task.CompletedTask;
        return long.MaxValue;
    }

    private async Task<T> ExecuteWithRetryAsync<T>(Func<Task<T>> operation)
    {
        int maxAttempts = 3;
        int delayMs = 1000;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (AmazonS3Exception ex) when (IsTransient(ex) && attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "Transient S3 error on attempt {Attempt}. Retrying...", attempt);
                
                await _eventPublisher.PublishAsync(new BackupRetryEvent 
                { 
                    AttemptNumber = attempt,
                    PreviousError = ex.Message
                });
                
                await Task.Delay(delayMs);
                delayMs *= 2;
            }
            catch (AmazonS3Exception ex)
            {
                throw new S3StorageException(ex.Message, ex, IsTransient(ex));
            }
        }
        return await operation(); // Should not reach here
    }

    private static bool IsTransient(AmazonS3Exception ex)
    {
        return ex.StatusCode == System.Net.HttpStatusCode.InternalServerError ||
               ex.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable ||
               ex.StatusCode == System.Net.HttpStatusCode.GatewayTimeout ||
               ex.ErrorCode == "SlowDown" ||
               ex.ErrorCode == "Throttling" ||
               ex.ErrorCode == "RequestTimeout";
    }

    private async Task<string> UploadToS3Async(string filePath, S3Configuration config)
    {
        return await ExecuteWithRetryAsync(async () =>
        {
            using var s3Client = _clientFactory(config);
            var fileName = Path.GetFileName(filePath);
            var key = Path.Combine(config.ObjectKeyPrefix, fileName).Replace("\\", "/");
            var serverSideEncryptionMethod = config.EnableServerSideEncryption ? ServerSideEncryptionMethod.AES256 : null;
            var storageClass = S3StorageClass.FindValue(
                string.IsNullOrWhiteSpace(config.StorageClass) ? "STANDARD" : config.StorageClass);

            if (_appSettings.Value.EnableStreamingS3Uploads)
            {
                // TransferUtility switches to multipart upload for files larger than PartSize, which avoids the
                // 5 GB single-PUT limit and retries individual parts instead of re-sending the whole file.
                using var transferUtility = new TransferUtility(s3Client);
                var uploadRequest = new TransferUtilityUploadRequest
                {
                    BucketName = config.BucketName,
                    Key = key,
                    FilePath = filePath,
                    PartSize = _appSettings.Value.S3MultipartPartSizeBytes,
                    ServerSideEncryptionMethod = serverSideEncryptionMethod,
                    StorageClass = storageClass
                };

                await transferUtility.UploadAsync(uploadRequest);
            }
            else
            {
                var request = new PutObjectRequest
                {
                    BucketName = config.BucketName,
                    Key = key,
                    FilePath = filePath,
                    ServerSideEncryptionMethod = serverSideEncryptionMethod,
                    StorageClass = storageClass
                };

                await s3Client.PutObjectAsync(request);
            }

            _logger.LogInformation("Successfully uploaded backup to S3: {Key}", key);

            return key;
        });
    }

    private async Task DownloadFromS3Async(string s3Key, string localPath, S3Configuration config)
    {
        using var s3Client = CreateS3Client(config);
        var request = new GetObjectRequest
        {
            BucketName = config.BucketName,
            Key = s3Key
        };

        using var response = await s3Client.GetObjectAsync(request);
        await response.WriteResponseStreamToFileAsync(localPath, false, CancellationToken.None);
    }

    private async Task DeleteFromS3Async(string s3Key, S3Configuration config)
    {
        using var s3Client = CreateS3Client(config);
        var request = new DeleteObjectRequest
        {
            BucketName = config.BucketName,
            Key = s3Key
        };

        await s3Client.DeleteObjectAsync(request);
    }

    private async Task<IEnumerable<(string, long, DateTime)>> ListS3BackupsAsync(S3Configuration config)
    {
        using var s3Client = _clientFactory(config);
        var backups = new List<(string, long, DateTime)>();
        string? continuationToken = null;

        do
        {
            var request = new ListObjectsV2Request
            {
                BucketName = config.BucketName,
                Prefix = config.ObjectKeyPrefix,
                ContinuationToken = continuationToken
            };

            var response = await s3Client.ListObjectsV2Async(request);
            if (response.S3Objects != null)
            {
                backups.AddRange(response.S3Objects.Select(obj =>
                    (obj.Key, obj.Size, obj.LastModified.ToUniversalTime())));
            }

            continuationToken = response.IsTruncated && !string.IsNullOrEmpty(response.NextContinuationToken)
                ? response.NextContinuationToken
                : null;
        }
        while (continuationToken != null);

        return backups;
    }

    internal static AmazonS3Config BuildClientConfig(S3Configuration config)
    {
        var s3Config = new AmazonS3Config
        {
            RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(config.RegionName ?? "us-east-1")
        };

        if (!string.IsNullOrEmpty(config.CustomEndpoint))
        {
            s3Config.ServiceURL = config.CustomEndpoint;
            // S3-compatible endpoints such as MinIO do not resolve virtual-host style bucket DNS names.
            s3Config.ForcePathStyle = true;
        }

        return s3Config;
    }

    private static AmazonS3Client CreateS3Client(S3Configuration config)
    {
        return new AmazonS3Client(config.AccessKeyId, config.SecretAccessKey, BuildClientConfig(config));
    }
}