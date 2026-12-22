using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// bs-425x. Random sequences of outside edits, undos, deletes, events, waits, saves and deletes, checked
/// after every step against a small model of the rules in ADR-019. Fixed seeds; no real time.
/// </summary>
/// <remarks>
/// While the model is in the "last reload failed" state every outside change raises an event. A fix that
/// raises none is the subject of
/// <see cref="OutsideEditDuringSaveIndependentTests.OnceAFileThatWasLockedIsReleasedUnchanged_TheNextSaveWorks"/>.
/// </remarks>
public sealed class ConfigChangeModelTests
{
    private const string Broken = "this is not toml = = =\n";

    private static readonly Dictionary<string, string> Drives = new()
    {
        ["alpha"] = "H:",
        ["bravo"] = "I:",
        ["delta"] = "J:",
        ["echo"] = "K:",
        ["golf"] = "L:",
    };

    private static readonly string[] Keys = [.. Drives.Keys];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(13)]
    [InlineData(21)]
    [InlineData(34)]
    [InlineData(425)]
    [InlineData(20261221)]
    public async Task RandomEditsAndSaves_FollowTheRules(int seed)
    {
        var random = new Random(seed);
        using var rig = ConfigChangeRig.Start();
        var model = new Model(ConfigChangeRig.BaseText);
        var log = new List<string>();
        var saves = 0;
        var refusals = 0;

        for (var step = 0; step < 80; step++)
        {
            switch (random.Next(12))
            {
                case <= 3:
                    OutsideChange(rig, model, random, log);
                    break;
                case 4:
                    log.Add("events with no change");
                    for (var i = random.Next(1, 4); i > 0; i--)
                    {
                        rig.Watcher.RaiseChanged();
                    }

                    model.EventPending = true;
                    break;
                case <= 6:
                    log.Add("time passes");
                    rig.Time.Advance(ConfigChangeRig.WholeReload);
                    model.Reload();
                    break;
                default:
                    if (await SaveOrDelete(rig, model, random, seed, "Name " + step, log))
                    {
                        saves++;
                    }
                    else
                    {
                        refusals++;
                    }

                    break;
            }

            Check(rig, model, seed, log);
        }

        Assert.True(saves > 0 && refusals > 0, $"seed {seed} made {saves} saves and {refusals} refusals: it tests too little");
    }

    private static async Task<bool> SaveOrDelete(
        ConfigChangeRig rig, Model model, Random random, int seed, string name, List<string> log)
    {
        var key = Keys[random.Next(Keys.Length)];
        var delete = random.Next(3) == 0;
        log.Add((delete ? "delete " : "save ") + key);
        var task = delete
            ? rig.Writer.DeleteHostAsync(key)
            : rig.Writer.SaveHostAsync(ConfigChangeRig.Host(key, Drives[key], name), HostSaveMode.Update);
        if (model.EventPending)
        {
            Assert.False(task.IsCompleted, Trace(seed, log, "answered while a reload was pending"));
            rig.Time.Advance(ConfigChangeRig.WholeReload);
            model.Reload();
        }

        var result = await task.WaitAsync(FakeTimeDriver.HangGuard);
        var allowed = model.MaySave && (!delete || model.LoadedHosts.Contains(key));
        Assert.True(allowed == result.Succeeded, Trace(seed, log, $"allowed={allowed}, error='{result.Error}'"));
        if (!allowed)
        {
            Assert.False(string.IsNullOrWhiteSpace(result.Error), Trace(seed, log, "refused without saying why"));
            model.NoteDrift();
            return false;
        }

        var expected = model.LoadedHosts.Where(k => k != key).Concat(delete ? [] : [key]).Order();
        model.Saved(File.ReadAllText(rig.ConfigPath));
        Assert.Equal(expected, rig.ConfigOnDisk.Hosts.Keys.Order());
        if (!delete)
        {
            Assert.Equal(name, rig.ConfigOnDisk.Hosts[key].DisplayName);
        }

        return true;
    }

    private static void OutsideChange(ConfigChangeRig rig, Model model, Random random, List<string> log)
    {
        var text = random.Next(9) switch
        {
            0 => Broken,
            1 => null,
            2 => string.Empty,
            3 => ConfigChangeRig.BaseText + "\n[newer_table]\nx = 1\n",
            4 => model.Loaded, // an undo of a change Bosun has not loaded
            5 => model.LastWritten ?? model.Loaded, // an undo back to Bosun's last save
            _ => "# edit " + random.Next(1000) + "\n" + ConfigChangeRig.BaseText
                 + string.Concat(Keys.Where(_ => random.Next(3) == 0).Select(k => ConfigChangeRig.HostToml(k, Drives[k]))),
        };
        var announced = model.Failed || model.WillFail || random.Next(2) == 0;
        log.Add($"outside change to {(text is null ? "missing" : text.Length + " chars")}, {(announced ? "with" : "without")} an event");

        if (text is null)
        {
            File.Delete(rig.ConfigPath);
        }
        else if (random.Next(2) == 0)
        {
            File.WriteAllText(rig.ConfigPath, text);
        }
        else
        {
            File.WriteAllText(rig.ConfigPath + ".new", text);
            File.Move(rig.ConfigPath + ".new", rig.ConfigPath, overwrite: true);
        }

        model.Disk = text;
        if (announced)
        {
            rig.Watcher.RaiseChanged();
            model.EventPending = true;
        }
    }

    private static void Check(ConfigChangeRig rig, Model model, int seed, List<string> log)
    {
        var onDisk = File.Exists(rig.ConfigPath) ? File.ReadAllText(rig.ConfigPath) : null;
        Assert.True(model.Disk == onDisk, Trace(seed, log, "hosts.toml is not what it should be"));
        var backup = File.Exists(rig.BackupPath) ? File.ReadAllText(rig.BackupPath) : null;
        Assert.True(model.Backup == backup, Trace(seed, log, "hosts.toml.bak is not what the last save replaced"));
        Assert.True(rig.Strays.Length == 0, Trace(seed, log, "left behind: " + string.Join(", ", rig.Strays)));
        Assert.True(
            model.LoadedHosts.Order().SequenceEqual(rig.Store.Current.Hosts.Keys.Order()),
            Trace(seed, log, "the store serves the wrong config"));
        Assert.True(model.Changes == rig.Changes.Count, Trace(seed, log, $"ConfigChanged raised {rig.Changes.Count} times, not {model.Changes}"));
    }

    private static string Trace(int seed, List<string> log, string problem) =>
        $"seed {seed}: {problem}\n{string.Join("\n", log.Select((line, i) => $"  {i + 1}. {line}"))}";

    /// <summary>ADR-019's rules, on text only.</summary>
    private sealed class Model(string text)
    {
        public string? Disk { get; set; } = text;

        public string? Backup { get; private set; }

        public string Loaded { get; private set; } = text;

        public string? LastWritten { get; private set; }

        public bool Failed { get; private set; }

        public bool EventPending { get; set; }

        public int Changes { get; private set; }

        public string[] LoadedHosts => [.. ConfigParser.Parse(Loaded, "model").Hosts.Keys];

        private bool DiskIsBad => string.IsNullOrEmpty(Disk) || Disk == Broken;

        /// <summary>A pending reload that will fail when it runs.</summary>
        public bool WillFail => EventPending && DiskIsBad;

        public bool MaySave => !Failed && Disk == Loaded && !Loaded.Contains("newer_table", StringComparison.Ordinal);

        public void Reload()
        {
            if (!EventPending)
            {
                return;
            }

            EventPending = false;
            if (Disk == Loaded)
            {
                Changes += Failed ? 1 : 0;
                Failed = false;
            }
            else if (DiskIsBad)
            {
                Failed = true;
            }
            else
            {
                Loaded = Disk!;
                Failed = false;
                Changes++;
            }
        }

        public void Saved(string written)
        {
            Backup = Disk;
            Disk = Loaded = LastWritten = written;
            Changes++;
        }

        /// <summary>A refusal over a difference nobody announced starts a reload.</summary>
        public void NoteDrift() => EventPending |= !Failed && Disk != Loaded;
    }
}
