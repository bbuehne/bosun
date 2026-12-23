using Bosun.Diagnostics;

namespace Bosun.Tests.Diagnostics;

/// <summary>
/// The shapes added for bs-idzn: Bearer tokens, CF-Access-* headers, JWTs, URL user-info, secret-named
/// pairs in JSON, key=value and TOML inline-table form, and the guarantee that a pattern which runs out
/// of time removes the line instead of passing it through. Each test also says what must NOT change.
/// </summary>
public sealed class DiagnosticsRedactorWidenedTests
{
    private static string Redact(string text) => new DiagnosticsRedactor(null).Redact(text);

    // ---- Bearer ------------------------------------------------------------------------------

    [Theory]
    [InlineData("Authorization: Bearer abc123def456ghi789", "abc123def456ghi789", "Authorization: Bearer ***")]
    [InlineData("authorization: bearer abc123def456ghi789", "abc123def456ghi789", "authorization: bearer ***")]
    [InlineData("{\"Authorization\": \"Bearer abc123def456ghi789\"}", "abc123def456ghi789", "\"Bearer ***\"}")]
    [InlineData("sent Bearer a1B2c3D4e5F6g7H8i9J0kLmNoPqRsTuVwXyZ== to the connector", "a1B2c3D4e5F6g7H8i9J0kLmNoPqRsTuVwXyZ", "Bearer *** to the connector")]
    [InlineData("Bearer eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ4In0.c2lnbmF0dXJl", "c2lnbmF0dXJl", "Bearer ***")]
    public void Bearer_tokens_are_redacted(string input, string secret, string expected)
    {
        var result = Redact(input);

        Assert.DoesNotContain(secret, result);
        Assert.Contains(expected, result);
    }

    [Theory]
    [InlineData("Bearer authentication is not supported by this endpoint")]
    [InlineData("the Bearer scheme was rejected")]
    [InlineData("no bearer present")]
    public void The_word_bearer_in_ordinary_text_is_left_alone(string line)
    {
        Assert.Equal(line, Redact(line));
    }

    // ---- Cloudflare Access ---------------------------------------------------------------------

    [Theory]
    [InlineData("CF-Access-Client-Id: 0123456789abcdef.access", "0123456789abcdef", "CF-Access-Client-Id: ***")]
    [InlineData("CF-Access-Client-Secret: 9f8e7d6c5b4a39281706f5e4d3c2b1a0", "9f8e7d6c5b4a39281706f5e4d3c2b1a0", "CF-Access-Client-Secret: ***")]
    [InlineData("cf-access-jwt-assertion: abc.def.ghi", "abc.def.ghi", "cf-access-jwt-assertion: ***")]
    [InlineData("CF-Access-Jwt-Assertion: eyJhbGciOiJSUzI1NiIsImtpZCI6IngifQ.eyJlbWFpbCI6InUifQ.c2ln", "eyJhbGci", "CF-Access-Jwt-Assertion: ***")]
    [InlineData("{\"CF-Access-Client-Secret\":\"9f8e7d6c5b4a\"}", "9f8e7d6c5b4a", "\"CF-Access-Client-Secret\":***")]
    [InlineData("CF_Access_Client_Secret=9f8e7d6c5b4a", "9f8e7d6c5b4a", "CF_Access_Client_Secret=***")]
    [InlineData("CF-Access-Authenticated-User-Email: someone@example.com", "someone@example.com", "CF-Access-Authenticated-User-Email: ***")]
    [InlineData("Cookie: other=1; CF_Authorization=abc123def456; x=2", "abc123def456", "CF_Authorization=***")]
    public void Cloudflare_access_header_values_are_redacted_and_the_header_name_stays(string input, string secret, string expected)
    {
        var result = Redact(input);

        Assert.DoesNotContain(secret, result);
        Assert.Contains(expected, result);
    }

    [Fact]
    public void A_bare_jwt_is_redacted_wherever_it_appears()
    {
        const string jwt = "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dBjftJeZ4CVPmB92K27uhbUJU1p1r_wW1gFWFOEjXk";

        var result = Redact($"connector rejected assertion {jwt} from the tunnel");

        Assert.DoesNotContain("eyJhbGci", result);
        Assert.DoesNotContain("dBjftJeZ", result);
        Assert.Equal("connector rejected assertion *** from the tunnel", result);
    }

