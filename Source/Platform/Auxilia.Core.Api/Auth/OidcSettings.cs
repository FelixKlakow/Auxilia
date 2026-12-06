namespace Auxilia.Core.Api.Auth;

/// <summary>
/// Entra ID (OIDC) relying-party configuration, bound from the <c>Oidc</c> section. When
/// <see cref="Enabled"/> is false the interactive OIDC scheme is not registered and only local
/// password + API-key authentication are available.
/// </summary>
public sealed class OidcSettings
{
    public bool Enabled { get; set; }

    /// <summary>OIDC authority, e.g. <c>https://login.microsoftonline.com/{tenantId}/v2.0</c>.</summary>
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    /// <summary>Provider name recorded on provisioned principals' external subject.</summary>
    public string ProviderName { get; set; } = "entra";

    /// <summary>Redirect path Entra returns the authorization code to.</summary>
    public string CallbackPath { get; set; } = "/auth/oidc-callback";

    /// <summary>Extra scopes beyond openid/profile/email (e.g. a group scope) requested at sign-in.</summary>
    public IList<string> Scopes { get; set; } = new List<string>();

    /// <summary>
    /// When true, the user's access token is retained (encrypted, session-lifetime) at sign-in so
    /// workflows can act on-behalf-of the user via OBO delegation. Off by default — retaining a user
    /// token is opt-in. No refresh token is ever stored.
    /// </summary>
    public bool EnableDelegation { get; set; }

    /// <summary>The directory's access tokens as API credentials (<c>Oidc:Api</c>).</summary>
    public OidcApiSettings Api { get; set; } = new();
}

/// <summary>
/// Lets a person's directory access token authenticate API and MCP calls
/// (<c>Authorization: Bearer &lt;jwt&gt;</c>) — what a product obtains for its signed-in user through
/// the on-behalf-of flow. The token resolves to the same principal an interactive sign-in of that
/// person does, provisioned on first sight. Independent of <see cref="OidcSettings.Enabled"/>;
/// needs <see cref="OidcSettings.Authority"/> for the signing keys and the issuer.
/// </summary>
public sealed class OidcApiSettings
{
    public bool Enabled { get; set; }

    /// <summary>
    /// The <c>aud</c> values accepted. Empty = the app's own: <see cref="OidcSettings.ClientId"/>
    /// and <c>api://{ClientId}</c>.
    /// </summary>
    public IList<string> Audiences { get; set; } = new List<string>();

    /// <summary>
    /// The delegated scope a token must carry (e.g. <c>access_as_user</c>); null = any. A token
    /// without a scope claim — one an application obtained for itself — is refused either way.
    /// </summary>
    public string? RequiredScope { get; set; }

    /// <summary>
    /// The client applications (<c>azp</c> / <c>appid</c>) whose tokens are accepted; empty = every
    /// client the directory issued a token for this audience to.
    /// </summary>
    public IList<string> AllowedClients { get; set; } = new List<string>();

    /// <summary>
    /// Issuers accepted besides the authority's own (its metadata's <c>issuer</c>) — e.g. the
    /// tenant's v1 issuer when the app registration issues v1 access tokens.
    /// </summary>
    public IList<string> ValidIssuers { get; set; } = new List<string>();

    /// <summary>
    /// Set when the app registration emits the <c>groups</c> claim in access tokens: a token without
    /// one then means the person is in no group. Off, such a token leaves the person's directory
    /// groups (and the roles mapped from them) as their last sign-in or token reported them.
    /// </summary>
    public bool TokensCarryGroups { get; set; }
}
