using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Auxilia.Core.Api.Auth;

/// <summary>
/// Authenticates a caller by a person's directory access token (<c>Authorization: Bearer &lt;jwt&gt;</c>)
/// — a product calling AS its signed-in user, with the token it obtained for them. It resolves to
/// the same <c>auxilia:principal-id</c> claim the other schemes produce
/// (<see cref="AccessTokenAuthenticator"/>). A bearer that is not a JWT defers (NoResult) to the
/// API-key and per-user-bearer schemes.
/// </summary>
public sealed class CoreAccessTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AccessTokenAuthenticator authenticator)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "CoreAccessToken";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();

        var token = header["Bearer ".Length..].Trim();
        if (!AccessTokenAuthenticator.LooksLikeJwt(token))
            return AuthenticateResult.NoResult();

        var outcome = await authenticator.AuthenticateAsync(token, Context.RequestAborted);
        return outcome.Session is { } session
            ? AuthenticateResult.Success(
                new AuthenticationTicket(CoreClaims.ToClaimsPrincipal(session, SchemeName), SchemeName))
            : AuthenticateResult.Fail(outcome.Refusal ?? "The access token was refused.");
    }
}
