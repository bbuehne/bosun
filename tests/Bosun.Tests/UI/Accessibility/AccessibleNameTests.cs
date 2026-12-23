using Bosun.Import;
using Bosun.Tests.UI.Fakes;
using Bosun.UI;
using Bosun.UI.HostEditor;

namespace Bosun.Tests.UI.Accessibility;

/// <summary>The sentences a screen reader speaks for a row of the host table and of the import list (bs-4shq).</summary>
public sealed class AccessibleNameTests
{
    [Fact]
    public void HostRow_IsNamedByHostStateAndCause()
    {
        var presentation = HostRowPresentation.Create(HostRowFactory.Parked());

        Assert.Equal(
            "Mars, Parked. R: is parked -- you unmounted it; mount it again from the tray when you're ready",
            presentation.AccessibleName);
    }

    [Fact]
    public void HostRow_WithNoCause_IsNamedByHostAndState()
    {
        var row = HostRowFactory.Row(Bosun.Status.StatusCategory.Healthy, displayName: "Mercury", statusText: "");

        Assert.Equal("Mercury, Mounted", HostRowPresentation.Create(row).AccessibleName);
    }

    [Fact]
    public void ImportRow_ThatCanBePicked_IsNamedByWhatIsKnownAboutTheConnection()
    {
        var entry = new ImportEntry
        {
            Source = ImportSource.Putty,
            Name = "nas",
            Host = "nas.example.test",
            User = "alice",
            Port = "2222",
            IsSelectable = true,
        };

        Assert.Equal("nas, nas.example.test, user alice, port 2222", entry.AccessibleName);
    }

    [Fact]
    public void ImportRow_ThatCannotBePicked_SaysSoAndWhy()
    {
        var entry = new ImportEntry
        {
            Source = ImportSource.Putty,
            Name = "old",
            Host = "old.example.test",
            Note = "Uses a password; Bosun needs a key.",
        };

        Assert.Equal("old, old.example.test, cannot be imported. Uses a password; Bosun needs a key.", entry.AccessibleName);
    }

    [Fact]
    public void ImportRow_ForAnOpenSshName_HasOnlyTheName()
    {
        var entry = new ImportEntry { Source = ImportSource.OpenSshConfig, Name = "nas", IsSelectable = true };

        Assert.Equal("nas", entry.AccessibleName);
    }
}
