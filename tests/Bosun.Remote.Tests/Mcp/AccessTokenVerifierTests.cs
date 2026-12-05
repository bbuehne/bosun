using System.Text.Json.Nodes;
using Bosun.Remote.Mcp;

namespace Bosun.Remote.Tests.Mcp;

public sealed class AccessTokenVerifierTests : IDisposable
{
    private readonly AccessTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private Task<AccessTokenResult> Verify(string token, RemoteMcpServerOptions? options = null)
        => _kit.Verifier(options).VerifyAsync(token, CancellationToken.None);

    private async Task AssertRejected(string token, AccessTokenRejection expected, RemoteMcpServerOptions? options = null)
    {
        var result = await Verify(token, options);
        Assert.False(result.IsValid);
        Assert.Equal(expected, result.Rejection);
    }

    // ---- accepted ----

    [Fact]
    public async Task A_valid_email_token_is_accepted()
        => Assert.True((await Verify(_kit.SignRs256(AccessTestKit.PersonClaims()))).IsValid);

    [Fact]
    public async Task The_email_is_compared_ignoring_case()
        => Assert.True((await Verify(_kit.SignRs256(AccessTestKit.PersonClaims("OWNER@Example.COM")))).IsValid);

    [Fact]
    public async Task A_valid_service_token_is_accepted()
        => Assert.True((await Verify(_kit.SignRs256(AccessTestKit.ServiceClaims()))).IsValid);

    [Fact]
    public async Task The_audience_may_be_a_list_that_contains_the_expected_tag()
    {
        var claims = AccessTestKit.PersonClaims();
        claims["aud"] = new JsonArray("some-other-app", AccessTestKit.Audience);
        Assert.True((await Verify(_kit.SignRs256(claims))).IsValid);
    }

    // ---- signature and algorithm ----

    [Fact]
    public Task A_token_signed_with_an_untrusted_key_is_rejected()
        => AssertRejected(_kit.SignRs256(AccessTestKit.PersonClaims(), with: _kit.AttackerKey), AccessTokenRejection.InvalidToken);

    [Fact]
    public Task A_token_with_an_unknown_kid_is_rejected()
        => AssertRejected(_kit.SignRs256(AccessTestKit.PersonClaims(), kid: "kid-unknown", with: _kit.AttackerKey), AccessTokenRejection.UnknownKey);

    [Fact]
    public Task A_token_with_no_kid_is_rejected()
        => AssertRejected(_kit.SignRs256(AccessTestKit.PersonClaims(), kid: null), AccessTokenRejection.MissingKeyId);

    [Fact]
    public Task An_unsigned_alg_none_token_is_rejected()
        => AssertRejected(_kit.Unsigned(AccessTestKit.PersonClaims()), AccessTokenRejection.UnsupportedAlgorithm);

    [Fact]
    public Task An_HS256_token_signed_with_the_public_key_bytes_is_rejected()
        => AssertRejected(_kit.Hs256WithPublicKey(AccessTestKit.PersonClaims()), AccessTokenRejection.UnsupportedAlgorithm);

