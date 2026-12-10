// Author: Vladyslav Zaiets

using Xunit;

namespace DockerSqliteBackup.Tests;

/// <summary>
/// xunit collection for tests that set or read the <c>BACKUP_ENCRYPTION_KEY</c> environment variable.
/// Members of a collection never run in parallel with each other, so one test cannot observe a key
/// that another test has temporarily set.
/// </summary>
[CollectionDefinition(Name)]
public static class EncryptionKeyEnvironmentCollection
{
    /// <summary>The collection name to pass to <see cref="CollectionAttribute"/>.</summary>
    public const string Name = "EncryptionKeyEnvironment";
}
