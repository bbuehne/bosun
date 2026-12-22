using Bosun.Configuration;
using Bosun.Import;
using Bosun.Tests.UI.HostEditor.Fakes;

namespace Bosun.Tests.Import;

/// <summary>
/// <see cref="KeyLocationPolicy"/> (bs-coy8.3): where a key file may be read from and a converted key
/// written. Pure; the configuration, the drive types and the existing paths are all given by the test.
/// </summary>
public sealed class KeyLocationPolicyTests
{
    private const string Home = @"X:\fake\home";
    private const string Fallback = @"X:\fake\home\AppData\Local\Bosun\keys";

    private static KeyLocationPolicy Policy(
        BosunConfig? config = null, IEnumerable<char>? networkDrives = null, IEnumerable<string>? existing = null, string? fallback = Fallback)
    {
        var network = new HashSet<char>(networkDrives ?? []);
        var present = new HashSet<string>(existing ?? [], StringComparer.OrdinalIgnoreCase);
        var current = config ?? new BosunConfig { Global = new GlobalConfig(), Hosts = new Dictionary<string, HostConfig>() };
        return new KeyLocationPolicy(() => current, network.Contains, present.Contains, Home, fallback);
    }

    private static BosunConfig Hosts(params HostConfig[] hosts) =>
        new() { Global = new GlobalConfig(), Hosts = hosts.ToDictionary(h => h.Key) };

    // ---- the place rule ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(@"\\server\share\key")]
    [InlineData("//server/share/key")]
    [InlineData(@"\\?\C:\keys\key")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\??\UNC\server\share\key")]
    public void ANetworkOrDevicePath_IsRefused(string path)
    {
        Assert.NotNull(Policy().LocationProblem(path));
    }

    [Theory]
    [InlineData(@"D:\keys\key")]
    [InlineData(@"d:\keys\key")]
    public void ADriveALiveHostMounts_IsRefused_WhateverTheCaseOfTheLetter(string path)
    {
        var policy = Policy(Hosts(ImportRig.Host("nas", "nas.example.test", "u", mode: MountMode.OnDemand, drive: "D:")));

        var problem = policy.LocationProblem(path);

        Assert.NotNull(problem);
        Assert.Contains("Drive D: is a drive that one of your hosts mounts", problem);
    }

    [Fact]
    public void ADriveOnlyAHostWithMountingOffNamesAndADriveNoHostNames_AreFine()
    {
        var policy = Policy(Hosts(ImportRig.Host("nas", "nas.example.test", "u", mode: MountMode.None, drive: "E:")));

        Assert.Null(policy.LocationProblem(@"E:\keys\key"));
        Assert.Null(policy.LocationProblem(@"C:\keys\key"));
    }

    [Fact]
    public void ANetworkDrive_IsRefused()
    {
        var policy = Policy(networkDrives: ['N']);

        Assert.Contains("network drive", policy.LocationProblem(@"n:\keys\key"));
        Assert.Null(policy.LocationProblem(@"C:\keys\key"));
    }

    // ---- where a converted key may go -------------------------------------------------------------------

    [Fact]
    public void ADestination_MustBeAFullPath_WithAFileName()
    {
        var policy = Policy();

        Assert.NotNull(policy.DestinationProblem(null));
        Assert.NotNull(policy.DestinationProblem("  "));
        Assert.NotNull(policy.DestinationProblem("key"));
        Assert.NotNull(policy.DestinationProblem(@"keys\key"));
        Assert.NotNull(policy.DestinationProblem(@"C:keys"));
        Assert.Null(policy.DestinationProblem(@"C:\keys\key"));
    }

    [Theory]
    [InlineData(@"C:\keys\ke""y")]
    [InlineData(@"C:\keys\ke%y")]
    [InlineData(@"C:\keys\ke!y")]
    [InlineData(@"C:\keys\ke$y")]
    [InlineData(@"C:\keys\key\")]
    public void ADestinationTheKeySettingCannotHold_IsRefused(string path)
    {
        Assert.NotNull(Policy().DestinationProblem(path));
    }

    [Fact]
    public void ADestinationThatExists_IsRefused_BecauseNothingIsEverReplaced()
    {
        var policy = Policy(existing: [@"C:\keys\key"]);

        var problem = policy.DestinationProblem(@"C:\keys\key");

        Assert.Contains("already exists", problem);
        Assert.Null(policy.DestinationProblem(@"C:\keys\other"));
    }

    [Fact]
    public void ADestinationOnAMountedDrive_IsRefused_SoAPrivateKeyIsNeverSentToAHost()
    {
        var policy = Policy(Hosts(ImportRig.Host("nas", "nas.example.test", "u", drive: "K:")));

        Assert.NotNull(policy.DestinationProblem(@"K:\keys\key"));
        Assert.Null(policy.DestinationProblem(@"C:\keys\key"));
    }

    // ---- the suggestion ----------------------------------------------------------------------------------

    [Fact]
    public void TheSuggestion_IsBesideThePpk_UnderPpkDestinationsName()
    {
        var policy = Policy(existing: [@"C:\keys\nas.ppk"]);

        Assert.Equal(@"C:\keys\nas", policy.SuggestDestination(@"C:\keys\nas.ppk"));
    }

    [Fact]
    public void TheSuggestion_SkipsANameThatIsTaken()
    {
        var policy = Policy(existing: [@"C:\keys\nas.ppk", @"C:\keys\nas"]);

        Assert.Equal(@"C:\keys\nas-openssh", policy.SuggestDestination(@"C:\keys\nas.ppk"));
    }

    [Fact]
    public void TheSuggestion_NeverDefaultsToTheSshFolder()
    {
        var policy = Policy();

        var suggestion = policy.SuggestDestination(Home + @"\.ssh\putty.ppk");

        Assert.Equal(Fallback + @"\putty", suggestion);
    }

    [Fact]
    public void TheSuggestion_MovesToAFolderUnderTheProfile_WhenThePlaceBesideThePpkBreaksTheRule()
    {
        // The .ppk itself is on a drive a host mounts (the flow refuses to read such a file, but the rule
        // must hold for the suggestion by itself).
        var policy = Policy(Hosts(ImportRig.Host("nas", "nas.example.test", "u", drive: "D:")));

        Assert.Equal(Fallback + @"\nas", policy.SuggestDestination(@"D:\keys\nas.ppk"));

        var onNetwork = Policy(networkDrives: ['N']);
        Assert.Equal(Fallback + @"\nas", onNetwork.SuggestDestination(@"N:\keys\nas.ppk"));

        Assert.Equal(Fallback + @"\nas", Policy().SuggestDestination(@"\\server\share\nas.ppk"));
    }

    [Fact]
    public void TheSuggestion_IsNull_WhenNoPlaceQualifies()
    {
        var mounted = Hosts(ImportRig.Host("nas", "nas.example.test", "u", drive: "D:"));

        Assert.Null(Policy(mounted, fallback: null).SuggestDestination(@"D:\keys\nas.ppk"));
        Assert.Null(Policy(mounted, fallback: @"D:\fallback").SuggestDestination(@"D:\keys\nas.ppk"));
        Assert.Null(Policy().SuggestDestination(""));
    }
}
