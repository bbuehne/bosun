using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Bosun.Import;

/// <summary>
/// The real <see cref="ISshConfigDumper"/>: starts the Windows OpenSSH <c>ssh.exe</c> with
/// <c>-G -- &lt;name&gt;</c>. Deliberately thin and not covered by the default suite (it starts a
/// process, and <c>ssh -G</c> can run <c>Match exec</c> commands from the user's config).
/// </summary>
/// <remarks>
/// The program is found by full path (the Windows OpenSSH folder, then the <c>PATH</c> folders), never
/// by a bare name, so a stray <c>ssh.exe</c> in the current folder is not picked up. The name is one
/// <see cref="ProcessStartInfo.ArgumentList"/> entry after <c>--</c>; there is no shell and no window.
/// ssh's input is closed at once so it can never wait at a prompt.
/// </remarks>
public sealed class ProcessSshConfigDumper(
    TimeSpan? timeout = null, int maxOutputChars = 256 * 1024, string? sshPath = null) : ISshConfigDumper
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(10);

    public async Task<SshDumpResult> DumpAsync(string hostName, CancellationToken cancellationToken)
    {
        var program = sshPath ?? FindSsh();
        if (program is null)
        {
            return SshDumpResult.Failed("ssh.exe was not found (Windows OpenSSH client is not installed).");
        }

        var startInfo = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("-G");
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(hostName);

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(_timeout);
        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                return SshDumpResult.Failed("ssh.exe could not be started.");
            }

            process.StandardInput.Close();
            var errorTask = DrainAsync(process.StandardError, timeoutSource.Token); // ssh's messages are not kept
            var output = new StringBuilder();
            var buffer = new char[4096];
            int read;
            while ((read = await process.StandardOutput.ReadAsync(buffer.AsMemory(), timeoutSource.Token).ConfigureAwait(false)) > 0)
            {
                output.Append(buffer, 0, read);
                if (output.Length > maxOutputChars)
                {
                    Kill(process);
                    return SshDumpResult.Failed("ssh printed more than expected; the result was discarded.");
                }
            }

            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
            await errorTask.ConfigureAwait(false);
            return process.ExitCode == 0
                ? SshDumpResult.Ok(output.ToString())
                : SshDumpResult.Failed($"ssh -G failed (exit code {process.ExitCode}).");
        }
        catch (OperationCanceledException)
        {
            if (process is not null)
            {
                Kill(process);
            }

            // The caller gave up: pass that on. Otherwise it was the timeout.
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return SshDumpResult.Failed("ssh -G did not finish in time.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return SshDumpResult.Failed("ssh.exe could not be run (" + ex.GetType().Name + ").");
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static async Task DrainAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[1024];
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) > 0)
        {
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Already gone.
        }
    }

    private static string? FindSsh()
    {
        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe"),
        };
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            if (Path.IsPathRooted(folder))
            {
                candidates.Add(Path.Combine(folder, "ssh.exe"));
            }
        }

        return candidates.FirstOrDefault(File.Exists);
    }
}
