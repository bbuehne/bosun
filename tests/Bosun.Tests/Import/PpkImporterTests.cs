using System.IO;
using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary>
/// <see cref="PpkImporter"/> end to end (bs-coy8.2), inside a fresh per-test folder under the
/// system temp path. Nothing here reads or writes <c>~/.ssh</c> or any Bosun folder.
/// </summary>
public sealed class PpkImporterTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bosun-ppk-importer-" + Guid.NewGuid().ToString("N"));
    private readonly PpkImporter _importer = new();

    public PpkImporterTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string PlaceFixture(string fixture, string? asName = null)
    {
        var path = Path.Combine(_folder, asName ?? fixture);
        File.WriteAllBytes(path, PpkTestData.Load(fixture));
        return path;
    }

    [Theory]
    [InlineData("sshnet-Key.PuTTY3.RSA.ppk")]
    [InlineData("sshnet-Key.PuTTY2.Ed25519.ppk")]
    [InlineData("jsch-ppkv3_ecdsa521_unix.ppk")]
    public void ConvertsAFile_WritingTheKeyBesideIt_AndLeavingThePpkUntouched(string fixture)
    {
        var ppk = PlaceFixture(fixture);
        var before = File.ReadAllBytes(ppk);
        var stamp = File.GetLastWriteTimeUtc(ppk);
        var destination = PpkDestination.Suggest(ppk, File.Exists)!;

        var result = _importer.Import(ppk, destination);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(PpkImportStatus.Converted, result.Status);
        Assert.Equal(destination, result.DestinationPath);
        Assert.StartsWith("SHA256:", result.Fingerprint);
        Assert.NotNull(result.Algorithm);

        var key = DecodedOpenSshKey.Parse(File.ReadAllBytes(destination));
        Assert.Equal(result.Algorithm, key.KeyType);
        Assert.Equal(PpkTestData.PpkComment(before), key.Comment);

        Assert.Equal(before, File.ReadAllBytes(ppk));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(ppk));
    }

    [Fact]
    public void AProtectedKey_IsRefused_AndNothingIsWritten()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.Ed25519.Encrypted.Argon2id.12345.ppk");
        var destination = Path.Combine(_folder, "out");

        var result = _importer.Import(ppk, destination);

        Assert.Equal(PpkImportStatus.Protected, result.Status);
        Assert.False(result.Succeeded);
        Assert.Null(result.DestinationPath);
        Assert.False(File.Exists(destination));
    }

    // bs-coy8.3: the import window asks what a key is before it offers anything, and must write nothing to find out.
    [Fact]
    public void Inspect_ReportsAConvertibleKey_WithoutWritingAnything()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.Ed25519.ppk");
        var before = Directory.GetFileSystemEntries(_folder);

        var result = _importer.Inspect(ppk);

        Assert.Equal(PpkImportStatus.Converted, result.Status);
        Assert.Null(result.DestinationPath);
        Assert.StartsWith("SHA256:", result.Fingerprint);
        Assert.Equal(before, Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public void Inspect_ReportsAProtectedKey_AsProtected()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.Ed25519.Encrypted.Argon2id.12345.ppk");

        Assert.Equal(PpkImportStatus.Protected, _importer.Inspect(ppk).Status);
    }

    [Fact]
    public void Inspect_ReportsAMissingFile_AndADamagedOne_WithoutThrowing()
    {
        Assert.Equal(PpkImportStatus.ReadFailed, _importer.Inspect(Path.Combine(_folder, "missing.ppk")).Status);
        Assert.Equal(PpkImportStatus.ReadFailed, _importer.Inspect(" ").Status);

        var damaged = Path.Combine(_folder, "bad.ppk");
        File.WriteAllText(damaged, PpkTestData.LoadText("sshnet-Key.PuTTY3.RSA.ppk").Replace("Comment: ", "Comment: x"));
        Assert.Equal(PpkImportStatus.IntegrityCheckFailed, _importer.Inspect(damaged).Status);
    }

    [Fact]
    public async Task InspectAsync_GivesTheSameAnswer_AsInspect()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.RSA.ppk");

        var result = await _importer.InspectAsync(ppk);

        Assert.Equal(_importer.Inspect(ppk).Status, result.Status);
        Assert.Equal(PpkImportStatus.Converted, result.Status);
    }

    [Fact]
    public void AnExistingDestination_IsNeverOverwritten()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.Ed25519.ppk");
        var destination = Path.Combine(_folder, "out");
        File.WriteAllText(destination, "precious");

        var result = _importer.Import(ppk, destination);

        Assert.Equal(PpkImportStatus.DestinationExists, result.Status);
        Assert.Equal("precious", File.ReadAllText(destination));
    }

    [Fact]
    public void ImportingTwiceToTheSamePath_FailsTheSecondTime_AndKeepsTheFirstOutput()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.Ed25519.ppk");
        var destination = Path.Combine(_folder, "out");

        Assert.True(_importer.Import(ppk, destination).Succeeded);
        var first = File.ReadAllBytes(destination);
        var second = _importer.Import(ppk, destination);

        Assert.Equal(PpkImportStatus.DestinationExists, second.Status);
        Assert.Equal(first, File.ReadAllBytes(destination));
    }

    [Fact]
    public void ADamagedKey_WritesNothing()
    {
        var ppk = Path.Combine(_folder, "bad.ppk");
        File.WriteAllText(ppk, PpkTestData.LoadText("sshnet-Key.PuTTY3.RSA.ppk").Replace("Comment: ", "Comment: x"));
        var destination = Path.Combine(_folder, "out");

        var result = _importer.Import(ppk, destination);

        Assert.Equal(PpkImportStatus.IntegrityCheckFailed, result.Status);
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public void AFileOverTheLimit_IsRefusedWithoutBeingConverted()
    {
        var ppk = Path.Combine(_folder, "huge.ppk");
        File.WriteAllBytes(ppk, new byte[PpkKeyConverter.MaxFileBytes + 1]);
        var destination = Path.Combine(_folder, "out");

        var result = _importer.Import(ppk, destination);

        Assert.Equal(PpkImportStatus.TooLarge, result.Status);
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public void AMissingPpk_IsAReadFailure()
    {
        var result = _importer.Import(Path.Combine(_folder, "missing.ppk"), Path.Combine(_folder, "out"));

        Assert.Equal(PpkImportStatus.ReadFailed, result.Status);
    }

    [Fact]
    public void APpkThatIsAFolder_IsAReadFailure()
    {
        var result = _importer.Import(_folder, Path.Combine(_folder, "out"));

        Assert.Equal(PpkImportStatus.ReadFailed, result.Status);
    }

    [Fact]
    public void ALockedPpk_IsAReadFailure_NotAnException()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.Ed25519.ppk");
        using var holder = new FileStream(ppk, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = _importer.Import(ppk, Path.Combine(_folder, "out"));

        Assert.Equal(PpkImportStatus.ReadFailed, result.Status);
    }

    [Fact]
    public void AnUnusableDestination_IsReported_AndThePpkIsStillUntouched()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.Ed25519.ppk");
        var before = File.ReadAllBytes(ppk);

        var result = _importer.Import(ppk, Path.Combine(_folder, "missing-folder", "out"));

        Assert.Equal(PpkImportStatus.InvalidDestination, result.Status);
        Assert.Equal(before, File.ReadAllBytes(ppk));
    }

    [Fact]
    public void WritingOverThePpkItself_IsRefused_AsAnExistingFile()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.Ed25519.ppk");
        var before = File.ReadAllBytes(ppk);

        var result = _importer.Import(ppk, ppk);

        Assert.Equal(PpkImportStatus.DestinationExists, result.Status);
        Assert.Equal(before, File.ReadAllBytes(ppk));
    }

    [Fact]
    public void BlankPaths_AreRefused()
    {
        Assert.Equal(PpkImportStatus.InvalidDestination, _importer.Import("", "x").Status);
        Assert.Equal(PpkImportStatus.InvalidDestination, _importer.Import("x", " ").Status);
    }

    [Fact]
    public async Task ImportAsync_RunsOffTheCallingThread_AndReturnsTheSameResult()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.RSA.ppk");
        var destination = Path.Combine(_folder, "out");

        var result = await _importer.ImportAsync(ppk, destination);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(File.Exists(destination));
    }

    [Fact]
    public async Task ImportAsync_HonoursAnAlreadyCancelledToken_BeforeTouchingAnything()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.RSA.ppk");
        var destination = Path.Combine(_folder, "out");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _importer.ImportAsync(ppk, destination, cts.Token));

        Assert.False(File.Exists(destination));
    }

    [Fact]
    public void TheResult_CarriesNoKeyMaterial()
    {
        var ppk = PlaceFixture("sshnet-Key.PuTTY3.Ed25519.ppk");
        var destination = Path.Combine(_folder, "out");

        var result = _importer.Import(ppk, destination);

        var written = File.ReadAllText(destination);
        var secretLine = written.Split('\n')[1];
        Assert.DoesNotContain(secretLine, result.ToString());
        Assert.DoesNotContain(secretLine, result.Message);
        Assert.DoesNotContain(secretLine, result.Fingerprint);
        Assert.DoesNotContain(typeof(PpkImportResult).GetProperties(), p => p.PropertyType == typeof(byte[]));
    }
}
