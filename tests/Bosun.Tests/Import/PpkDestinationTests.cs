using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary><see cref="PpkDestination.Suggest"/> (bs-coy8.2): pure, so no disk is involved.</summary>
public sealed class PpkDestinationTests
{
    private static Func<string, bool> Taken(params string[] taken) => taken.Contains;

    [Fact]
    public void SuggestsTheSameNameWithoutTheExtension_BesideThePpk()
    {
        var suggestion = PpkDestination.Suggest(@"C:\Users\me\keys\id_work.ppk", Taken());

        Assert.Equal(@"C:\Users\me\keys\id_work", suggestion);
    }

    [Fact]
    public void OnlyTheFinalExtensionIsRemoved()
    {
        Assert.Equal(@"C:\k\my.server.key", PpkDestination.Suggest(@"C:\k\my.server.key.ppk", Taken()));
    }

    [Fact]
    public void WhenTheNameIsTaken_FallsBackToASuffixedName()
    {
        var suggestion = PpkDestination.Suggest(@"C:\k\id.ppk", Taken(@"C:\k\id"));

        Assert.Equal(@"C:\k\id-openssh", suggestion);
    }

    [Fact]
    public void WhenTheSuffixedNameIsTakenToo_Numbers()
    {
        var suggestion = PpkDestination.Suggest(@"C:\k\id.ppk", Taken(@"C:\k\id", @"C:\k\id-openssh", @"C:\k\id-openssh-2"));

        Assert.Equal(@"C:\k\id-openssh-3", suggestion);
    }

    [Fact]
    public void ADotlessPpkName_NeverSuggestsItself()
    {
        // "id" with no extension: the bare name would be the source file, so it goes straight to the suffix.
        var suggestion = PpkDestination.Suggest(@"C:\k\id", Taken());

        Assert.Equal(@"C:\k\id-openssh", suggestion);
    }

    [Fact]
    public void GivesUp_WhenEveryCandidateIsTaken()
    {
        Assert.Null(PpkDestination.Suggest(@"C:\k\id.ppk", _ => true));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"C:\k\")]
    public void NoFileName_NoSuggestion(string path)
    {
        Assert.Null(PpkDestination.Suggest(path, Taken()));
    }

    [Fact]
    public void ConsultsOnlyTheCandidatesItReturns_AndNeverTouchesThePpkItself()
    {
        var asked = new List<string>();

        PpkDestination.Suggest(@"C:\k\id.ppk", p =>
        {
            asked.Add(p);
            return false;
        });

        Assert.Equal([@"C:\k\id"], asked);
    }
}
