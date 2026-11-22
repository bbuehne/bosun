using System.Net;
using System.Text.Json;
using Bosun.Rclone;
using Bosun.Tests.Rclone.Fakes;

namespace Bosun.Tests.Rclone;

/// <summary>
/// bs-8cm: <see cref="RcloneClient.RefreshVfsAsync"/>, the mounted deep probe's rc call. The request and
/// response shapes are those of rclone v1.75.0 <c>vfs/rc.go</c> <c>rcRefresh</c>: <c>fs</c> and nothing
/// else in (any other key is a directory to refresh or an "unknown key" error, and <c>recursive</c>
/// would have to be a string), and <c>{"result": {"": "OK"}}</c> out, where a directory that could not
/// be read is reported INSIDE an HTTP 200 body. No real HTTP: <see cref="FakeHttpMessageHandler"/>.
/// </summary>
public sealed class RcloneClientVfsRefreshTests
{
    private const string Fs = "bosun-example-nas:/volume1/share";

    [Fact]
    public async Task RefreshVfsAsync_posts_to_vfs_refresh_with_only_the_fs_and_nothing_recursive()
    {
        var (client, handler) = CreateClient();
        handler.EnqueueJson(HttpStatusCode.OK, """{"result":{"":"OK"}}""");

        await client.RefreshVfsAsync(Fs, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("vfs/refresh", request.Endpoint);
        var body = JsonDocument.Parse(request.Body).RootElement;
        // Exactly one property. rcRefresh reads every key other than fs as a directory (dir*) or rejects
        // it, so a stray key here would turn the root refresh into something else; "recursive" in
        // particular would refresh the whole tree through the mount's connections.
        var property = Assert.Single(body.EnumerateObject());
        Assert.Equal("fs", property.Name);
        Assert.Equal(Fs, property.Value.GetString());
        Assert.DoesNotContain("recursive", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshVfsAsync_sends_basic_auth_like_every_other_rc_call()
    {
        var credential = new RcloneRcCredential("bosun-test-user", "bosun-test-pass");
        var (client, handler) = CreateClient(credential);
        handler.EnqueueJson(HttpStatusCode.OK, """{"result":{"":"OK"}}""");

        await client.RefreshVfsAsync(Fs, CancellationToken.None);

        Assert.Equal(credential.ToBasicAuthHeaderValue(), handler.Requests[0].Authorization!.Parameter);
    }

    [Fact]
    public async Task RefreshVfsAsync_succeeds_when_the_root_is_reported_OK()
    {
        var (client, handler) = CreateClient();
        handler.EnqueueJson(HttpStatusCode.OK, """{"result":{"":"OK"}}""");

        await client.RefreshVfsAsync(Fs, CancellationToken.None);
    }

    [Fact]
    public async Task RefreshVfsAsync_treats_an_error_inside_a_200_body_as_a_failure()
    {
        // vfs/rc.go: a directory that cannot be read is result[""] = err.Error() with HTTP 200. The
        // error text is exactly what a dead connection looks like, so a 200 must not be taken as success.
        var (client, handler) = CreateClient();
        handler.EnqueueJson(HttpStatusCode.OK, """{"result":{"":"couldn't list files: connection lost"}}""");

        var ex = await Assert.ThrowsAsync<RcloneRcException>(() => client.RefreshVfsAsync(Fs, CancellationToken.None));

        Assert.Equal("vfs/refresh", ex.Endpoint);
        Assert.Contains("connection lost", ex.Message, StringComparison.Ordinal);
        Assert.Contains(Fs, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"result":null}""")]
    [InlineData("""{"result":{}}""")]
    [InlineData("""{"result":{"other":"OK"}}""")]
    [InlineData("""{"result":{"":null}}""")]
    [InlineData("""{"result":{"":true}}""")]
    [InlineData("""{"result":"OK"}""")]
    public async Task RefreshVfsAsync_fails_closed_when_the_body_does_not_show_the_root_read_OK(string json)
    {
        // The call exists to prove the mount's connections work; a body that cannot show that is not a pass.
        var (client, handler) = CreateClient();
        handler.EnqueueJson(HttpStatusCode.OK, json);

        await Assert.ThrowsAsync<RcloneRcException>(() => client.RefreshVfsAsync(Fs, CancellationToken.None));
    }

    [Fact]
    public async Task RefreshVfsAsync_fails_when_any_reported_directory_is_not_OK()
    {
        var (client, handler) = CreateClient();
        handler.EnqueueJson(HttpStatusCode.OK, """{"result":{"":"OK","extra":"boom"}}""");

        var ex = await Assert.ThrowsAsync<RcloneRcException>(() => client.RefreshVfsAsync(Fs, CancellationToken.None));

        Assert.Contains("boom", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshVfsAsync_maps_an_unknown_vfs_to_a_failure_with_the_status_and_text()
    {
        // vfs/rc.go getVFS: no VFS with that name is an rc error, HTTP 500 with an "error" string.
        var (client, handler) = CreateClient();
        handler.EnqueueJson(HttpStatusCode.InternalServerError,
            """{"error":"no VFS found with name \"bosun-example-nas:/volume1/share\"","status":500}""");

        var ex = await Assert.ThrowsAsync<RcloneRcException>(() => client.RefreshVfsAsync(Fs, CancellationToken.None));

        Assert.Equal(500, ex.HttpStatusCode);
        Assert.Contains("no VFS found", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefreshVfsAsync_rejects_an_empty_fs()
    {
        var (client, handler) = CreateClient();

        await Assert.ThrowsAsync<ArgumentException>(() => client.RefreshVfsAsync(string.Empty, CancellationToken.None));

        Assert.Empty(handler.Requests);
    }

    private static (RcloneClient Client, FakeHttpMessageHandler Handler) CreateClient(RcloneRcCredential? credential = null)
    {
        var handler = new FakeHttpMessageHandler();
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:5572/") };
        return (new RcloneClient(httpClient, credential ?? new RcloneRcCredential("bosun-test-user", "bosun-test-pass")), handler);
    }
}
