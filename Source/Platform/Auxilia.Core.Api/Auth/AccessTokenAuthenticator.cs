using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Auxilia.Core.Api.Services;
using Auxilia.Governance.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Auxilia.Core.Api.Auth;

/// <summary>Where access-token validation reads the directory's issuer and signing keys from.</summary>
public sealed record AccessTokenMetadata(BaseConfigurationManager Manager)
{
    /// <summary>The authority's published OIDC metadata, cached and refreshed on a key rollover.</summary>
    public static AccessTokenMetadata ForAuthority(string authority)
        => new(new ConfigurationManager<OpenIdConnectConfiguration>(
            authority.TrimEnd('/') + "/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever { RequireHttps = true }));
}

/// <summary>The session an access token authenticates, or why it was refused.</summary>
public readonly record struct AccessTokenOutcome(IdentitySession? Session, string? Refusal);

/// <summary>
/// Turns a person's directory access token into their platform session
/// (<see cref="OidcApiSettings"/>): the token is validated against the authority's published keys
/// (signature, issuer, audience, lifetime), must be a delegated one (a scope claim — the required
/// scope when one is configured) from an accepted client, and resolves to the principal an
/// interactive sign-in of the same person resolves to — provisioned on first sight, the directory
/// groups it carries mapped to roles exactly like a sign-in's. A validated token is remembered
/// until it expires, so only its first request pays for validation and provisioning; every
/// request still re-resolves the principal, so a disabled account stops at once.
/// </summary>
public sealed class AccessTokenAuthenticator(
    AccessTokenMetadata metadata,
    IOptions<OidcSettings> oidc,
    ExternalIdentityProvisioner provisioner,
    IIdentityProvider identityProvider,
    IDirectoryGroupResolver directoryGroups,
    IDelegatedTokenExchange tokenExchange,
    DelegatedTokenStore delegatedTokens,
    TimeProvider clock,
    ILogger<AccessTokenAuthenticator> logger)
{
    private const int MaxRememberedTokens = 20_000;

    private static readonly string[] AsymmetricAlgorithms =
    [
        SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSha384, SecurityAlgorithms.RsaSha512,
        SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.RsaSsaPssSha384, SecurityAlgorithms.RsaSsaPssSha512,
        SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.EcdsaSha384, SecurityAlgorithms.EcdsaSha512,
    ];

    private readonly JsonWebTokenHandler _handler = new() { MapInboundClaims = false };
    private readonly ConcurrentDictionary<string, Remembered> _remembered = new(StringComparer.Ordinal);
    private TokenValidationParameters? _parameters;

    private sealed record Remembered(Guid PrincipalId, DateTimeOffset ExpiresUtc);

    /// <summary>Three dot-separated segments starting like a JSON header — never an API key or a Core-minted bearer.</summary>
    public static bool LooksLikeJwt(string token)
        => token.StartsWith("eyJ", StringComparison.Ordinal) && token.Count(c => c == '.') == 2;

    /// <summary>The audiences a deployment accepts: its configured ones, else the app's own id in both forms.</summary>
    public static IReadOnlyList<string> AudiencesOf(OidcSettings settings)
        => settings.Api.Audiences.Where(a => !string.IsNullOrWhiteSpace(a)).ToList() is { Count: > 0 } configured
            ? configured
            : string.IsNullOrWhiteSpace(settings.ClientId)
                ? []
                : [settings.ClientId, $"api://{settings.ClientId}"];

    public async Task<AccessTokenOutcome> AuthenticateAsync(string token, CancellationToken ct)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        if (_remembered.TryGetValue(key, out var remembered))
        {
            if (remembered.ExpiresUtc > clock.GetUtcNow())
                return await identityProvider.ResolveSessionAsync(remembered.PrincipalId, ct) is { } live
                    ? new AccessTokenOutcome(live, null)
                    : Refused("The token's principal is no longer active.");
            _remembered.TryRemove(key, out _);
        }

        var settings = oidc.Value;
        var result = await _handler.ValidateTokenAsync(token, ParametersFor(settings));
        if (!result.IsValid)
        {
            logger.LogInformation("Refused an access token: {Reason}", result.Exception?.Message);
            return Refused("The access token is not valid for this API.");
        }

        var user = new ClaimsPrincipal(result.ClaimsIdentity);
        if (RefusalOf(user, settings.Api) is { } refusal)
        {
            logger.LogInformation("Refused an access token: {Reason}", refusal);
            return Refused(refusal);
        }

        ExternalIdentity claimed;
        try
        {
            claimed = CoreClaims.ExternalIdentityFromPrincipal(user, settings.ProviderName);
        }
        catch (InvalidOperationException)
        {
            return Refused("The access token names no subject.");
        }

        // An access token need not carry everything a sign-in does. What it leaves out stays as
        // the directory last reported it: a token without a name keeps the stored one, and a
        // token without a groups claim keeps the stored memberships — unless the deployment says
        // its tokens always carry the claim, where none means no groups.
        var known = await provisioner.FindAsync(claimed.Provider, claimed.Subject, ct);
        IReadOnlyList<string>? groups =
            user.HasClaim(c => c.Type == "groups") ? claimed.Groups : null;
        if (groups is null && CoreClaims.HasGroupOverage(user))
        {
            if (directoryGroups.DelegatedResource is { } resource
                && await tokenExchange.ExchangeAsync(token, resource, ct) is { Length: > 0 } directoryToken)
                groups = await directoryGroups.GetGroupIdsAsync(claimed.Subject, directoryToken, ct);
        }
        else if (groups is null && settings.Api.TokensCarryGroups)
        {
            groups = [];
        }

        var identity = claimed with
        {
            DisplayName = FirstClaim(user, "name")
                          ?? known?.DisplayName
                          ?? FirstClaim(user, "preferred_username", "upn", "unique_name", "email")
                          ?? claimed.Subject,
            Groups = groups ?? known?.Groups ?? [],
        };

        var session = await provisioner.ProvisionAsync(identity, ct);
        if (session is null)
            return Refused("The account is not permitted to sign in.");

        var expiresUtc = new DateTimeOffset(DateTime.SpecifyKind(result.SecurityToken.ValidTo, DateTimeKind.Utc));
        if (settings.EnableDelegation)
            await delegatedTokens.RetainAsync(session.PrincipalId, token, expiresUtc, ct);

        Remember(key, new Remembered(session.PrincipalId, expiresUtc));
        return new AccessTokenOutcome(session, null);
    }

    /// <summary>What disqualifies a validly signed token: not a person's delegated token, or not from an accepted client.</summary>
    private static string? RefusalOf(ClaimsPrincipal user, OidcApiSettings api)
    {
        var scopes = (FirstClaim(user, "scp", "scope") ?? "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (scopes.Length == 0)
            return "The access token was not issued for a signed-in person (it carries no scope).";
        if (api.RequiredScope is { Length: > 0 } required && !scopes.Contains(required, StringComparer.Ordinal))
            return $"The access token lacks the scope '{required}'.";
        var clients = api.AllowedClients.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        if (clients.Count > 0
            && (FirstClaim(user, "azp", "appid") is not { } client
                || !clients.Contains(client, StringComparer.OrdinalIgnoreCase)))
            return "The access token was issued to a client this API does not accept.";
        return null;
    }

    private TokenValidationParameters ParametersFor(OidcSettings settings)
        => _parameters ??= new TokenValidationParameters
        {
            ConfigurationManager = metadata.Manager,
            ValidIssuers = settings.Api.ValidIssuers.Where(i => !string.IsNullOrWhiteSpace(i)).ToList()
                is { Count: > 0 } issuers ? issuers : null,
            ValidAudiences = AudiencesOf(settings),
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidAlgorithms = AsymmetricAlgorithms,
            ClockSkew = TimeSpan.FromMinutes(2),
        };

    private void Remember(string key, Remembered entry)
    {
        if (_remembered.Count >= MaxRememberedTokens)
        {
            var now = clock.GetUtcNow();
            foreach (var (stale, value) in _remembered)
                if (value.ExpiresUtc <= now)
                    _remembered.TryRemove(stale, out _);
            if (_remembered.Count >= MaxRememberedTokens)
                _remembered.Clear();
        }
        _remembered[key] = entry;
    }

    private static string? FirstClaim(ClaimsPrincipal user, params string[] types)
        => types.Select(type => user.FindFirst(type)?.Value).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static AccessTokenOutcome Refused(string reason) => new(null, reason);
}
