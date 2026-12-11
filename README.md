# Docker SQLite Backup

.NET 10 worker service that automates SQLite backups inside Docker: cron scheduling, compression, AES encryption, checksum/integrity verification, rotation, and upload to local/S3/Azure storage.

## Quick Start

The easiest way to get started is using `docker-compose`:

```yaml
version: '3.8'
services:
  sqlite-backup:
    build:
      context: .
      dockerfile: Dockerfile
    image: sqlite-backup:latest
    container_name: sqlite-backup
    restart: unless-stopped
    ports:
      - "8080:8080"
    environment:
      ASPNETCORE_ENVIRONMENT: Development
      ASPNETCORE_URLS: "http://0.0.0.0:8080"
      AppSettings__DatabasePath: /data/app.db
      AppSettings__LocalStoragePath: /backups
      AppSettings__MaxConcurrentBackups: "3"
      AppSettings__BackupTimeoutSeconds: "3600"
      AppSettings__EnableVerificationByDefault: "true"
      AppSettings__RetentionDays: "30"
      AppSettings__MaxBackupCount: "10"
      Schedules__0__Name: app
      Schedules__0__DatabasePath: /data/app.db
      Schedules__0__CronExpression: "0 2 * * *"
      Logging__LogLevel__Default: "Information"
    volumes:
      - ./data:/data
      - ./backups:/backups
      - ./appsettings.json:/app/appsettings.json:ro
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:8080/health"]
      interval: 30s
      timeout: 10s
      retries: 3
      start_period: 10s
    networks:
      - backup-network

networks:
  backup-network:
    driver: bridge
```

### Required Environment Variables

The following environment variables are used (with defaults as shown in the docker-compose.yml):

