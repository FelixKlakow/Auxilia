using System.Text.Json;
using Auxilia.PlatformData;
using Auxilia.PlatformData.Entities;
using Auxilia.UniversalDataAccess;

namespace Auxilia.Governance.Identity;

/// <summary>
/// Just-in-time provisioning for federated (OIDC/Entra) sign-ins: turns a validated
/// <see cref="ExternalIdentity"/> into an <see cref="IdentitySession"/>, creating the backing
/// <see cref="PrincipalRecord"/> on first sight — keyed deterministically by external subject, with
/// no local credential ever stored. Directory group claims are mapped to roles and reconciled onto
/// the principal at every sign-in (the directory is the source of truth); the Policy Engine then
/// unions these with the principal's direct and first-class-group roles.
/// </summary>
public sealed class ExternalIdentityProvisioner(
    IDataAccess<PrincipalRecord> principals,
    IDataAccess<RoleAssignmentRecord> roleAssignments,
    GroupMappingResolver groupMappingResolver,
    AuditLog auditLog,
    PrincipalRoleCache? cache = null,
    GroupRoleResolver? groupRoles = null)
{
    /// <summary>Source tag for role assignments derived from IdP group claims (see <see cref="RoleAssignmentRecord.Source"/>).</summary>
    private const string DirectorySource = "GroupMapping";

    /// <summary>
    /// Resolves (creating on first sight) the principal for an external identity and returns its
    /// session. Returns <c>null</c> when the account exists but is disabled — signing in again must
    /// never silently re-enable it.
    /// </summary>
    public async Task<IdentitySession?> ProvisionAsync(ExternalIdentity identity, CancellationToken ct = default)
    {
        var subjectKey = SubjectKey(identity.Provider, identity.Subject);
        var principalId = DeterministicGuid.For("principal-external", subjectKey);
        var groupsJson = JsonSerializer.Serialize(identity.Groups);

        var principal = await principals.ReadAsync(principalId, ct);
        if (principal is null)
        {
            principal = new PrincipalRecord
            {
                Id = principalId,
                TenantId = Tenants.DefaultTenantId,
                Kind = "Human",
                DisplayName = identity.DisplayName,
                ExternalSubject = subjectKey,
                Status = "Active",
                DirectoryGroupsJson = groupsJson
            };
            await principals.SaveAsync(principal, ct);
            await auditLog.AppendAsync("external-identity", "principal.provisioned",
                principal.Id.ToString(), identity.Provider, ct: ct);
        }
        else if (principal.Status != "Active")
        {
            await auditLog.AppendAsync("external-identity", "principal.sign-in-denied",
                principal.Id.ToString(), "disabled", ct: ct);
            return null;
        }
        else if (principal.DisplayName != identity.DisplayName || principal.DirectoryGroupsJson != groupsJson)
        {
            // Keep the display name and directory group memberships current with the directory
            // (the source of truth) — the latter gates AD-group-scoped connector access.
            principal = principal with { DisplayName = identity.DisplayName, DirectoryGroupsJson = groupsJson };
            await principals.SaveAsync(principal, ct);
        }

        await auditLog.AppendAsync("external-identity", "principal.signed-in",
            principal.Id.ToString(), identity.Provider, ct: ct);

        await ReconcileDirectoryRolesAsync(principal.Id, identity, ct);
        cache?.Invalidate(principal.Id);

        var assignments = await roleAssignments.ReadAsync(ct);
        var directRoles = assignments
            .Where(a => a.PrincipalId == principal.Id)
            .Select(a => a.RoleName)
            .ToList();

        // The session carries the EFFECTIVE role set (direct + first-class-group roles), like the
        // local provider — claims-based checks must see what the Policy Engine sees.
        var roles = await EffectiveRoles.ResolveAsync(principal.Id, directRoles, groupRoles, cache, ct);
        return new IdentitySession(principal.Id, principal.Kind, principal.DisplayName, roles);
    }

    /// <summary>
    /// Registers an identity before its first sign-in, so roles and memberships can be given to
    /// the person in advance; returns the existing principal unchanged when it is already known.
    /// The principal it creates is the one that person's sign-in or access token resolves to.
    /// </summary>
    public async Task<PrincipalRecord> EnsureAsync(
        string provider, string subject, string displayName, string actor, CancellationToken ct = default)
    {
        var subjectKey = SubjectKey(provider, subject);
        var principalId = DeterministicGuid.For("principal-external", subjectKey);
        if (await principals.ReadAsync(principalId, ct) is { } existing)
            return existing;
        var principal = new PrincipalRecord
        {
            Id = principalId,
            TenantId = Tenants.DefaultTenantId,
            Kind = "Human",
            DisplayName = displayName,
            ExternalSubject = subjectKey,
            Status = "Active",
        };
        await principals.SaveAsync(principal, ct);
        await auditLog.AppendAsync(actor, "principal.provisioned", principal.Id.ToString(), provider, ct: ct);
        return principal;
    }

    /// <summary>
    /// What the directory last said about an identity — its display name and group memberships as
    /// stored — or null before its first sight. For a credential that does not carry them all (an
    /// access token without a name or group claim): provisioning from this keeps what is known.
    /// </summary>
    public async Task<ExternalIdentity?> FindAsync(string provider, string subject, CancellationToken ct = default)
    {
        var principalId = DeterministicGuid.For("principal-external", SubjectKey(provider, subject));
        if (await principals.ReadAsync(principalId, ct) is not { } principal)
            return null;
        IReadOnlyList<string> groups;
        try
        {
            groups = JsonSerializer.Deserialize<List<string>>(principal.DirectoryGroupsJson) ?? [];
        }
        catch (JsonException)
        {
            groups = [];
        }
        return new ExternalIdentity(provider, subject, principal.DisplayName, null, groups);
    }

    /// <summary>
    /// Reconciles the principal's directory-derived (<see cref="DirectorySource"/>) role assignments to
    /// exactly the set the current token's group claims map to: grants newly-mapped roles and revokes
    /// ones the directory no longer grants. Administered (<c>Direct</c>) and imported assignments are
    /// never touched, so a directory user who leaves a group loses only the group-granted role.
    /// </summary>
    private async Task ReconcileDirectoryRolesAsync(Guid principalId, ExternalIdentity identity, CancellationToken ct)
    {
        var wanted = (await groupMappingResolver.ResolveRolesAsync(identity.Provider, identity.Groups, ct))
            .Where(BuiltInRoles.Exists)
            .ToHashSet(StringComparer.Ordinal);

        var existing = (await roleAssignments.ReadAsync(ct))
            .Where(a => a.PrincipalId == principalId)
            .ToList();

        // Revoke directory-derived roles the token no longer grants (leave Direct/imported grants alone).
        foreach (var stale in existing.Where(a => a.Source == DirectorySource && !wanted.Contains(a.RoleName)))
        {
            await roleAssignments.RemoveAsync(stale.Id, ct);
            await auditLog.AppendAsync("external-identity", "role.revoked", principalId.ToString(), stale.RoleName, ct: ct);
        }

        // Grant newly-mapped roles not already held through any source.
        var alreadyHeld = existing.Select(a => a.RoleName).ToHashSet(StringComparer.Ordinal);
        foreach (var role in wanted.Where(r => !alreadyHeld.Contains(r)))
        {
            await roleAssignments.SaveAsync(new RoleAssignmentRecord
            {
                Id = RoleAssignmentRecord.IdFor(principalId, role),
                PrincipalId = principalId,
                RoleName = role,
                Source = DirectorySource
            }, ct);
            await auditLog.AppendAsync("external-identity", "role.assigned", principalId.ToString(), role, ct: ct);
        }
    }

    private static string SubjectKey(string provider, string subject) => $"{provider}|{subject}";
}
