using System.Net;
using System.Text;

namespace Bosun.Tests.Rclone.Fakes;

/// <summary>
/// Scriptable <see cref="HttpMessageHandler"/> backing the <see cref="HttpClient"/> injected into
/// <see cref="Bosun.Rclone.RcloneClient"/> under test -- no default-suite test performs real HTTP
/// (CLAUDE.md worktree-safety rules). Records every request's endpoint and raw body so tests can
/// assert on the ACTUAL JSON body <c>RcloneClient</c> sends, per the E3 brief's requirement to
/// assert on the body itself rather than a helper's return value.
/// </summary>
internal sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _scriptedResponses = new();

    public List<RecordedRequest> Requests { get; } = [];

    public void EnqueueJson(HttpStatusCode statusCode, string json) => _scriptedResponses.Enqueue(new HttpResponseMessage(statusCode)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        Requests.Add(new RecordedRequest(
            request.RequestUri!.AbsolutePath.TrimStart('/'), body, request.Headers.Authorization));

        if (_scriptedResponses.TryDequeue(out var next))
        {
            return next;
        }

        // The unscripted reply is what rclone sends when there is nothing to report. The two list endpoints always
        // carry their list, even when it is empty (bs-qdry); a bare {} there is a reply rclone never sends.
        var emptyReply = Requests[^1].Endpoint switch
        {
            "operations/list" => """{"list":[]}""",
            "mount/listmounts" => """{"mountPoints":[]}""",
            _ => "{}",
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(emptyReply, Encoding.UTF8, "application/json") };
    }
}

/// <summary><paramref name="Authorization"/> is the <c>Authorization</c> request header
/// (<see langword="null"/> if none was sent) -- bs-ard's Basic-auth requirement is asserted
/// against this rather than trusting <c>HttpClient.DefaultRequestHeaders</c> to have been applied,
/// since what actually reached the wire (or, here, the fake handler) is what matters.</summary>
internal sealed record RecordedRequest(string Endpoint, string Body, System.Net.Http.Headers.AuthenticationHeaderValue? Authorization);
