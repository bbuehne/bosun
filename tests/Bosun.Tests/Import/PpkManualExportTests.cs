using System.IO;
using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary>
/// A deliberate, manual check that the converted keys are accepted by the real <c>ssh-keygen</c>
/// (bs-coy8.2). Marked Integration, so a bare <c>dotnet test</c> never runs it.
/// </summary>
/// <remarks>
/// <para>
/// It only converts the published fixtures into a folder you name and writes each key's expected
/// public key beside it; it starts no process and touches nothing else. Use a scratch folder, never
/// <c>~/.ssh</c>:
/// </para>
/// <code>
/// set BOSUN_PPK_MANUAL_OUT=C:\scratch\ppk-out
/// dotnet test tests/Bosun.Tests --settings tests/Bosun.Tests/integration.runsettings --list-tests
/// dotnet test tests/Bosun.Tests --settings tests/Bosun.Tests/integration.runsettings --filter "FullyQualifiedName~PpkManualExportTests"
/// for k in C:\scratch\ppk-out\*.key; do ssh-keygen -y -f "$k"; ssh-keygen -l -f "$k"; done
/// </code>
/// <para>
/// Compare each <c>ssh-keygen -y</c> line with the matching <c>.expected</c> file, and
/// <c>ssh-keygen -l</c> with the SHA256 fingerprint in <c>.fingerprint</c>. Run <c>--list-tests</c>
/// first: the integration settings select every Integration test in the project, and the filter must
/// narrow that to this class alone.
/// </para>
/// </remarks>
public sealed class PpkManualExportTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public void ExportsEveryUnprotectedFixture_ForManualSshKeygenChecks()
    {
        var folder = Environment.GetEnvironmentVariable("BOSUN_PPK_MANUAL_OUT");
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            Assert.Fail("Set BOSUN_PPK_MANUAL_OUT to an existing scratch folder (not ~/.ssh). See this class's remarks.");
        }

        var importer = new PpkImporter();
        foreach (var row in PpkKeyConverterTests.UnprotectedFiles())
        {
            var ppkPath = Path.Combine(folder, row);
            File.WriteAllBytes(ppkPath, PpkTestData.Load(row));

            var destination = Path.Combine(folder, Path.GetFileNameWithoutExtension(row) + ".key");
            var result = importer.Import(ppkPath, destination);
            Assert.True(result.Succeeded, $"{row}: {result.Message}");

            var blob = PpkTestData.PpkPublicBlob(PpkTestData.Load(row));
            File.WriteAllText(destination + ".expected", result.Algorithm + " " + Convert.ToBase64String(blob));
            File.WriteAllText(destination + ".fingerprint", result.Fingerprint);
        }
    }
}