    [Fact]
    public async Task A_token_whose_payload_was_altered_after_signing_is_rejected()
    {
        var parts = _kit.SignRs256(AccessTestKit.PersonClaims("someone-else@example.com")).Split('.');
        var genuine = _kit.SignRs256(AccessTestKit.PersonClaims()).Split('.');
        // Genuine signature, swapped-in payload.
        await AssertRejected($"{genuine[0]}.{parts[1]}.{genuine[2]}", AccessTokenRejection.InvalidToken);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    [InlineData("a.b.c")]
    [InlineData("....")]
    public Task Malformed_input_is_rejected(string token)
        => AssertRejected(token, AccessTokenRejection.Malformed);

    // ---- claims ----

    [Fact]
    public Task The_wrong_issuer_is_rejected()
    {
        var claims = AccessTestKit.PersonClaims();
        claims["iss"] = "https://evil.cloudflareaccess.com";
        return AssertRejected(_kit.SignRs256(claims), AccessTokenRejection.InvalidToken);
    }

    [Fact]
    public Task An_issuer_that_only_starts_with_the_right_one_is_rejected()
    {
        var claims = AccessTestKit.PersonClaims();
        claims["iss"] = "https://" + AccessTestKit.TeamDomain + ".evil.example";
        return AssertRejected(_kit.SignRs256(claims), AccessTokenRejection.InvalidToken);
    }

    [Fact]
    public Task The_wrong_audience_is_rejected()
    {
        var claims = AccessTestKit.PersonClaims();
        claims["aud"] = new JsonArray("a-different-application");
        return AssertRejected(_kit.SignRs256(claims), AccessTokenRejection.InvalidToken);
    }

    [Fact]
    public Task A_missing_audience_is_rejected()
    {
        var claims = AccessTestKit.PersonClaims();
        claims.Remove("aud");
        return AssertRejected(_kit.SignRs256(claims), AccessTokenRejection.InvalidToken);
    }

    [Fact]
    public Task An_expired_token_is_rejected()
    {
        var claims = AccessTestKit.PersonClaims();
        claims["exp"] = AccessTestKit.Now.AddMinutes(-5).ToUnixTimeSeconds();
        return AssertRejected(_kit.SignRs256(claims), AccessTokenRejection.InvalidToken);
    }

    [Fact]
    public async Task An_expiry_inside_the_clock_skew_is_still_accepted()
    {
        var claims = AccessTestKit.PersonClaims();
        claims["exp"] = AccessTestKit.Now.AddSeconds(-10).ToUnixTimeSeconds();
        Assert.True((await Verify(_kit.SignRs256(claims))).IsValid);
    }

    [Fact]
    public Task A_token_that_is_not_valid_yet_is_rejected()
    {
        var claims = AccessTestKit.PersonClaims();
        claims["nbf"] = AccessTestKit.Now.AddMinutes(10).ToUnixTimeSeconds();
        return AssertRejected(_kit.SignRs256(claims), AccessTokenRejection.InvalidToken);
    }

    [Fact]
    public async Task An_nbf_inside_the_clock_skew_is_accepted()
    {
        var claims = AccessTestKit.PersonClaims();
        claims["nbf"] = AccessTestKit.Now.AddSeconds(10).ToUnixTimeSeconds();
        Assert.True((await Verify(_kit.SignRs256(claims))).IsValid);
    }

    [Fact]
    public Task A_token_with_no_expiry_is_rejected()
    {
        var claims = AccessTestKit.PersonClaims();
        claims.Remove("exp");
        return AssertRejected(_kit.SignRs256(claims), AccessTokenRejection.InvalidToken);
    }

    [Fact]
    public async Task Expiry_is_judged_by_the_injected_clock()
    {
        var token = _kit.SignRs256(AccessTestKit.PersonClaims());
        Assert.True((await Verify(token)).IsValid);

        _kit.Time.Advance(TimeSpan.FromHours(2));

        await AssertRejected(token, AccessTokenRejection.InvalidToken);
    }

    // ---- identity ----

    [Fact]
    public Task The_wrong_email_is_rejected()
        => AssertRejected(_kit.SignRs256(AccessTestKit.PersonClaims("intruder@example.com")), AccessTokenRejection.IdentityNotAllowed);

    [Fact]
    public Task A_token_with_no_email_and_no_common_name_is_rejected()
    {
        var claims = AccessTestKit.PersonClaims();
        claims.Remove("email");
        return AssertRejected(_kit.SignRs256(claims), AccessTokenRejection.IdentityNotAllowed);
    }

    [Fact]
    public Task A_service_token_with_the_wrong_client_id_is_rejected()
        => AssertRejected(_kit.SignRs256(AccessTestKit.ServiceClaims("ffffffffffffffffffffffffffffffff.access")), AccessTokenRejection.IdentityNotAllowed);

    [Fact]
    public Task A_service_token_whose_client_id_differs_only_in_case_is_rejected()
        => AssertRejected(_kit.SignRs256(AccessTestKit.ServiceClaims(AccessTestKit.ServiceClientId.ToUpperInvariant())), AccessTokenRejection.IdentityNotAllowed);

    [Fact]
    public Task An_email_token_is_rejected_when_only_a_service_token_is_allowed()
        => AssertRejected(
            _kit.SignRs256(AccessTestKit.PersonClaims()),
            AccessTokenRejection.IdentityNotAllowed,
            AccessTestKit.Options(email: null));

    [Fact]
    public Task A_service_token_is_rejected_when_only_an_email_is_allowed()
        => AssertRejected(
            _kit.SignRs256(AccessTestKit.ServiceClaims()),
            AccessTokenRejection.IdentityNotAllowed,
            AccessTestKit.Options(serviceClientId: null));

    [Fact]
    public async Task Each_identity_path_works_alone()
    {
        Assert.True((await Verify(_kit.SignRs256(AccessTestKit.PersonClaims()), AccessTestKit.Options(serviceClientId: null))).IsValid);
        Assert.True((await Verify(_kit.SignRs256(AccessTestKit.ServiceClaims()), AccessTestKit.Options(email: null))).IsValid);
    }

    [Fact]
    public Task A_non_string_email_claim_is_rejected()
    {
        var claims = AccessTestKit.PersonClaims();
        claims["email"] = new JsonArray(AccessTestKit.Email);
        return AssertRejected(_kit.SignRs256(claims), AccessTokenRejection.IdentityNotAllowed);
    }

    // ---- fail closed ----

    [Fact]
    public async Task A_key_source_that_cannot_fetch_keys_rejects_a_token_that_would_otherwise_pass()
    {
        var token = _kit.SignRs256(AccessTestKit.PersonClaims());
        Assert.True((await Verify(token)).IsValid);

        _kit.Keys.Throw = true;

        await AssertRejected(token, AccessTokenRejection.KeysUnavailable);
    }

    [Fact]
    public void Options_that_fail_validation_cannot_build_a_verifier()
        => Assert.Throws<ArgumentException>(() => _kit.Verifier(AccessTestKit.Options(email: null, serviceClientId: null)));
}