    [Fact]
    public void A_header_that_only_mentions_cloudflare_access_without_the_header_shape_is_left_alone()
    {
        const string line = "Cloudflare Access application audience check passed for the tunnel";

        Assert.Equal(line, Redact(line));
    }

    // ---- secret-named values in JSON and key=value form ------------------------------------------

    [Theory]
    [InlineData("login password=hunter2 failed", "hunter2", "password=***")]
    [InlineData("login Password: hunter2 failed", "hunter2", "Password: ***")]
    [InlineData("{\"password\":\"hunter2\",\"user\":\"someone\"}", "hunter2", "\"password\":\"***\",\"user\":\"someone\"")]
    [InlineData("{ \"client_secret\": \"hunter2\" }", "hunter2", "\"client_secret\": \"***\"")]
    [InlineData("{\"access_token\":\"hunter2\",\"expires\":3600}", "hunter2", "\"access_token\":\"***\",\"expires\":3600")]
    [InlineData("refresh-token=hunter2 expires=3600", "hunter2", "refresh-token=*** expires=3600")]
    [InlineData("clientSecret=hunter2", "hunter2", "clientSecret=***")]
    [InlineData("api_key=hunter2 format=json", "hunter2", "api_key=*** format=json")]
    [InlineData("x-api-key: hunter2", "hunter2", "x-api-key: ***")]
    [InlineData("apikey = 'hunter2'", "hunter2", "apikey = '***'")]
    [InlineData("remote :sftp,host=files.example.net,user=someone,pass=hunter2:/srv", "hunter2", "pass=***")]
    [InlineData("sftp_key_file_pass=hunter2", "hunter2", "sftp_key_file_pass=***")]
    [InlineData("event {\\\"password\\\":\\\"hunter2\\\",\\\"n\\\":1}", "hunter2", "\\\"password\\\":\\\"***\\\",\\\"n\\\":1")]
    [InlineData("password = [\"hunter2\", \"hunter3\"]", "hunter3", "password = \"***\"")]
    [InlineData("db_passwd=hunter2", "hunter2", "db_passwd=***")]
    [InlineData("PRIVATE_KEY=hunter2", "hunter2", "PRIVATE_KEY=***")]
    public void Secret_named_values_are_redacted_in_json_and_key_value_form(string input, string secret, string expected)
    {
        var result = Redact(input);

        Assert.DoesNotContain(secret, result);
        Assert.Contains(expected, result);
    }

    [Theory]
    [InlineData("2026-10-01 14:30:00.123 +00:00 [INF] Probe passed for example (12 ms)")]
    [InlineData("2026-10-01 14:30:00.123 +00:00 [INF] Mounted example at P: (rclone remote bosun-example:/srv/data)")]
    [InlineData("2026-10-01 14:30:00.123 +00:00 [WRN] Probe failed for example: ssh: handshake failed: unable to authenticate, attempted methods [none publickey password], no supported methods remain")]
    [InlineData("Permission denied (publickey,password).")]
    [InlineData("Enter passphrase for key '/home/someone/.ssh/id_ed25519'")]
    [InlineData("rclone rcd --rc-addr 127.0.0.1:5572 --rc-no-auth-is-not-set --transfers 4")]
    [InlineData("identity_file = \"~/.ssh/id_ed25519\"")]
    [InlineData("identity_file = \"C:\\\\Users\\\\someone\\\\.ssh\\\\id_rsa\" # the key for example")]
    [InlineData("Using key C:\\Users\\someone\\.ssh\\id_ed25519 for example")]
    [InlineData("bypass: skipped; compass: north; passed=true; tokens: 5; bucket refilled: 3")]
    [InlineData("hostname = \"files.example.net\"  user = \"someone\"  port = 22")]
    [InlineData("rc port 5572 held by PID 4321 (rclone.exe, started 2026-09-28T08:00:00+00:00)")]
    [InlineData("tunnel_hostname = \"bosun.example.com\" access_team_domain = \"yourteam.cloudflareaccess.com\"")]
    [InlineData("{\"hostKey\":\"example\",\"state\":\"Mounted\",\"drive\":\"P:\",\"consecutiveMountedFailures\":0}")]
    public void Ordinary_log_lines_and_key_paths_are_not_mangled(string line)
    {
        Assert.Equal(line, Redact(line));
    }

