namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// The step just BEFORE the window bs-k4yc is about: an edit of hosts.toml that arrives while the first
/// provisioning is writing the remotes. ADR-012's amendment (decision 2) relies on the supervisor's start
/// reading the newest config, but the remotes it then mounts were written from the older one.
/// </summary>
public sealed class ConfigChangeBeforeTheSupervisorStartsSpecTests
{
    public static TheoryData<string> EditNames => [.. Edits.Names];

    [Theory]
    [MemberData(nameof(EditNames))]
    public async Task An_edit_during_the_first_provisioning_reaches_the_remotes_too(string edit)
    {
        await using var world = new StartupWorld(Edits.Before);
        var provisioning = world.Checkpoints.Arm("provision:media");
        world.BeginStart();
        await world.ReachAsync(provisioning);

        world.Publish(Edits.After(edit));
        await world.FinishStartAsync(provisioning);

        await world.SettleAsync();
        world.AssertMatchesLatestInputs();
    }
}
