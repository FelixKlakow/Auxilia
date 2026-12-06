using System.Security.Cryptography;
using Auxilia.Core.Api.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Auxilia.Core.Api.Tests;

/// <summary>
/// Stands in for the directory (Entra) in component tests of access-token authentication: it
/// issues signed access tokens and serves the issuer and signing key the Core validates them
/// against — the real validation path runs, without a tenant.
/// </summary>
public sealed class TestDirectory : IDisposable
{
    public const string Authority = "https://directory.test/tenant/v2.0";
    public const string ApiClientId = "11111111-1111-1111-1111-111111111111";
    public const string ProductClientId = "22222222-2222-2222-2222-222222222222";
    public const string Scope = "access_as_user";

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly RSA _foreignRsa = RSA.Create(2048);

    /// <summary>Points the host at this directory: the authority, the app, and the directory's metadata.</summary>
    public void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("Oidc:Authority", Authority);
        builder.UseSetting("Oidc:ClientId", ApiClientId);
        builder.UseSetting("Oidc:Api:Enabled", "true");
        builder.UseSetting("Oidc:Api:RequiredScope", Scope);
        builder.UseSetting("Oidc:Api:AllowedClients:0", ProductClientId);
        builder.ConfigureTestServices(services =>
        {
            var configuration = new OpenIdConnectConfiguration { Issuer = Authority };
            configuration.SigningKeys.Add(new RsaSecurityKey(_rsa.ExportParameters(false)) { KeyId = "directory-key" });
            services.RemoveAll<AccessTokenMetadata>();
            services.AddSingleton(new AccessTokenMetadata(
                new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration)));
        });
    }

    /// <summary>
    /// An access token the directory issued to the product for <paramref name="objectId"/>. Every
    /// argument overrides what a valid token carries — to build the tokens that must be refused.
    /// </summary>
    public string IssueToken(
        string objectId, string? name = "Ada Lovelace", IReadOnlyList<string>? groups = null,
        string? audience = null, string? issuer = null, string? scope = Scope,
        string? client = ProductClientId, TimeSpan? lifetime = null, bool signedByAnotherKey = false,
        bool groupOverage = false)
    {
        var claims = new Dictionary<string, object> { ["oid"] = objectId, ["sub"] = $"pairwise-{objectId}" };
        if (name is not null)
            claims["name"] = name;
        if (scope is not null)
            claims["scp"] = scope;
        if (client is not null)
            claims["azp"] = client;
        if (groups is not null)
            claims["groups"] = groups;
        if (groupOverage)
            claims["hasgroups"] = "true";

        var expires = DateTime.UtcNow + (lifetime ?? TimeSpan.FromMinutes(30));
        var key = signedByAnotherKey
            ? new RsaSecurityKey(_foreignRsa) { KeyId = "directory-key" }
            : new RsaSecurityKey(_rsa) { KeyId = "directory-key" };
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer ?? Authority,
            Audience = audience ?? $"api://{ApiClientId}",
            Claims = claims,
            NotBefore = expires.AddHours(-1),
            IssuedAt = expires.AddHours(-1),
            Expires = expires,
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
        });
    }

    public void Dispose()
    {
        _rsa.Dispose();
        _foreignRsa.Dispose();
    }
}