    // ---- URL user-info ---------------------------------------------------------------------------

    [Theory]
    [InlineData("GET https://someone:hunter2@files.example.net/a/b", "hunter2", "https://***@files.example.net/a/b")]
    [InlineData("GET https://ghp_hunter2token@github.com/o/r.git", "hunter2", "https://***@github.com/o/r.git")]
    [InlineData("fetch sftp://someone@files.example.net:22/srv", "someone", "sftp://***@files.example.net:22/srv")]
    [InlineData("fetch ftp://someone:p@ss@files.example.net/srv", "ss@files", "ftp://***@files.example.net/srv")]
    [InlineData("fetch http://u:hunter2@127.0.0.1:5572/core/version?x=1", "hunter2", "http://***@127.0.0.1:5572/core/version?x=1")]
    public void Url_user_info_is_redacted_with_or_without_a_password(string input, string secret, string expected)
    {
        var result = Redact(input);

        Assert.DoesNotContain(secret, result);
        Assert.Contains(expected, result);
    }

    [Theory]
    [InlineData("GET https://files.example.net:8443/path?owner=someone@example.com")]
    [InlineData("GET http://127.0.0.1:5572/core/version")]
    [InlineData("mail someone@example.com about https://example.com/#frag@x")]
    [InlineData("ssh someone@files.example.net")]
    public void Urls_without_user_info_and_plain_user_at_host_text_are_left_alone(string line)
    {
        Assert.Equal(line, Redact(line));
    }

    // ---- TOML inline tables ------------------------------------------------------------------------

    [Fact]
    public void Toml_inline_tables_lose_secret_named_values_but_keep_the_rest()
    {
        const string toml = """"
            [hosts.example]
            hostname = "files.example.net"
            auth = { user = "someone", password = "hunter2", identity_file = "~/.ssh/id_example" }
            servers = [ { name = "a", token = "hunter3" }, { name = "b", port = 22 } ]
            nested = { inner = { client_secret = 'hunter4' }, keep = 1 }
            """";

        var result = new DiagnosticsRedactor(null).RedactToml(toml);

        foreach (var secret in new[] { "hunter2", "hunter3", "hunter4" })
        {
            Assert.DoesNotContain(secret, result);
        }

        Assert.Contains("auth = { user = \"someone\", password = \"***\", identity_file = \"~/.ssh/id_example\" }", result);
        Assert.Contains("{ name = \"a\", token = \"***\" }", result);
        Assert.Contains("{ name = \"b\", port = 22 }", result);
        Assert.Contains("keep = 1", result);
        Assert.Contains("hostname = \"files.example.net\"", result);
    }

    [Fact]
    public void A_toml_inline_table_that_is_itself_the_value_of_a_secret_named_key_goes_whole_even_over_several_lines()
    {
        const string toml = """"
            credentials = { user = "someone", pw = "hunter2" }
            tokens = {
              a = "hunter3",
              b = { c = "hunter4" }
            }
            after = "kept"
            """";

        var result = new DiagnosticsRedactor(null).RedactToml(toml);

        foreach (var secret in new[] { "hunter2", "hunter3", "hunter4", "someone" })
        {
            Assert.DoesNotContain(secret, result);
        }

        Assert.Contains("credentials = \"***\"", result);
        Assert.Contains("tokens = \"***\"", result);
        Assert.Contains("after = \"kept\"", result);
    }

    // ---- no catastrophic backtracking -----------------------------------------------------------------

