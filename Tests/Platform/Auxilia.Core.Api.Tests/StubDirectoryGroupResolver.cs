using Auxilia.Core.Api.Auth;

namespace Auxilia.Core.Api.Tests;

/// <summary>
/// Stands in for the Microsoft Graph overage lookup in component tests: returns a fixed set of group
/// ids for any subject, so the <c>/auth/callback</c> overage path (detect → fetch → map to roles)
/// runs without a live tenant or Graph call.
/// </summary>
public sealed class StubDirectoryGroupResolver(IReadOnlyList<string> groupIds, string? delegatedResource = null)
    : IDirectoryGroupResolver
{
    /// <summary>The token each lookup was made with — the exchanged one, for an API access token.</summary>
    public List<string?> Tokens { get; } = [];

    public string? DelegatedResource => delegatedResource;

    public Task<IReadOnlyList<string>> GetGroupIdsAsync(string subject, string? accessToken, CancellationToken ct = default)
    {
        Tokens.Add(accessToken);
        return Task.FromResult(groupIds);
    }
}
