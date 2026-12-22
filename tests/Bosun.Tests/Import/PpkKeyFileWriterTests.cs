using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary>
/// <see cref="PpkKeyFileWriter"/> (bs-coy8.2). Writes only inside a fresh per-test folder under the
/// system temp path, never under <c>~/.ssh</c> or any Bosun folder.
/// </summary>
public sealed class PpkKeyFileWriterTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bosun-ppk-writer-" + Guid.NewGuid().ToString("N"));

    public PpkKeyFileWriterTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void WriteNew_CreatesTheFileWithTheGivenBytes()
    {
        var path = Path.Combine(_folder, "id_test");
        byte[] data = [1, 2, 3, 4, 5];

        var outcome = PpkKeyFileWriter.WriteNew(path, data);

        Assert.Equal(PpkImportStatus.Converted, outcome.Status);
        Assert.Equal(data, File.ReadAllBytes(path));
    }

    [Fact]
    public void WriteNew_NeverOverwritesAnExistingFile()
    {
        var path = Path.Combine(_folder, "id_test");
        File.WriteAllBytes(path, [9, 9, 9]);

        var outcome = PpkKeyFileWriter.WriteNew(path, [1, 2, 3]);

        Assert.Equal(PpkImportStatus.DestinationExists, outcome.Status);
        Assert.Equal(new byte[] { 9, 9, 9 }, File.ReadAllBytes(path));
    }

    [Fact]
    public void AnExistingFile_IsRefusedBeforeAnyBytesAreWritten()
    {
        var path = Path.Combine(_folder, "raced");
        var invoked = false;
        File.WriteAllBytes(path, [7]);

        var outcome = PpkKeyFileWriter.WriteNew(path, _ => invoked = true);

        Assert.Equal(PpkImportStatus.DestinationExists, outcome.Status);
        Assert.False(invoked);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(path));
    }

    [Fact]
    public void TheFile_IsRestrictedToTheCurrentUser_FromTheMomentItExists()
    {
        var path = Path.Combine(_folder, "id_restricted");
        FileSecurity? seenWhileOpen = null;

        var outcome = PpkKeyFileWriter.WriteNew(path, stream =>
        {
            // The file exists and the handle is still open: no later step has had a chance to tighten it.
            stream.Write([1, 2, 3]);
            seenWhileOpen = new FileInfo(path).GetAccessControl();
        });

        Assert.Equal(PpkImportStatus.Converted, outcome.Status);
        AssertOnlyCurrentUser(seenWhileOpen!);
        AssertOnlyCurrentUser(new FileInfo(path).GetAccessControl());
    }

    private static void AssertOnlyCurrentUser(FileSecurity security)
    {
        using var identity = WindowsIdentity.GetCurrent();
        Assert.True(security.AreAccessRulesProtected, "inheritance must be off");
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        var rule = Assert.Single(rules);
        Assert.Equal(identity.User, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.False(rule.IsInherited);
        Assert.True((rule.FileSystemRights & FileSystemRights.ReadData) != 0);
    }

    [Fact]
    public void AFailureAfterTheFileWasCreated_RemovesThePartialFile()
    {
        var path = Path.Combine(_folder, "id_partial");

        var outcome = PpkKeyFileWriter.WriteNew(path, stream =>
        {
            stream.Write([1, 2, 3]);
            throw new IOException("disk full (simulated)");
        });

        Assert.Equal(PpkImportStatus.WriteFailed, outcome.Status);
        Assert.False(File.Exists(path));
        Assert.DoesNotContain("1, 2, 3", outcome.Message);
    }

    [Fact]
    public void AnUnanticipatedExceptionAfterCreation_StillRemovesThePartialFile_ThenPropagates()
    {
        var path = Path.Combine(_folder, "id_odd");

        Assert.Throws<InvalidOperationException>(() => PpkKeyFileWriter.WriteNew(path, stream =>
        {
            stream.Write([1, 2, 3]);
            throw new InvalidOperationException("unexpected");
        }));

        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative-key")]
    [InlineData(@"..\relative-key")]
    [InlineData(@"\\server\share\key")]
    [InlineData(@"\\.\pipe\key")]
    public void UnusableDestinations_AreRefusedWithoutThrowing(string path)
    {
        var outcome = PpkKeyFileWriter.WriteNew(path, [1]);

        Assert.Equal(PpkImportStatus.InvalidDestination, outcome.Status);
    }

    [Fact]
    public void ADestinationInAMissingFolder_IsInvalid_AndCreatesNothing()
    {
        var path = Path.Combine(_folder, "nope", "id_test");

        var outcome = PpkKeyFileWriter.WriteNew(path, [1]);

        Assert.Equal(PpkImportStatus.InvalidDestination, outcome.Status);
        Assert.False(Directory.Exists(Path.Combine(_folder, "nope")));
    }

    [Fact]
    public void ADestinationThatIsAFolder_IsInvalid()
    {
        var outcome = PpkKeyFileWriter.WriteNew(_folder, [1]);

        Assert.Equal(PpkImportStatus.InvalidDestination, outcome.Status);
    }

    [Fact]
    public void AnAlternateDataStreamDestination_IsInvalid()
    {
        var path = Path.Combine(_folder, "file.txt:stream");

        var outcome = PpkKeyFileWriter.WriteNew(path, [1]);

        Assert.Equal(PpkImportStatus.InvalidDestination, outcome.Status);
    }
}
