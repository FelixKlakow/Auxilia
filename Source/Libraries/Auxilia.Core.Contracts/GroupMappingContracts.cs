namespace Auxilia.Core.Contracts;

/// <summary>
/// Request to map an identity-provider group claim to a built-in role at sign-in. The claim
/// <see cref="GroupMappingClaims.Everyone"/> maps every person of that provider — the role each
/// of them holds from their first sign-in on, with no group and no administrator involved.
/// </summary>
public sealed record CreateGroupMappingRequest(string IdentityProvider, string GroupClaim, string RoleName);

/// <summary>An administered directory group → role mapping.</summary>
public sealed record GroupMappingDto(Guid Id, string IdentityProvider, string GroupClaim, string RoleName);

/// <summary>Group claims with a meaning of their own in a group → role mapping.</summary>
public static class GroupMappingClaims
{
    /// <summary>
    /// Every person the identity provider signs in, whatever groups they are in. Cannot map to
    /// Administrator.
    /// </summary>
    public const string Everyone = "*";
}
