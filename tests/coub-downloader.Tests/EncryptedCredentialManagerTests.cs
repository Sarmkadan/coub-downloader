using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using CoubDownloader.Infrastructure.Security;
using Xunit;

namespace CoubDownloader.Tests;

/// <summary>
/// Tests for the EncryptedCredentialManager class.
/// </summary>
public class EncryptedCredentialManagerTests : IDisposable
{
    private readonly string _storePath = Path.Combine(Path.GetTempPath(), $"credentials-{Guid.NewGuid():N}.enc");

    /// <summary>
    /// Removes the temporary credential store created for the test.
    /// </summary>
    public void Dispose()
    {
        if (File.Exists(_storePath))
        {
            File.Delete(_storePath);
        }
    }

    /// <summary>
    /// Tests that a stored key can be read back from the same instance.
    /// </summary>
    [Fact]
    public void StoreApiKey_ThenGetApiKey_ReturnsStoredKey()
    {
        var manager = new EncryptedCredentialManager(_storePath, "passphrase");

        manager.StoreApiKey("GitHub", "ghp_secret_value");

        Assert.Equal("ghp_secret_value", manager.GetApiKey("github"));
    }

    /// <summary>
    /// Tests that keys stored by one instance are readable by a new instance using the same path and key.
    /// </summary>
    [Fact]
    public void StoredKey_IsReadableByNewInstanceWithSameKey()
    {
        new EncryptedCredentialManager(_storePath, "passphrase").StoreApiKey("service", "persisted-value");

        var reopened = new EncryptedCredentialManager(_storePath, "passphrase");

        Assert.Equal("persisted-value", reopened.GetApiKey("service"));
        Assert.True(reopened.ValidateApiKey("service", "persisted-value"));
    }

    /// <summary>
    /// Tests that a store opened with a different key does not return the stored value.
    /// </summary>
    [Fact]
    public void GetApiKey_WithWrongKey_ReturnsNull()
    {
        new EncryptedCredentialManager(_storePath, "right-passphrase").StoreApiKey("service", "secret-value");

        var reopened = new EncryptedCredentialManager(_storePath, "wrong-passphrase");

        Assert.Null(reopened.GetApiKey("service"));
        Assert.False(reopened.ValidateApiKey("service", "secret-value"));
    }

    /// <summary>
    /// Tests that non-ASCII passphrases round-trip across instances.
    /// </summary>
    [Fact]
    public void NonAsciiKey_RoundTripsAcrossInstances()
    {
        const string passphrase = "пароль-ключ-パスワード-🔑";
        new EncryptedCredentialManager(_storePath, passphrase).StoreApiKey("service", "value-зі-символами");

        var reopened = new EncryptedCredentialManager(_storePath, passphrase);

        Assert.Equal("value-зі-символами", reopened.GetApiKey("service"));
    }

    /// <summary>
    /// Tests that a missing or empty encryption key is rejected instead of falling back to a default.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Constructor_WithMissingKey_ThrowsArgumentException(string? passphrase)
    {
        Assert.Throws<ArgumentException>(() => new EncryptedCredentialManager(_storePath, passphrase));
    }

    /// <summary>
    /// Tests that deleting a key removes it from the store file on disk.
    /// </summary>
    [Fact]
    public void DeleteApiKey_RemovesEntryFromDisk()
    {
        var manager = new EncryptedCredentialManager(_storePath, "passphrase");
        manager.StoreApiKey("service", "to-be-deleted");
        manager.StoreApiKey("other", "kept");

        manager.DeleteApiKey("service");

        var onDisk = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_storePath));
        Assert.NotNull(onDisk);
        Assert.False(onDisk!.ContainsKey("service"));
        Assert.True(onDisk.ContainsKey("other"));

        var reopened = new EncryptedCredentialManager(_storePath, "passphrase");
        Assert.Null(reopened.GetApiKey("service"));
    }
}
