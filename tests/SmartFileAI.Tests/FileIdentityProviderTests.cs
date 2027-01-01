using SmartFileAI.Core.Models;
using SmartFileAI.FileOperations.Quarantine;
using Xunit;

namespace SmartFileAI.Tests;

public sealed class FileIdentityProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SmartFileAI_Identity_" + Guid.NewGuid().ToString("N"));

    public FileIdentityProviderTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void TryReadIdentity_KeepsIdentityForFileOpenElsewhere()
    {
        string file = Path.Combine(_root, "open-elsewhere.log");
        File.WriteAllText(file, "payload");
        var provider = new WindowsFileIdentityProvider();
        var info = new FileInfo(file);

        FileObjectIdentity? before = provider.TryReadIdentity(info);
        Assert.NotNull(before);
        Assert.True(before.Value.IsValid);

        using var heldElsewhere = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        FileObjectIdentity? during = provider.TryReadIdentity(info);
        Assert.NotNull(during);
        Assert.True(before.Value.IsSameObject(during.Value));
    }

    [Fact]
    public void TryReadIdentity_ReturnsNullForDirectoryAndMissingFile()
    {
        var provider = new WindowsFileIdentityProvider();

        Assert.Null(provider.TryReadIdentity(new FileInfo(_root)));
        Assert.Null(provider.TryReadIdentity(new FileInfo(Path.Combine(_root, "missing.log"))));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}
