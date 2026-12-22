using Bosun.Configuration;
using Bosun.Import;
using Bosun.Tests.UI.HostEditor.Fakes;
using Bosun.UI.HostEditor;

namespace Bosun.Tests.UI.HostEditor;

/// <summary>
/// <see cref="HostEditorController.CreateImportedHostForm"/> (bs-ww9.9, bs-coy8.3, ADR-019): overlaying an
/// <see cref="ImportedConnection"/> onto the same <see cref="NewHostDefaults"/> baseline
/// <see cref="HostEditorController.CreateNewHostForm"/> uses. Never constructs a WPF
/// <see cref="System.Windows.Window"/> -- same fakes as <see cref="HostEditorControllerTests"/>.
/// </summary>
public sealed class HostEditorControllerImportTests
{
    private static BosunConfig EmptyConfig() => new()
    {
        Global = new GlobalConfig(),
        Hosts = new Dictionary<string, HostConfig>(),
    };

    private static (HostEditorController Controller, FakeHostConfigWriter Writer) CreateSut(BosunConfig? config = null)
    {
        var writer = new FakeHostConfigWriter();
        var store = new FakeHostConfigStore(config ?? EmptyConfig());
        return (new HostEditorController(writer, store), writer);
    }

    private static ImportedConnection Connection(
        string host = "example.net", string? user = "ubuntu", int port = 22, string? key = null,
        bool needsConversion = false, string? folder = null) =>
        new()
        {
            Source = ImportSource.Putty,
            Label = "label",
            Hostname = host,
            User = user,
            Port = port,
            KeyFilePath = key,
            KeyFileNeedsConversion = needsConversion,
            RemoteFolder = folder,
        };

    [Fact]
    public void CreateImportedHostForm_OverlaysHostnameUsernameAndPort_OnTheNewHostDefaults()
    {
        var (controller, _) = CreateSut();

        var form = controller.CreateImportedHostForm("homeserver", Connection("homeserver.local", "exampleuser", 2222));

        Assert.Equal("homeserver", form.Key);
        Assert.True(form.IsNewHost);
        Assert.Equal("homeserver.local", form.Hostname);
        Assert.Equal("exampleuser", form.User);
        Assert.Equal("2222", form.Port);
    }

    [Fact]
    public void CreateImportedHostForm_LeavesUserAtDefault_WhenImportFoundNoUsername()
    {
        var (controller, _) = CreateSut();

        var form = controller.CreateImportedHostForm("examplenet", Connection(user: null));

        // NewHostDefaults.Create leaves User empty -- an import that found no username must not invent one.
        Assert.Equal(string.Empty, form.User);
    }

    [Fact]
    public void CreateImportedHostForm_FillsInTheKeyPath_WhenTheSourceNamedAUsableKeyFile()
    {
        var (controller, _) = CreateSut();

        var form = controller.CreateImportedHostForm("examplenet", Connection(key: @"C:\keys\id_ed25519"));

        Assert.Equal(@"C:\keys\id_ed25519", form.IdentityFile);
    }

    [Fact]
    public void CreateImportedHostForm_NeverFillsInAPpkPath_ThatWasNotConverted()
    {
        // neither ssh nor rclone reads a .ppk; the flow has put the reason in the notice and the field stays blank.
        var (controller, _) = CreateSut();

        var form = controller.CreateImportedHostForm("examplenet", Connection(key: @"C:\keys\mine.ppk", needsConversion: true));

        Assert.Equal(string.Empty, form.IdentityFile);
    }

    [Fact]
    public void CreateImportedHostForm_LeavesTheKeyEmpty_WhenTheSourceNamedNone()
    {
        var (controller, _) = CreateSut();

        Assert.Equal(string.Empty, controller.CreateImportedHostForm("examplenet", Connection()).IdentityFile);
    }

    [Fact]
    public void CreateImportedHostForm_FillsInTheRemoteFolder_WithoutChangingTheMountTier()
    {
        var (controller, _) = CreateSut();
        var plain = controller.CreateImportedHostForm("a", Connection());

        var form = controller.CreateImportedHostForm("b", Connection(folder: "/srv/data"));

        Assert.Equal("/srv/data", form.RemotePath);
        // An import never turns mounting on, picks a tier, or changes a drive letter: only the folder field is filled.
        Assert.Equal(MountMode.OnDemand, form.Mode);
        Assert.Equal(plain.Mode, form.Mode);
        Assert.Equal(plain.Drive, form.Drive);
        Assert.Equal(plain.VfsCacheMode, form.VfsCacheMode);
        Assert.Equal(plain.IdleUnmountSeconds, form.IdleUnmountSeconds);
    }

    [Fact]
    public void CreateImportedHostForm_StillAppliesOrdinaryNewHostDefaults()
    {
        var (controller, _) = CreateSut(new BosunConfig
        {
            Global = new GlobalConfig(),
            Hosts = new Dictionary<string, HostConfig>
            {
                ["existing"] = new HostConfig
                {
                    Key = "existing",
                    DisplayName = "existing",
                    Hostname = "example.internal",
                    Port = 22,
                    User = "someone",
                    IdentityFile = "~/.ssh/id_ed25519",
                    Mount = new MountConfig { Mode = MountMode.OnDemand, Drive = "D:", RemotePath = "/", VfsCacheMode = "writes", NetworkMode = true, IdleUnmountSeconds = 0 },
                    Session = new SessionConfig { Autostart = false, Reconnect = true, Tmux = false, TabColor = "#2D5F3F", ColorScheme = "Campbell" },
                    Probe = new ProbeConfig { IntervalSeconds = 60, DeepProbe = true },
                },
            },
        });

        var form = controller.CreateImportedHostForm("examplenet", Connection());

        // On-demand, not persistent (NewHostDefaults' reasoning applies just as much to an imported host --
        // an imported hostname has never been reached by Bosun either), and the first free drive letter
        // skips the one "existing" already claims.
        Assert.Equal(MountMode.OnDemand, form.Mode);
        Assert.Equal("E:", form.Drive);
    }

    [Fact]
    public void CreateImportedHostForm_SavesNothing()
    {
        // ADR-019 decision 4: import fills a form, the user saves. Building the form must not reach the writer.
        var (controller, writer) = CreateSut();

        controller.CreateImportedHostForm("examplenet", Connection(key: @"C:\keys\id", folder: "/x"));

        Assert.Empty(writer.SavedHosts);
        Assert.Empty(writer.DeletedHostKeys);
    }

    [Fact]
    public void CreateImportedHostForm_Throws_WhenTheImportCannotBeUsed()
    {
        var (controller, _) = CreateSut();
        var unusable = new ImportedConnection { Source = ImportSource.Putty, Label = "x", UnusableReason = "no host" };

        Assert.Throws<ArgumentException>(() => controller.CreateImportedHostForm("whatever", unusable));
    }

    [Fact]
    public void CreateImportedHostForm_ThrowsArgumentNullException_ForNullResult()
    {
        var (controller, _) = CreateSut();

        Assert.Throws<ArgumentNullException>(() => controller.CreateImportedHostForm("whatever", null!));
    }
}
