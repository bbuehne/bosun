using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary>bs-gc9t: the Bitvise profile is read off the UI thread, with a size limit, and every way the read
/// can fail comes back as a message rather than an exception. Temp directory only.</summary>
public sealed class BitviseProfileFileTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "bosun-bitvise-" + Guid.NewGuid().ToString("N"));

    public BitviseProfileFileTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Write(string name, byte[] content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public async Task A_small_file_comes_back_whole()
    {
        var content = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();
        var path = Write("small.bscp", content);

        var result = await BitviseProfileFile.ReadAsync(path);

        Assert.True(result.Succeeded);
        Assert.Equal(content, result.Bytes);
    }

    [Fact]
    public async Task An_empty_file_is_read_as_empty_not_as_a_failure()
    {
        var result = await BitviseProfileFile.ReadAsync(Write("empty.bscp", []));

        Assert.True(result.Succeeded);
        Assert.Empty(result.Bytes!);
    }

    [Fact]
    public async Task A_file_exactly_at_the_limit_is_read_and_one_byte_over_is_refused()
    {
        var atLimit = await BitviseProfileFile.ReadAsync(Write("at.bscp", new byte[100]), maxBytes: 100);
        var overLimit = await BitviseProfileFile.ReadAsync(Write("over.bscp", new byte[101]), maxBytes: 100);

        Assert.True(atLimit.Succeeded);
        Assert.False(overLimit.Succeeded);
        Assert.Contains("larger than", overLimit.Error, StringComparison.Ordinal);
        Assert.Contains("over.bscp", overLimit.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_file_is_reported_with_its_path_not_thrown()
    {
        var path = Path.Combine(_directory, "nope.bscp");

        var result = await BitviseProfileFile.ReadAsync(path);

        Assert.False(result.Succeeded);
        Assert.Contains(path, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_directory_is_reported_not_thrown()
    {
        var result = await BitviseProfileFile.ReadAsync(_directory);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task A_file_another_process_holds_open_for_writing_is_reported_not_thrown()
    {
        var path = Write("locked.bscp", new byte[10]);
        await using var holder = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = await BitviseProfileFile.ReadAsync(path);

        Assert.False(result.Succeeded);
        Assert.Contains(path, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_file_is_opened_and_read_off_the_callers_thread()
    {
        var path = Write("thread.bscp", new byte[10]);

        // A dedicated thread stands in for the UI thread: a pool thread could legitimately be reused.
        int callerThread = 0;
        int? openedOn = null;
        BitviseProfileReadResult? result = null;
        var thread = new Thread(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            result = BitviseProfileFile.ReadAsync(
                path,
                BitviseProfileFile.DefaultMaxBytes,
                p =>
                {
                    openedOn = Environment.CurrentManagedThreadId;
                    return new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read);
                }).GetAwaiter().GetResult();
        });
        thread.Start();
        thread.Join();

        Assert.True(result!.Succeeded);
        Assert.NotNull(openedOn);
        Assert.NotEqual(callerThread, openedOn);
    }

    [Fact]
    public async Task A_stream_whose_length_is_unknown_is_still_stopped_at_the_limit()
    {
        var result = await BitviseProfileFile.ReadAsync("unused", maxBytes: 100, _ => new NonSeekableStream(new byte[500]));

        Assert.False(result.Succeeded);
        Assert.Contains("larger than", result.Error, StringComparison.Ordinal);
    }

    private sealed class NonSeekableStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }
}
