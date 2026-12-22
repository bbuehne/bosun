namespace Bosun.Import;

/// <summary>Notice texts shared by more than one importer (bs-coy8.1).</summary>
internal static class ImportNotices
{
    public const string NoKeyFile =
        "It names no key file; Bosun uses key files only (no passwords, no ssh-agent), so choose one in the form.";

    public const string Proxy =
        "It connects through a proxy or tunnel. Bosun's drive mount does not use it, so the mount would connect directly.";
}