- `AppSettings__DatabasePath`: Path to the SQLite database file (default: `/data/app.db`)
- `AppSettings__LocalStoragePath`: Directory that holds the backups. An absolute path is used as is. A relative path is resolved against the application directory (`AppContext.BaseDirectory`), so the default `backups` is `<application directory>/backups`. The Compose files set `/backups`, which is the mounted volume.
- `AppSettings__MaxConcurrentBackups`: Maximum number of concurrent backups (default: `3`)
- `AppSettings__BackupTimeoutSeconds`: Timeout for each backup in seconds (default: `3600`)
- `AppSettings__EnableVerificationByDefault`: Whether to enable verification by default (default: `true`)
- `AppSettings__RetentionDays`: Number of days to retain backups (default: `30`)
- `AppSettings__MaxBackupCount`: Maximum number of backups to retain (default: `10`)
- `AppSettings__DryRun`: Log the actions each schedule would take (backup, destination, rotation deletions) without writing, uploading, or deleting anything (default: `false`)
- `Logging__LogLevel__Default`: Default log level (default: `Information`)
- `Schedules__0__Name`, `Schedules__0__DatabasePath`, `Schedules__0__CronExpression`: the first backup schedule. Without at least one schedule nothing is backed up. See [Schedules](#schedules).

### Verifying the First Backup

After starting the stack with `docker compose up -d`, you can verify the first backup by:

1. Checking the logs: `docker compose logs -f sqlite-backup`
2. Looking for a log entry indicating a backup has been started and completed.
3. Checking the backups directory: `ls -la ./backups` (on the host) should show a backup file.

Alternatively, you can check the health endpoint: `curl http://localhost:8080/health` should return a 200 OK when the service is healthy.

## Schedules

Backups run for the entries of the `Schedules` configuration array. On every start, before the backup worker begins, each entry is created or updated:

```json
"Schedules": [
  {
    "Name": "app",
    "DatabasePath": "/data/app.db",
    "CronExpression": "0 2 * * *",
    "VerifyAfterBackup": true,
    "RetentionDays": 30,
    "MaxBackupCount": 10
  }
]
```

The same entry as environment variables (the application reads the `BACKUP_` prefix; the Quick Start uses the unprefixed form `Schedules__0__Name`, which is equivalent):

```bash
BACKUP_Schedules__0__Name=app
BACKUP_Schedules__0__DatabasePath=/data/app.db
BACKUP_Schedules__0__CronExpression="0 2 * * *"
```

- `Name` (required): unique, compared case-insensitively. It identifies the schedule across restarts and names its backup subdirectory.
- `DatabasePath` (required): the SQLite file to back up. Rewritten on every start.
- `CronExpression` (required): five fields. Rewritten on every start when it differs from the stored value.
- `VerifyAfterBackup`, `RetentionDays` (1 to 3650) and `MaxBackupCount` (at least 1) are optional. When omitted they default to `AppSettings__EnableVerificationByDefault`, `AppSettings__RetentionDays` and `AppSettings__MaxBackupCount`. They are applied only when the schedule is created.

On every start:

- A name with no matching schedule creates one, together with a rotation policy (see [Retention configuration](#retention-configuration)).
- A matching schedule has `DatabasePath` and `CronExpression` rewritten when they differ. Its `Id`, `LastBackupAt` and other settings are kept.
- Schedules in the database that are not listed in configuration are left unchanged.
- An invalid entry (blank or duplicate name, blank path, invalid cron expression, retention or count out of range) stops startup with an `OptionsValidationException` that names the entry, such as `Schedules[0].CronExpression`.

## Restore a backup

Backups are plain files in the local storage directory (`AppSettings__LocalStoragePath`, `/backups` in the container, `./backups` on the host). Each schedule has its own subdirectory, `<storage directory>/<schedule name>/`. The schedule name is sanitized for use as a directory name. File names follow `backup_<yyyy-MM-dd_HH-mm-ss>.sqlite`, where the timestamp is UTC. Encrypted backups add an `.enc` suffix and compressed backups add a `.gz` suffix, in that order (for example `backup_<timestamp>.sqlite.enc.gz`).

Backups created before `LocalStoragePath` was honoured were written to `/app/backups/<schedule name>/` inside the container, not to the `/backups` volume. They are not moved. Their `BackupResult.BackupFilePath` values are absolute, so the application still reaches them at that path while the container exists. Copy them out with `docker cp` before the container is recreated, because that location is not persisted.

There is no restore command in the CLI. Restoring is a manual file copy with the application stopped.

1. **List the backups** for a schedule (newest first):

   ```bash
   ls -lt ./backups/<schedule>
   # or from inside the container
   docker compose exec sqlite-backup ls -lt /backups/<schedule>
   ```

2. **Prepare the file.** Decompress `.gz` backups and check the result:

   ```bash
   gunzip -k ./backups/<schedule>/backup_<timestamp>.sqlite.gz
   sqlite3 ./backups/<schedule>/backup_<timestamp>.sqlite "PRAGMA integrity_check;"   # expect: ok
   ```

   `.enc` backups must be decrypted with the application's encryption key (`BACKUP_ENCRYPTION_KEY`) before they can be used. See `docs/encryption.md`.

3. **Stop the application** that uses the database, so it is not writing while you copy:

   ```bash
   docker compose stop <app-service>
   ```

4. **Keep the current database and copy the backup into the data volume.** The example below uses the `./data:/data` bind mount from the Quick Start, where the database path is `/data/app.db`:

   ```bash
   cp ./data/app.db ./data/app.db.pre-restore 2>/dev/null || true
   cp ./backups/<schedule>/backup_<timestamp>.sqlite ./data/app.db
   rm -f ./data/app.db-wal ./data/app.db-shm   # stale WAL files from the old database, if present
   ```

   If the data is in a named volume rather than a bind mount, use `docker cp ./backups/<schedule>/<file> <app-container>:/data/app.db` while the container is stopped.

5. **Restart the application:**

   ```bash
   docker compose start <app-service>
   # or: docker compose up -d <app-service>
   ```

## Retention configuration

**Current behaviour:**

- Deletion happens during rotation. Rotation uses one `RotationPolicy` row per backup schedule, stored in the `RotationPolicies` table. If a schedule has no row, rotation does nothing.
- For each entry in `Schedules`, a policy row is saved when its schedule has none: `Strategy` `Combined`, `MaxAgeDays` set to the entry's retention days, `MaxBackupCount` set to the entry's maximum count, and `MinimumBackupCount` set to the smaller of `3` and `MaxBackupCount`. A policy that already exists is never overwritten by this seeding, so manual edits are kept.
- `AppSettings__RetentionDays` and `AppSettings__MaxBackupCount` are the defaults for entries that do not set their own values. They apply only when the schedule is created; changing them later does not change existing schedules or policies.
- To change the rotation of an existing schedule, save a new policy with `IRotationService.SaveRotationPolicyAsync` (see the examples below).
- `RetentionPolicy` (`src/Domain/RetentionPolicy.cs`) models daily, weekly and monthly tiers through `DailyRetentionDays`, `WeeklyRetentionWeeks`, `MonthlyRetentionMonths` and `MaxTotalStorageBytes`. It is bound from the `RetentionPolicy` configuration section and validated at startup (keep-counts and storage cap must not be negative; at least one tier must be greater than zero). Nothing enforces it at runtime, so setting these values does not change what gets deleted.

**`RotationPolicy` fields** (`src/Domain/RotationPolicy.cs`, saved with `IRotationService.SaveRotationPolicyAsync`):

| Field | Default | Meaning |
|---|---|---|
| `Strategy` | `2` (`Combined`) | `RotationStrategy` value: `0` MaxFileCount, `1` MaxAge, `2` Combined, `3` NoRotation |
| `MaxBackupCount` | `10` | Count limit for the count rule. `0` means unlimited |
| `MaxAgeDays` | `30` | Age limit in days for the age rule |
| `MinimumBackupCount` | `3` | The newest N backups are never deleted |
| `VerifyBeforeDeletion` | `false` | Only delete backups whose status is verified |
| `DeleteFailedBackups` | `true` | Delete failed backups during rotation |

**Example configurations** (C#, applied once per schedule; `schedule.Id` is the schedule's GUID):

Keep the newest 10 backups:

```csharp
await rotationService.SaveRotationPolicyAsync(new RotationPolicy
{
    ScheduleId = schedule.Id,
    Strategy = (int)RotationStrategy.MaxFileCount,
    MaxBackupCount = 10,
    MinimumBackupCount = 3
});
```

Keep 30 days of backups, always keeping at least 3:

```csharp
await rotationService.SaveRotationPolicyAsync(new RotationPolicy
{
    ScheduleId = schedule.Id,
    Strategy = (int)RotationStrategy.MaxAge,
    MaxAgeDays = 30,
    MinimumBackupCount = 3
});
```

Keep up to 14 backups and delete anything older than 30 days, deleting only verified backups:

```csharp
await rotationService.SaveRotationPolicyAsync(new RotationPolicy
{
    ScheduleId = schedule.Id,
    Strategy = (int)RotationStrategy.Combined,
    MaxBackupCount = 14,
    MaxAgeDays = 30,
    MinimumBackupCount = 7,
    VerifyBeforeDeletion = true
});
```

`RotationStrategy` is in `DockerSqliteBackup.Constants`, and `RotationPolicy` is in `DockerSqliteBackup.Domain`. A 7-daily / 4-weekly layout is not expressible with `RotationPolicy` alone. It is the shape `RetentionPolicy` describes, but that class is not wired up yet.

## ScheduleService

`src/Services/ScheduleService.cs` - manages CRUD operations and lifecycle for backup schedules. It validates schedule configuration and cron expressions (via the Cronos library) before persisting them through `IBackupRepository`.

### Scheduling model

Each `BackupSchedule` carries a cron expression (`CronExpression` field) that defines when a backup runs. The service validates the expression with `CronExpression.Parse` from Cronos. Next-execution time is computed relative to the schedule's `NextScheduledRunTime` (falling back to `DateTime.UtcNow`). Schedules have an `IsActive` flag toggled by activate/deactivate methods.

### Key public methods

| Method | Description |
|---|---|
| `CreateScheduleAsync(BackupSchedule)` | Validates the schedule and cron expression, sets timestamps, persists via repository. Throws `InvalidScheduleException` or `InvalidCronExpressionException` on bad input. |
| `CreateScheduleAsync(string name, string databasePath)` | Convenience overload - builds a `BackupSchedule` from name and path, delegates to the full create. |
| `UpdateScheduleAsync(BackupSchedule)` | Validates and persists changes. Throws `ScheduleException` on repository failure. |
| `DeleteScheduleAsync(Guid)` | Removes a schedule by ID. |
| `GetScheduleAsync(Guid)` | Returns a single schedule or `null`. |
| `GetActiveSchedulesAsync()` | Returns all schedules where `IsActive` is true. |
| `GetAllSchedulesAsync()` | Returns every schedule. |
| `ActivateScheduleAsync(Guid)` | Sets `IsActive = true` and updates the timestamp. |
| `DeactivateScheduleAsync(Guid)` | Sets `IsActive = false` and updates the timestamp. |
| `ValidateCronExpression(string)` | Returns `true` if the expression is parseable by Cronos. |
| `GetNextExecutionTime(BackupSchedule)` | Computes the next occurrence from the schedule's cron expression, or `null` on parse failure. |

## BackupService

`src/Services/BackupService.cs` - implements `IBackupService`. It runs one backup for a `BackupSchedule` and returns a `BackupResult`. It is registered as a singleton by `AddBackupServices`, and `BackupWorker` calls it for each due schedule.

### Purpose and pipeline position

`BackupService` is the file-level step of the backup pipeline. `ScheduleService` decides when a backup is due, and `BackupWorker` calls `ExecuteBackupAsync`. On success, the worker runs verification and rotation, updates `LastBackupAt`, and publishes `BackupCompletedEvent`. On failure, it publishes a failure event. `BackupService` itself does not verify backups, rotate old files, or send notifications.

`ExecuteBackupAsync` runs these steps in order:

1. **Validate** the schedule. A null schedule throws `ArgumentNullException`. An invalid schedule throws `InvalidScheduleException`. A missing database file throws `DatabaseAccessException`.
2. **Choose a path** of `<storage root>/<schedule name>/backup_<yyyy-MM-dd_HH-mm-ss>.sqlite`, where the storage root comes from `AppSettings.LocalStoragePath` through `AppSettingsExtensions.GetLocalBackupRoot`. An absolute path is used as is, and a relative path is resolved against `AppContext.BaseDirectory`. The schedule name is sanitized for use as a directory name. A name that would resolve to the storage root or its parent (`.` or `..`) throws `InvalidScheduleException`. The directory is created if needed.
3. **Snapshot** the database. Full mode copies the database with the SQLite Online Backup API from a read-only connection. Incremental mode (see below) first checkpoints the WAL.
4. **Encrypt** the file if `EnableEncryption` is set (AES-256, `.enc` suffix). The key is read from `BACKUP_ENCRYPTION_KEY`, then from `AppSettings.EncryptionKey`, and must be a Base64-encoded 32-byte value. Encryption fails closed: if `EnableEncryption` is set and no valid key is available, the plaintext snapshot is deleted, the backup throws a `ConfigurationException` that names the key source without its value, nothing is stored or uploaded, and a failed result is recorded. The host also refuses to start in this state (see `AppSettingsOptionsValidator`).
5. **Compress** the file with gzip (`.gz` suffix) if `CompressBackups` is set. If compression fails, the uncompressed file is kept and a warning is logged.
6. **Checksum** the final file with SHA-256 and record its size.
7. **Write a manifest** next to the backup as `<backup file>.meta.json`. This is best-effort: a failure is logged and the backup still succeeds.
8. **Upload** to remote storage if the schedule has a storage configuration that is not `LocalStorageConfiguration`. This goes through `IStorageService.UploadBackupAsync`. Upload errors are not caught, so the backup is marked failed. For S3, `IsStoredInS3` and `S3ObjectKey` are set on the result.
9. **Persist** the `BackupResult` in a `finally` block through `IBackupRepository.CreateBackupResultAsync`. A persistence failure is logged and not thrown.

If a step throws, the result's status is set to `Failed` with the error message and stack trace, and the exception is rethrown.

### Full and incremental modes

- **Full** (`BackupMode.Full`, the default): every run makes a complete snapshot.
- **Incremental** (`BackupMode.Incremental`): the service finds the most recent successful full result for the schedule, runs `PRAGMA wal_checkpoint(TRUNCATE)`, and copies the database again. The result's `BaseBackupResultId` is set to that full result. The file is still a complete copy of the current state, not a page-level diff. If no successful full backup exists, the run falls back to a full snapshot and the result's `BackupMode` is set to `Full`.

### Snapshot errors

When the Online Backup API fails, the behavior depends on the SQLite error code:

- `BUSY`, `LOCKED`, `IOERR`, or `NOTFOUND`: the Online Backup API call is retried from the start with bounded exponential backoff and jitter. The source connection waits up to `DatabaseCopyBusyTimeoutMs` for locks. A partial destination file is deleted before each retry. After the retries run out, `DatabaseAccessException` is thrown.
- `CORRUPT`: `DatabaseAccessException` is thrown immediately.
- Other SQLite errors (for example, a source that is not a SQLite file): `DatabaseAccessException` is thrown immediately, and the partial destination file is deleted. The service does not fall back to a raw file copy, because copying a WAL-mode database's main file without its `-wal` file can lose committed transactions.

### Key public methods

| Method | Description |
|---|---|
| `ExecuteBackupAsync(BackupSchedule, CancellationToken)` | Runs the pipeline above and returns the populated `BackupResult`. The token is accepted but not checked or forwarded inside the method, so the worker's timeout does not interrupt a copy that is already running. |
| `GetBackupHistoryAsync(Guid scheduleId, int limit = 10)` | Returns the schedule's results from the repository, as the repository orders them. |
| `GetBackupResultAsync(Guid backupResultId)` | Returns one result, or `null` if it does not exist. |
| `DeleteBackupAsync(Guid backupResultId)` | Deletes the local backup file if it exists and removes the repository record. It does not delete objects in remote storage. Throws `BackupException` if the result does not exist. |
| `CalculateBackupChecksumAsync(string filePath)` | Returns the lowercase hex SHA-256 of a file. Throws `FileNotFoundException` if the file is missing, and `BackupException` on other read failures. |

## RotationService

`src/Services/RotationService.cs` - implements `IRotationService`. It stores the rotation policy for a schedule, decides which backups the policy would delete, deletes them, and previews the space that would be freed. Field-level policy details are in [Retention configuration](#retention-configuration). The full method-by-method reference is in [`docs/RotationService.md`](docs/RotationService.md).

### Purpose and candidate selection

Candidates come from the backup history in `IBackupRepository`, not from a directory scan. The history is sorted by `StartedAt`, newest first. The newest `MinimumBackupCount` backups are never candidates. Each remaining backup is checked against the policy's strategy. `remainingCount` drops by one for each candidate, so the count rule applies to what is left.

### Rotation strategies

The `Strategy` field of `RotationPolicy` maps to `DockerSqliteBackup.Constants.RotationStrategy`:

| Value | Strategy | Rule for a candidate backup |
|---|---|---|
| `0` | `MaxFileCount` | Deleted when `MaxBackupCount > 0` and the remaining count is above `MaxBackupCount` (and above `MinimumBackupCount`). |
| `1` | `MaxAge` | Deleted when the backup is older than `MaxAgeDays` (and the remaining count is above `MinimumBackupCount`). |
| `2` | `Combined` | Deleted when either the count rule or the age rule matches. |
| `3` | `NoRotation` | Nothing is deleted by `ExecuteRotationAsync` or `PreviewRotationAsync`. |

Two options change which candidates are removed:

- `DeleteFailedBackups` deletes failed backups beyond `MinimumBackupCount` directly, without checking the strategy.
- `VerifyBeforeDeletion` keeps non-failed candidates whose `Status` is not `VerifiedSuccess`.

### Key public methods

| Method | Description |
|---|---|
| `ExecuteRotationAsync(Guid scheduleId)` | Deletes each candidate's file (if it exists) and its repository record. Returns the number of backups deleted. A failure on one backup is logged and skipped. Updates `LastRotatedAt`. Throws `ArgumentException` for an empty GUID. |
| `PreviewRotationAsync(Guid scheduleId)` | Dry run. Returns the candidate backups and their total size in bytes without deleting anything. |
| `GetBackupsForRotationAsync(Guid scheduleId)` | Returns the backups the current policy would delete. This is the shared candidate logic for execution, preview, and disk-space calculation. |
| `CalculateDiskSpaceFreedAsync(Guid scheduleId)` | Returns the sum of `BackupFileSizeBytes` over the candidates. |
| `GetRotationPolicyAsync(Guid scheduleId)` | Returns the stored policy, or `null` if none exists. |
| `SaveRotationPolicyAsync(RotationPolicy policy)` | Validates the policy with `IsValid()`, sets `LastModifiedAt`, and saves it. Throws `ValidationException` for an invalid policy and `RotationException` if the save fails. |

`NoRotation` is not handled the same way in every method. `GetBackupsForRotationAsync` and `CalculateDiskSpaceFreedAsync` do not check it, so with `DeleteFailedBackups` enabled they can report candidates that `ExecuteRotationAsync` will not delete. See [`docs/RotationService.md`](docs/RotationService.md#notes) for this and the other known limitations.

## VerificationService

`src/Services/VerificationService.cs` - implements `IVerificationService` as a sealed class. It checks that a backup file can be restored and that the restored SQLite database passes `PRAGMA integrity_check`, then counts its records. It is registered as a singleton by `AddBackupServices`. Nothing in `src/` calls `VerifyBackupAsync` at the moment, so verification runs only when a caller invokes it directly.

### Purpose and verification steps

`VerifyBackupAsync` runs these steps in order:

1. **Checksum**: `VerifyChecksumAsync` compares the file's SHA-256 with `BackupResult.Checksum`. A mismatch throws `BackupCorruptedException`. An empty expected checksum is skipped and passes.
2. **Restore** the file to a temporary location with `RestoreToTemporaryAsync` (see below).
3. **Integrity check** the restored file with `PerformIntegrityCheckAsync`. A failed result throws `IntegrityCheckFailedException`.
4. **Measure** the restored file. `DatabaseSizeBytes` is the file length. `RecordCount` is the sum of `COUNT(*)` over all user tables.
5. **Complete** the `RestoreVerification` with success and the message `Backup verification successful`. If an `IBackupEventPublisher` was supplied, publish `RestoreVerificationCompletedEvent`.

Any exception from these steps is caught and does not propagate. The verification is marked failed with `Verification failed: <message>`, `ErrorMessage` is set, and `RestoreVerificationFailedEvent` is published if a publisher was supplied. The failure stage is `ChecksumMismatch` for `BackupCorruptedException`, `IntegrityCheckFailed` for `IntegrityCheckFailedException`, `RestoreFailed` for `RestoreVerificationFailedException`, and `Unknown` for anything else.

The `finally` block deletes the temporary directory and logs a warning if deletion fails. The `RestoreVerification` is then saved through `IBackupRepository.SaveRestoreVerificationAsync` and returned, whether the verification passed or failed.

### Restore formats

`RestoreToTemporaryAsync` peels the trailing extensions off the backup file name one at a time, in whatever order they appear. It writes to `<temp>/sqlite-verify-<guid>/restore-check.sqlite`. Intermediate layers are written to the same directory and removed once the next layer is produced.

- `.enc`: decrypted with AES-256. The key is read from `BACKUP_ENCRYPTION_KEY`, then from `AppSettings.EncryptionKey`. A missing or invalid key throws `VerificationException`. A wrong key with a valid format is not detected here; decryption then fails with a padding error, or the later steps fail.
- `.gz`: decompressed with `GZipStream`.
- No known extension left: copied with `File.Copy`.

So `.sqlite`, `.sqlite.gz`, `.sqlite.enc`, `.sqlite.enc.gz` and `.sqlite.gz.enc` all restore to a plain SQLite file.

### Key public methods

| Method | Description |
|---|---|
| `VerifyBackupAsync(BackupResult, CancellationToken = default)` | Runs the steps above and returns the `RestoreVerification`. Verification failures are reported in the returned object and are not thrown. Throws `ArgumentNullException` for a null backup. |
| `GetVerificationHistoryAsync(Guid backupResultId)` | Returns the verification records for a backup from the repository. |
| `PerformIntegrityCheckAsync(string databasePath)` | Opens the file read-only and runs `PRAGMA integrity_check`. Returns `(true, null)` when the result is `ok`, and `(false, result)` otherwise. Throws `ArgumentNullException` or `ArgumentException` for a null or whitespace path, and `FileNotFoundException` if the file is missing. Other errors are wrapped in `VerificationException`, except `SqliteException`, `IOException`, and `UnauthorizedAccessException`, which are rethrown as they are. |
| `VerifyChecksumAsync(string filePath, string expectedChecksum)` | Computes the file's SHA-256 and compares it case-insensitively with the expected lowercase hex value. An empty expected value logs a warning and returns `true`. |
| `RestoreToTemporaryAsync(BackupResult)` | Restores the backup to a temporary database file as described in [Restore formats](#restore-formats) and returns the path to that file. |
| `CleanupTemporaryFilesAsync(string tempDirectory)` | Deletes the directory and its contents recursively if it exists. Throws `ArgumentNullException` for a null path. |

### Known limitations

- **Temporary directories are left behind when restore throws.** After `RestoreToTemporaryAsync` returns, `VerifyBackupAsync` records the directory of the restored file in `RestoreVerification.TemporaryDirectory` and deletes it in the `finally` block, so successful, corrupted and missing-file verifications leave nothing behind. `RestoreToTemporaryAsync` creates its `sqlite-verify-<guid>` directory before it writes anything, and it does not return that path when it throws. If it throws midway (for example, an encrypted backup with no key configured), the directory and any partial layers stay under the system temp path, and `TemporaryDirectory` stays empty.
- **Record counts can be silently zero.** If listing or counting tables fails, `CountRecordsAsync` logs a warning and returns `0`. A `RecordCount` of `0` does not prove the database is empty.

## AuditLogger

`src/Audit/AuditLogger.cs` - records audit trail entries for backup operations, schedule changes, configuration changes, and data access. Each entry is an `AuditEntry` serialized as one JSON object per line. Entries are also emitted through `ILogger<AuditLogger>` as `AUDIT: {json}`.

### Output

- The file defaults to `audit.log` in `AppContext.BaseDirectory`. Pass `auditLogPath` to the constructor to override it.
- Each entry is appended with `File.AppendAllText`, so the file grows across runs.
- Write failures are caught and logged as errors; they never propagate to the caller.
- `AuditEntry` has `Timestamp` (UTC), `Category`, `Action`, `TargetId`, `UserId`, `Success`, `Details`, and a `CorrelationId` that is generated per entry. `ToString()` returns a one-line human-readable summary.

### Key public methods

| Method | Description |
|---|---|
| `AuditLogger(ILogger<AuditLogger>, string? auditLogPath = null)` | Constructor. Throws `ArgumentNullException` if the logger is null. |
| `LogBackupOperation(Guid scheduleId, string operation, bool success, string? details = null)` | Records a `BACKUP` entry for a schedule. Throws `ArgumentException` if `operation` is empty. |
| `LogScheduleChange(Guid scheduleId, string action, Dictionary<string, string> changes)` | Records a `SCHEDULE` entry. `changes` is flattened to `key=value` pairs joined by `; `. Throws on empty `action` or null `changes`. |
| `LogConfigChange(string setting, string oldValue, string newValue, string? reason = null)` | Records a `CONFIG` entry with action `CHANGED`, with details `old -> new (reason)`. Throws if any required argument is empty. |
| `LogDataAccess(string resource, string action, string? userId = null, bool success = true)` | Records a `DATA_ACCESS` entry. Throws if `resource` or `action` is empty. |
| `LogEntry(AuditEntry)` | Writes a caller-built entry as-is. A null entry is silently ignored. |

Argument checks run before an entry is built, so invalid input throws and no audit line is written.

### Extension methods

`src/Audit/AuditLoggerExtensions.cs` - convenience wrappers over `LogEntry`, defined on `AuditLogger`:

| Method | Description |
|---|---|
| `LogSuccess(category, action, success)` | Records an entry with no target. |
| `LogBackupResult(targetId, userId, success)` | Records a `Backup` / `Operation` entry for a target. |
| `LogFailure(category, action, targetId, exception)` | Records a failed entry. `Details` is `ExceptionType: message`; stack traces are omitted. |

## EncryptionService

`src/Services/EncryptionService.cs` - implements `IEncryptionService` and provides AES-256-CBC encryption of backup files. It is registered as a singleton in `ServiceCollectionExtensions`. The cipher work and the file format are in `src/Utilities/EncryptionUtility.cs`. The full method-by-method reference is in [`docs/EncryptionService.md`](docs/EncryptionService.md).

### Purpose and key resolution

Encryption applies only when `AppSettings.EnableEncryption` is `true`. The key is resolved on each call:

1. The `BACKUP_ENCRYPTION_KEY` environment variable, if it is set.
2. Otherwise `AppSettings.EncryptionKey` (bound from `AppSettings__EncryptionKey`).

The key must be Base64 that decodes to exactly 32 bytes. The lookup does not fall through on bad input. If the environment variable is set but empty, or set to an invalid value, the configuration key is not used and the resolved key is `null`. `GetStatus()` checks for an empty value differently and may report a configuration key as valid even when encryption will not use it, so compare `GetStatus()` with the actual behavior when debugging a key problem.

The encrypted file format is `[16-byte IV][ciphertext]`. Each encrypt call generates a new random IV and writes it first. Padding is PKCS#7. Decryption reads the first 16 bytes as the IV. A file shorter than 16 bytes throws `InvalidDataException`.

### Key public methods

| Method | Description |
|---|---|
| `EncryptionService(AppSettings, ILogger<EncryptionService>)` | Constructor. Throws `ArgumentNullException` if either argument is null. |
| `EncryptFileAsync(string sourcePath, string destinationPath, CancellationToken)` | Encrypts the source into the destination, overwriting it, and returns the destination path. Throws `ArgumentException` for empty paths, `FileNotFoundException` if the source is missing, and `InvalidOperationException` if no usable key is resolved. Errors during encryption are logged and rethrown. |
| `DecryptFileAsync(string sourcePath, string destinationPath, CancellationToken)` | Decrypts the source into the destination and returns the destination path. Same argument and key checks as encryption, but the source must be an encrypted file. A wrong key or damaged data usually throws `CryptographicException`. |
| `GenerateKey()` | Returns a new random 256-bit key as a Base64 string. It does not store the key. |
| `ValidateKey(string?)` | Returns `true` if the value is Base64 that decodes to 32 bytes. Returns `false` for `null` or any other value. |
| `IsEncryptionEnabled()` | Returns `AppSettings.EnableEncryption`. |
| `GetActiveKey()` | Returns the resolved key, or `null` if encryption is disabled, no key is set, or the key is invalid. Logs a warning or error in those cases. |
| `GetStatus()` | Returns an `EncryptionStatus` with `IsEnabled`, `HasValidKey`, `KeyFingerprint`, and `KeySource` (`Environment`, `Configuration`, or `None`). Does not log. |

`KeyFingerprint` is the first 8 hex characters of the SHA-256 of the key bytes. It identifies the key without exposing it.

### Security notes

- **No authentication.** The mode is CBC with no HMAC or AEAD tag, so decryption does not detect changes to the ciphertext. A wrong key or a modified file usually fails with a padding error, but it can also return garbage. The checksum that `BackupService` records for the final file is the integrity check for `.enc` backups. That checksum is not a MAC: anyone who can change both the file and the stored checksum can hide the change.
- **Keys are not logged or stored by this class.** Log messages contain file paths and the key source, never key material. `GetActiveKey()` returns the raw key to the caller, so do not log its return value.
- **Keep the key out of config files.** Prefer the `BACKUP_ENCRYPTION_KEY` environment variable so the key is not in `appsettings.json` or source control. If the key is lost, encrypted backups cannot be recovered; the application does not escrow the key.
- **Partial output on failure.** Neither encrypt nor decrypt removes the destination file when a write fails. A failed decrypt can leave partial plaintext on disk, so remove the destination path after a failure.
- **Cancellation is checked once.** `ct` is checked before the work starts and is not passed to `EncryptionUtility`, so a running encrypt or decrypt cannot be cancelled.
- **Plaintext temp files in the extension methods.** `src/Services/EncryptionServiceExtensions.cs` writes plaintext to `Path.GetTempFileName()` files. The string and stream encrypt methods and `DecryptStringAsync` delete their temp files in `finally`. `DecryptToStreamAsync` deletes them only on failure, so on success the decrypted temp file remains until the caller or the system removes it.

## HealthCheckService

`src/Health/HealthCheckService.cs` - runs an in-process health check of the backup environment. It evaluates three components (`storage`, `disk` and `database`) and combines them into a `HealthCheckResult`. The full reference is in [`docs/HealthCheckService.md`](docs/HealthCheckService.md).

### Purpose and component checks

Each component is checked in its own `try` block, so one failing check does not stop the others. A check that throws is reported as an unhealthy component with a generic message, and the exception is logged.

- **`storage`**: creates the `backups` directory under `AppContext.BaseDirectory` if needed, then writes and deletes a `.health-check` file. Healthy when the write succeeds.
- **`disk`**: reads the free space through `FileSystemUtility.GetAvailableDiskSpace()`. Unhealthy when free space is at or below 1 GB (the check is `> 1 GB` for healthy).
- **`database`**: resolves `AppSettings.DatabasePath` (or `backups.sqlite` when no settings are given) against `AppContext.BaseDirectory` if the path is relative. A missing file is unhealthy. Otherwise the service opens the file with `Mode=ReadOnly` and runs `PRAGMA quick_check`. Healthy only when the result is `ok` (case-insensitive).

The overall `Status` is `"healthy"` when every component is healthy, and `"degraded"` otherwise. A result that has not been produced by a check has the status `"unknown"`.

### Key public methods

| Method | Description |
|---|---|
| `HealthCheckService(ILogger<HealthCheckService>, IBackupEventPublisher? = null, AppSettings? = null)` | Constructor. Throws `ArgumentNullException` if the logger is null. The publisher and settings are optional. |
| `PerformHealthCheckAsync(CancellationToken = default)` | Runs the three component checks, sets the overall status, publishes a `HealthCheckEvent` when a publisher was supplied, and returns the `HealthCheckResult`. The token is only passed to the publish step. An exception thrown by the publisher is not caught and propagates to the caller. |

`ComponentHealth` and `HealthCheckResult` are public types in the same file:

- `ComponentHealth` has `Name`, `IsHealthy`, `Message` and `CheckedAt` (UTC).
- `HealthCheckResult` has `Status`, `CheckedAt` (UTC) and `Components`, a dictionary keyed by component name. Its `ToString()` returns `System is <status>`, followed by `. Issues: ...` listing each unhealthy component when any exist.

The helper methods `Validate`, `IsValid` and `EnsureValid` in `src/Health/HealthCheckServiceValidation.cs` are extensions on `HealthCheckService`. The service has no public properties to validate, so they report no problems for a non-null instance.

### Notes

- **Not registered in DI.** Nothing in `ServiceCollectionExtensions` registers `HealthCheckService`. The Docker `healthcheck` subcommand reads `HealthStatusStore` through `DockerHealthCheckEvaluator` instead.
- **Storage probe writes to disk.** Each run creates and deletes a file in the backups directory, so it needs write access there.