    [Theory]
    [InlineData("a", 300_000)]
    [InlineData("-", 300_000)]
    [InlineData("--", 150_000)]
    [InlineData("--a", 100_000)]
    [InlineData("password", 40_000)]
    [InlineData("pass", 60_000)]
    [InlineData("token_", 50_000)]
    [InlineData("a-", 150_000)]
    [InlineData("a=", 150_000)]
    [InlineData("\"a", 150_000)]
    [InlineData("\\\"", 150_000)]
    [InlineData("Bearer ", 40_000)]
    [InlineData("CF-Access-", 30_000)]
    [InlineData("eyJabcde", 30_000)]
    [InlineData("a:", 150_000)]
    [InlineData("a@", 150_000)]
    [InlineData("x://", 70_000)]
    public void Very_long_lines_are_checked_in_time_and_come_back_whole(string unit, int repeat)
    {
        // Under the production time limit a line that is merely long is never dropped. A pattern that
        // backtracks badly would run out of time here and the line would come back as TimedOutLine.
        var line = string.Concat(Enumerable.Repeat(unit, repeat));
        Assert.Equal(line, ExpectUnchanged(line));
    }

    // ---- fail closed ------------------------------------------------------------------------------------

    // The private-key pattern is the one that needs a lazy match, so it is the one a timeout can reach.
    // A line made of thousands of "BEGIN" markers with no "END" makes it run out of time: it needs over 8 s on
    // a fast PC. The limit must also be long enough that an ordinary line never reaches it on a busy build
    // machine; 5 ms was not.
    private static readonly TimeSpan ShortLimit = TimeSpan.FromMilliseconds(500);

    private static readonly string EndlessKeyLine =
        string.Concat(Enumerable.Repeat("-----BEGIN PRIVATE KEY----- ", 20_000));

    [Fact]
    public void A_line_the_patterns_cannot_finish_in_time_is_removed_not_passed_through()
    {
        var redactor = new DiagnosticsRedactor(null, ShortLimit);
        var text = string.Join('\n', "before", EndlessKeyLine + " password=hunter2") + "\n";

        var result = redactor.Redact(text);

        Assert.Equal($"before\n{DiagnosticsRedactor.TimedOutLine}\n", result);
        Assert.DoesNotContain("hunter2", result);
    }

    [Fact]
    public void A_line_that_timed_out_while_opening_a_private_key_block_takes_the_key_body_with_it()
    {
        var redactor = new DiagnosticsRedactor(null, ShortLimit);
        var text = string.Join('\n', "before", EndlessKeyLine, "KEYBODY-SECRET", "-----END PRIVATE KEY-----", "after") + "\n";

        var result = redactor.Redact(text);

        Assert.DoesNotContain("KEYBODY-SECRET", result);
        Assert.Equal($"before\n{DiagnosticsRedactor.TimedOutLine}\nafter\n", result);
    }

    [Fact]
    public void A_streamed_log_loses_only_the_line_that_timed_out_and_the_key_block_it_opened()
    {
        var redactor = new DiagnosticsRedactor(null, ShortLimit);
        using var reader = new StringReader(string.Join('\n', "first", EndlessKeyLine, "-----END PRIVATE KEY-----", "last"));
        using var writer = new StringWriter { NewLine = "\n" };

        redactor.Redact(reader, writer);

        Assert.Equal($"first\n{DiagnosticsRedactor.TimedOutLine}\nlast\n", writer.ToString());
    }

    [Fact]
    public void A_config_the_patterns_cannot_finish_in_time_is_removed_whole()
    {
        // 1 ms is the shortest limit a regex accepts; a key 20 million characters long cannot be scanned in it.
        var redactor = new DiagnosticsRedactor(null, TimeSpan.FromMilliseconds(1));
        var toml = "[hosts.example]\n" + new string('a', 20_000_000) + " = 1\npassword = \"hunter2\"\n";

        var result = redactor.RedactToml(toml);

        Assert.Equal(DiagnosticsRedactor.TimedOutToml, result);
        Assert.DoesNotContain("hunter2", result);
    }

    [Fact]
    public void An_ordinary_config_is_not_removed_by_the_time_limit_machinery()
    {
        var result = new DiagnosticsRedactor(null).RedactToml("[hosts.example]\nhostname = \"files.example.net\"\n");

        Assert.Contains("hostname = \"files.example.net\"", result);
        Assert.NotEqual(DiagnosticsRedactor.TimedOutToml, result);
    }

    private static string ExpectUnchanged(string line)
    {
        var result = Redact(line);
        Assert.NotEqual(DiagnosticsRedactor.TimedOutLine, result);
        return result;
    }
}
