using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Auxilia.Core.Api.Auth;
using Auxilia.Core.Api.Services;
using Auxilia.Core.Client;
using Auxilia.Core.Contracts;
using Auxilia.Governance;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Auxilia.Core.Api.Tests.ComponentTests;

/// <summary>
/// A person's directory access token as an API credential (<c>Oidc:Api</c>): a product calls the
/// Core AS its signed-in user with the token it obtained for them. The directory is a
/// <see cref="TestDirectory"/> — tokens are really signed and really validated. Covered: the token
/// resolves to the person's own principal (the one their interactive sign-in resolves to), their
/// runs belong to them and bind their personal connector, a run can be shared with the product's
/// own principal, a group's connector is usable by its members — and every token that is not a
/// valid, delegated one for this API from an accepted client is refused.
/// </summary>
[TestFixture]
[Category("Component")]
public sealed class AccessTokenAuthTests : CoreApiComponentTestBase
{
    private const string WorkflowType = "wt";
    private const string DevelopersGroup = "group-developers";

    private TestDirectory _directory = null!;
    private StubDirectoryGroupResolver _groupResolver = null!;
    private StubTokenExchange _exchange = null!;

    protected override void ConfigureHost(IWebHostBuilder builder)
    {
        _directory = new TestDirectory();
        _groupResolver = new StubDirectoryGroupResolver([DevelopersGroup], delegatedResource: "https://directory.test/graph");
        _exchange = new StubTokenExchange();
        _directory.Configure(builder);
        builder.UseSetting("Oidc:EnableDelegation", "true");
        builder.ConfigureTestServices(services =>
        {
            // The interactive sign-in of the same person, for the same-principal assertion.
            services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, StubExternalAuthHandler>(AuthSchemes.ExternalCookie, null);
            services.RemoveAll<IDirectoryGroupResolver>();
            services.AddSingleton<IDirectoryGroupResolver>(_groupResolver);
            services.RemoveAll<IDelegatedTokenExchange>();
            services.AddSingleton<IDelegatedTokenExchange>(_exchange);
        });
    }

    [SetUp]
    public async Task SeedAsync()
    {
        // Members of the developers group are Users; ungranted resources follow the open default,
        // so what these tests refuse is refused by identity, not by an unrelated grant.
        await Factory.Services.GetRequiredService<GroupMappingDirectory>()
            .CreateAsync("entra", DevelopersGroup, BuiltInRoles.User);
        await OpenDefaultResourceAccessAsync();
        await RegisterActiveTypeAsync(CreateClient(), WorkflowType,
            "docker://img@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
    }

    [TearDown]
    public void DisposeDirectory() => _directory.Dispose();

    // ------------------------------------------------------------------ the person's own principal

    [Test]
    public async Task AccessToken_AuthenticatesAsThePerson_ProvisionedOnFirstSight()
    {
        var me = await CoreAs(_directory.IssueToken("oid-ada", groups: [DevelopersGroup])).GetCurrentPrincipalAsync();

        Assert.Multiple(() =>
        {
            Assert.That(me.PrincipalId, Is.Not.EqualTo(Guid.Empty));
            Assert.That(me.DisplayName, Is.EqualTo("Ada Lovelace"));
            Assert.That(me.Roles, Is.EquivalentTo(new[] { BuiltInRoles.User }),
                "The token's directory groups map to roles exactly like a sign-in's.");
        });
    }

    [Test]
    public async Task AccessToken_ResolvesToThePrincipalOfThePersonsInteractiveSignIn()
    {
        var signedIn = await SignInInteractivelyAsync("oid-ada", groups: DevelopersGroup);

        var me = await CoreAs(_directory.IssueToken("oid-ada", groups: [DevelopersGroup])).GetCurrentPrincipalAsync();

        Assert.That(me.PrincipalId, Is.EqualTo(signedIn),
            "One person is one principal — however they reach the Core.");
    }

    [Test]
    public async Task TwoPeople_AreTwoPrincipals()
    {
        var ada = await CoreAs(_directory.IssueToken("oid-ada", groups: [DevelopersGroup])).GetCurrentPrincipalAsync();
        var bob = await CoreAs(_directory.IssueToken("oid-bob", name: "Bob", groups: [DevelopersGroup])).GetCurrentPrincipalAsync();

        Assert.That(bob.PrincipalId, Is.Not.EqualTo(ada.PrincipalId));
    }

    [Test]
    public async Task AccessToken_IsRetainedForDelegation_WhenDelegationIsEnabled()
    {
        var token = _directory.IssueToken("oid-ada", groups: [DevelopersGroup]);

        var me = await CoreAs(token).GetCurrentPrincipalAsync();

        var retained = await Factory.Services.GetRequiredService<DelegatedTokenStore>()
            .GetAsync(me.PrincipalId, CancellationToken.None);
        Assert.That(retained, Is.EqualTo(token),
            "A delegated slot of the person's run exchanges exactly this token on their behalf.");
    }

    // ------------------------------------------------------------------ their runs and connectors

    [Test]
    public async Task ThePersonsRun_BelongsToThem_AndBindsTheirPersonalConnector()
    {
        var ada = CoreAs(_directory.IssueToken("oid-ada", groups: [DevelopersGroup]));
        var me = await ada.GetCurrentPrincipalAsync();
        var mine = await ada.CreateConnectorAsync(new CreateConnector(
            "my agent account", "agent-provider", new Dictionary<string, string> { ["token"] = "secret" }));
        // A company connector and another person's connector of the same provider — neither is "mine".
        await CoreAsAdmin().CreateConnectorAsync(new CreateConnector(
            "shared agent account", "agent-provider", new Dictionary<string, string>(), ResourceScope.Company));
        await CoreAs(_directory.IssueToken("oid-bob", name: "Bob", groups: [DevelopersGroup]))
            .CreateConnectorAsync(new CreateConnector("bob's", "agent-provider", new Dictionary<string, string>()));

        var found = await ada.QueryConnectorsAsync(new ConnectorQuery("agent-provider") { OwnedByCaller = true });
        Assert.That(found.Items.Select(c => c.Id), Is.EqualTo(new[] { mine.Id }),
            "The person's own connector of a provider is found in one call.");

        var accepted = await ada.RunAsync(new RunRequest(
            WorkflowType, SlotBindings: [new SlotBinding("agent", ConnectorId: found.Items[0].Id)]));
        var run = await ada.GetRunAsync(accepted.RunId);

        Assert.Multiple(() =>
        {
            Assert.That(run!.RunsFor, Is.EqualTo(me.PrincipalId), "The run runs for the person, not for the product.");
            Assert.That(run.StartedBy, Is.Null);
        });
    }

    [Test]
    public async Task AnotherPersonsPersonalConnector_DoesNotBind()
    {
        var bobs = await CoreAs(_directory.IssueToken("oid-bob", name: "Bob", groups: [DevelopersGroup]))
            .CreateConnectorAsync(new CreateConnector("bob's", "agent-provider", new Dictionary<string, string>()));

        var refused = Assert.ThrowsAsync<CoreApiException>(() =>
            CoreAs(_directory.IssueToken("oid-ada", groups: [DevelopersGroup])).RunAsync(new RunRequest(
                WorkflowType, SlotBindings: [new SlotBinding("agent", ConnectorId: bobs.Id)])));

        Assert.That(refused!.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task ThePersonSharesTheirRun_WithTheProductsOwnPrincipal()
    {
        var (product, productPrincipal) = await ProductAsync();
        var ada = CoreAs(_directory.IssueToken("oid-ada", groups: [DevelopersGroup]));
        var accepted = await ada.RunAsync(new RunRequest(WorkflowType));
        Assert.That(await product.GetRunAsync(accepted.RunId), Is.Null,
            "Before the person shares it, their run is nobody else's to see.");

        await ada.SetRunGrantsAsync(accepted.RunId, new SetRunGrants(
            [new AccessGrant(AccessGrantKind.Principal, productPrincipal.ToString())]));

        Assert.That((await product.GetRunAsync(accepted.RunId))?.RunId, Is.EqualTo(accepted.RunId),
            "Shared with the product's principal, the product can follow the run for other members.");
    }

    [Test]
    public async Task ARepositoryConnectorSharedWithADirectoryGroup_BindsForItsMembersOnly()
    {
        // The team's repository account: one connector, granted to a directory group.
        var admin = CoreAsAdmin();
        var repository = await admin.CreateConnectorAsync(new CreateConnector(
            "team repositories", "repository-provider", new Dictionary<string, string> { ["token"] = "secret" }));
        await admin.SetConnectorGrantsAsync(repository.Id, new SetConnectorGrants(
            [new AccessGrant(AccessGrantKind.DirectoryGroup, "group-team-a")]));
        var member = CoreAs(_directory.IssueToken("oid-ada", groups: [DevelopersGroup, "group-team-a"]));
        var outsider = CoreAs(_directory.IssueToken("oid-bob", name: "Bob", groups: [DevelopersGroup]));
        var binding = new RunRequest(
            WorkflowType, SlotBindings: [new SlotBinding("repository", ConnectorId: repository.Id)]);

        var accepted = await member.RunAsync(binding);
        var refused = Assert.ThrowsAsync<CoreApiException>(() => outsider.RunAsync(binding));

        Assert.Multiple(() =>
        {
            Assert.That(accepted.RunId, Is.Not.EqualTo(Guid.Empty));
            Assert.That(refused!.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        });
        var visible = await member.QueryConnectorsAsync(new ConnectorQuery("repository-provider"));
        Assert.That(visible.Items.Select(c => c.Id), Is.EqualTo(new[] { repository.Id }),
            "A member finds the group's connector; it is not theirs, so the owner filter leaves it out.");
        Assert.That(
            (await member.QueryConnectorsAsync(new ConnectorQuery("repository-provider") { OwnedByCaller = true })).Items,
            Is.Empty);
        Assert.That((await outsider.QueryConnectorsAsync(new ConnectorQuery("repository-provider"))).Items, Is.Empty);
    }

    // ------------------------------------------------------------------ what a token leaves out

    [Test]
    public async Task TokenWithoutGroupsOrName_KeepsWhatTheDirectoryLastReported()
    {
        var signedIn = await SignInInteractivelyAsync("oid-ada", groups: DevelopersGroup);

        var me = await CoreAs(_directory.IssueToken("oid-ada", name: null, groups: null)).GetCurrentPrincipalAsync();

        Assert.Multiple(() =>
        {
            Assert.That(me.PrincipalId, Is.EqualTo(signedIn));
            Assert.That(me.DisplayName, Is.EqualTo("Ada Lovelace"), "A token without a name does not rename the person.");
            Assert.That(me.Roles, Does.Contain(BuiltInRoles.User),
                "A token without a groups claim does not revoke the roles their groups grant.");
        });
    }

    [Test]
    public async Task TokenWithGroupOverage_ReadsTheGroupsFromTheDirectory_OnBehalfOfThePerson()
    {
        var token = _directory.IssueToken("oid-ada", groups: null, groupOverage: true);

        var me = await CoreAs(token).GetCurrentPrincipalAsync();

        Assert.Multiple(() =>
        {
            Assert.That(me.Roles, Does.Contain(BuiltInRoles.User), "The resolver's groups map to roles.");
            Assert.That(_exchange.Exchanged, Is.EqualTo(new[] { (token, "https://directory.test/graph") }),
                "The person's API token is exchanged for one the directory lookup accepts.");
            Assert.That(_groupResolver.Tokens, Is.EqualTo(new[] { "exchanged-token" }));
        });
    }

    [Test]
    public async Task GroupsTheTokenNoLongerCarries_AreRevoked()
    {
        var first = await CoreAs(_directory.IssueToken("oid-ada", groups: [DevelopersGroup])).GetCurrentPrincipalAsync();
        Assert.That(first.Roles, Does.Contain(BuiltInRoles.User));

        var second = await CoreAs(_directory.IssueToken("oid-ada", groups: ["group-other"])).GetCurrentPrincipalAsync();

        Assert.That(second.Roles, Is.Empty, "A token's groups claim is the directory's current word.");
    }

    // ------------------------------------------------------------------ refusals

    private static IEnumerable<TestCaseData> RefusedTokens()
    {
        yield return new TestCaseData((Func<TestDirectory, string>)(d =>
            d.IssueToken("oid-ada", audience: "api://another-api"))).SetName("Refused_TokenForAnotherAudience");
        yield return new TestCaseData((Func<TestDirectory, string>)(d =>
            d.IssueToken("oid-ada", issuer: "https://directory.test/another-tenant/v2.0"))).SetName("Refused_TokenOfAnotherIssuer");
        yield return new TestCaseData((Func<TestDirectory, string>)(d =>
            d.IssueToken("oid-ada", lifetime: TimeSpan.FromMinutes(-10)))).SetName("Refused_ExpiredToken");
        yield return new TestCaseData((Func<TestDirectory, string>)(d =>
            d.IssueToken("oid-ada", signedByAnotherKey: true))).SetName("Refused_TokenSignedByAnotherKey");
        yield return new TestCaseData((Func<TestDirectory, string>)(d =>
            d.IssueToken("oid-ada", scope: null))).SetName("Refused_ApplicationTokenWithoutScope");
        yield return new TestCaseData((Func<TestDirectory, string>)(d =>
            d.IssueToken("oid-ada", scope: "another_scope"))).SetName("Refused_TokenWithoutTheRequiredScope");
        yield return new TestCaseData((Func<TestDirectory, string>)(d =>
            d.IssueToken("oid-ada", client: "33333333-3333-3333-3333-333333333333"))).SetName("Refused_TokenOfAnUnacceptedClient");
        yield return new TestCaseData((Func<TestDirectory, string>)(d =>
            d.IssueToken("oid-ada", client: null))).SetName("Refused_TokenNamingNoClient");
        yield return new TestCaseData((Func<TestDirectory, string>)(d =>
        {
            // A valid token with its payload swapped for another person's: the signature no longer fits.
            var valid = d.IssueToken("oid-ada").Split('.');
            var other = d.IssueToken("oid-admin", signedByAnotherKey: true).Split('.');
            return $"{valid[0]}.{other[1]}.{valid[2]}";
        })).SetName("Refused_TokenWithATamperedPayload");
    }

    [TestCaseSource(nameof(RefusedTokens))]
    public async Task Refused(Func<TestDirectory, string> token)
    {
        var response = await ClientWith(token(_directory)).GetAsync("/auth/me");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task UnsignedToken_IsRefused()
    {
        static string Encode(string json) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var payload = "{\"iss\":\"" + TestDirectory.Authority + "\",\"aud\":\"api://" + TestDirectory.ApiClientId
                      + "\",\"oid\":\"oid-ada\",\"scp\":\"" + TestDirectory.Scope + "\",\"azp\":\""
                      + TestDirectory.ProductClientId + "\",\"exp\":" + DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() + "}";
        var unsigned = $"{Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}")}.{Encode(payload)}.";

        var response = await ClientWith(unsigned).GetAsync("/auth/me");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task TokenOfADisabledPerson_StopsAtOnce_EvenWhileItIsStillValid()
    {
        var client = ClientWith(_directory.IssueToken("oid-ada", groups: [DevelopersGroup]));
        var me = await client.GetFromJsonAsync<CurrentPrincipal>("/auth/me");

        await Factory.Services.GetRequiredService<PrincipalDirectory>().SetEnabledAsync(me!.PrincipalId, false);

        Assert.That((await client.GetAsync("/auth/me")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(
            (await ClientWith(_directory.IssueToken("oid-ada", groups: [DevelopersGroup])).GetAsync("/auth/me")).StatusCode,
            Is.EqualTo(HttpStatusCode.Unauthorized), "A fresh token does not re-enable a disabled account.");
    }

    [Test]
    public async Task AccessToken_CannotMintACoreBearer_NorStepUp()
    {
        var client = ClientWith(_directory.IssueToken("oid-ada", groups: [DevelopersGroup]));

        var minted = await client.PostAsync("/auth/token", null);

        Assert.That(minted.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized),
            "A Core bearer is minted from an interactive session only — a directory token outlives nothing.");
    }

    [Test]
    public async Task ApiKeysAndMcp_KeepWorking_AlongsideAccessTokens()
    {
        Assert.That((await CreateClient().GetAsync("/api/runs")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await ClientWith("not-a-key-and-not-a-jwt").GetAsync("/api/runs")).StatusCode,
            Is.EqualTo(HttpStatusCode.Unauthorized));

        var mcp = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list" }),
        };
        mcp.Headers.Accept.ParseAdd("application/json");
        mcp.Headers.Accept.ParseAdd("text/event-stream");
        var listed = await ClientWith(_directory.IssueToken("oid-ada", groups: [DevelopersGroup])).SendAsync(mcp);
        Assert.That(listed.StatusCode, Is.EqualTo(HttpStatusCode.OK), "The MCP surface takes the same credential.");
    }

    // ------------------------------------------------------------------ helpers

    private HttpClient ClientWith(string bearer)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client;
    }

    private ICoreClient CoreAs(string accessToken) => new CoreClient(ClientWith(accessToken));

    private ICoreClient CoreAsAdmin() => new CoreClient(CreateClient());

    /// <summary>The product's own service principal — an API key, as it calls for itself.</summary>
    private async Task<(ICoreClient Client, Guid PrincipalId)> ProductAsync()
    {
        var directory = Factory.Services.GetRequiredService<PrincipalDirectory>();
        var (principal, apiKey) = await directory.CreateApiKeyPrincipalAsync($"product-{Guid.NewGuid():N}");
        await directory.AssignRoleAsync(principal.Id, BuiltInRoles.User);
        return (new CoreClient(ClientWith(apiKey)), principal.Id);
    }

    private async Task<Guid> SignInInteractivelyAsync(string subject, string groups)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/auth/callback?returnUrl=/auth/me");
        request.Headers.Add("X-Test-Sub", subject);
        request.Headers.Add("X-Test-Name", "Ada Lovelace");
        request.Headers.Add("X-Test-Groups", groups);
        var me = await (await Factory.CreateClient().SendAsync(request)).Content.ReadFromJsonAsync<CurrentPrincipal>();
        return me!.PrincipalId;
    }

    private sealed class StubTokenExchange : IDelegatedTokenExchange
    {
        public List<(string Token, string Resource)> Exchanged { get; } = [];

        public Task<string?> ExchangeAsync(string userAccessToken, string resource, CancellationToken ct = default)
        {
            Exchanged.Add((userAccessToken, resource));
            return Task.FromResult<string?>("exchanged-token");
        }
    }
}

/// <summary>
/// Where the app registration emits the groups claim in access tokens
/// (<c>Oidc:Api:TokensCarryGroups</c>), a token without one means the person is in no group.
/// </summary>
[TestFixture]
[Category("Component")]
public sealed class AccessTokenGroupsClaimTests : CoreApiComponentTestBase
{
    private TestDirectory _directory = null!;

    protected override void ConfigureHost(IWebHostBuilder builder)
    {
        _directory = new TestDirectory();
        _directory.Configure(builder);
        builder.UseSetting("Oidc:Api:TokensCarryGroups", "true");
    }

    [TearDown]
    public void DisposeDirectory() => _directory.Dispose();

    [Test]
    public async Task TokenWithoutGroups_MeansNoGroups_AndRevokesTheRolesTheyGranted()
    {
        await Factory.Services.GetRequiredService<GroupMappingDirectory>()
            .CreateAsync("entra", "group-developers", BuiltInRoles.User);
        var before = await MeAsync(_directory.IssueToken("oid-ada", groups: ["group-developers"]));
        Assert.That(before.Roles, Does.Contain(BuiltInRoles.User));

        var after = await MeAsync(_directory.IssueToken("oid-ada", groups: null));

        Assert.Multiple(() =>
        {
            Assert.That(after.PrincipalId, Is.EqualTo(before.PrincipalId));
            Assert.That(after.Roles, Is.Empty);
        });
    }

    private async Task<CurrentPrincipal> MeAsync(string token)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (await client.GetFromJsonAsync<CurrentPrincipal>("/auth/me"))!;
    }
}

/// <summary>Without <c>Oidc:Api</c> a directory token is no credential, and a half-configured one refuses to start.</summary>
[TestFixture]
[Category("Component")]
public sealed class AccessTokenDisabledTests : CoreApiComponentTestBase
{
    [Test]
    public async Task ValidLookingToken_IsNotACredential_WhenTheSchemeIsOff()
    {
        using var directory = new TestDirectory();
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", directory.IssueToken("oid-ada"));

        Assert.That((await client.GetAsync("/auth/me")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public void EnabledWithoutAnAuthority_RefusesToStart()
    {
        using var factory = Factory.WithWebHostBuilder(builder => builder.UseSetting("Oidc:Api:Enabled", "true"));

        var failure = Assert.Catch(() => _ = factory.Server);

        Assert.That(failure!.ToString(), Does.Contain("Oidc:Authority"));
    }
}

/// <summary>
/// Every way a person identified by their directory token comes to hold roles and access: roles
/// mapped from their directory groups (each built-in role), roles assigned to them directly,
/// roles of the platform groups they are a member of, per-workflow-type access lists — and all of
/// it given in advance to a person registered by their directory subject before they first arrive.
/// </summary>
[TestFixture]
[Category("Component")]
public sealed class AccessTokenRolesTests : CoreApiComponentTestBase
{
    private TestDirectory _directory = null!;

    protected override void ConfigureHost(IWebHostBuilder builder)
    {
        _directory = new TestDirectory();
        _directory.Configure(builder);
    }

    [TearDown]
    public void DisposeDirectory() => _directory.Dispose();

    [TestCase(BuiltInRoles.Administrator)]
    [TestCase(BuiltInRoles.Operator)]
    [TestCase(BuiltInRoles.User)]
    [TestCase(BuiltInRoles.Auditor)]
    public async Task EveryBuiltInRole_CanComeFromADirectoryGroup(string role)
    {
        await Admin().CreateGroupMappingAsync(new CreateGroupMappingRequest("entra", "group-x", role));

        var me = await As(_directory.IssueToken("oid-ada", groups: ["group-x"])).GetCurrentPrincipalAsync();

        Assert.Multiple(() =>
        {
            Assert.That(me.Roles, Is.EqualTo(new[] { role }));
            Assert.That(me.Permissions, Is.EquivalentTo(BuiltInRoles.PermissionsOf(role)),
                "The role's whole permission set applies to the token's principal.");
        });
    }

    [Test]
    public async Task WithADefaultRoleForEveryone_ANewPersonWorksFromTheirFirstCall_WithNoAdministratorInvolved()
    {
        await RegisterActiveTypeAsync(CreateClient(), "wt",
            "docker://img@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await OpenDefaultResourceAccessAsync();
        // The one-time setup: everyone the directory signs in is a User.
        await Admin().CreateGroupMappingAsync(
            new CreateGroupMappingRequest("entra", GroupMappingClaims.Everyone, BuiltInRoles.User));

        // A person nobody has heard of, in no group, with a token that carries no groups claim.
        var newcomer = As(_directory.IssueToken("oid-new", name: "New Person"));
        var me = await newcomer.GetCurrentPrincipalAsync();
        var accepted = await newcomer.RunAsync(new RunRequest("wt"));

        Assert.Multiple(() =>
        {
            Assert.That(me.Roles, Is.EqualTo(new[] { BuiltInRoles.User }));
            Assert.That(accepted.RunId, Is.Not.EqualTo(Guid.Empty), "They start a run at once.");
        });
        var listed = await Admin().GetPrincipalAsync(me.PrincipalId);
        Assert.That(listed!.Roles.Single().Source, Is.EqualTo("GroupMapping"));
    }

    [Test]
    public async Task TheDefaultRole_GoesAwayWithItsMapping_AtThePersonsNextToken()
    {
        var admin = Admin();
        var mapping = await admin.CreateGroupMappingAsync(
            new CreateGroupMappingRequest("entra", GroupMappingClaims.Everyone, BuiltInRoles.User));
        var before = await As(_directory.IssueToken("oid-new", groups: [])).GetCurrentPrincipalAsync();

        await admin.RemoveGroupMappingAsync(mapping.Id);
        // Mappings are applied when a token is first seen — like a sign-in — so it is the person's
        // NEXT token (within the hour a token lasts) that carries the change.
        var after = await As(_directory.IssueToken("oid-new", groups: [], lifetime: TimeSpan.FromMinutes(45)))
            .GetCurrentPrincipalAsync();

        Assert.Multiple(() =>
        {
            Assert.That(before.Roles, Is.EqualTo(new[] { BuiltInRoles.User }));
            Assert.That(after.Roles, Is.Empty);
        });
    }

    [Test]
    public void Everyone_CannotBeMappedToAdministrator()
    {
        var refused = Assert.ThrowsAsync<CoreApiException>(() => Admin().CreateGroupMappingAsync(
            new CreateGroupMappingRequest("entra", GroupMappingClaims.Everyone, BuiltInRoles.Administrator)));

        Assert.That(refused!.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task SeveralDirectoryGroups_GiveTheUnionOfTheirRoles()
    {
        var admin = Admin();
        await admin.CreateGroupMappingAsync(new CreateGroupMappingRequest("entra", "group-users", BuiltInRoles.User));
        await admin.CreateGroupMappingAsync(new CreateGroupMappingRequest("entra", "group-audit", BuiltInRoles.Auditor));

        var me = await As(_directory.IssueToken("oid-ada", groups: ["group-users", "group-audit", "group-unmapped"]))
            .GetCurrentPrincipalAsync();

        Assert.That(me.Roles, Is.EquivalentTo(new[] { BuiltInRoles.User, BuiltInRoles.Auditor }));
    }

    [Test]
    public async Task ARoleAssignedToThePersonDirectly_IsHeld_AndSurvivesWhateverTheirGroupsBecome()
    {
        var admin = Admin();
        await admin.CreateGroupMappingAsync(new CreateGroupMappingRequest("entra", "group-users", BuiltInRoles.User));
        var first = await As(_directory.IssueToken("oid-ada", groups: ["group-users"])).GetCurrentPrincipalAsync();

        await admin.AssignPrincipalRoleAsync(first.PrincipalId, new AssignRoleRequest(BuiltInRoles.Operator));
        var withBoth = await As(_directory.IssueToken("oid-ada", groups: ["group-users"])).GetCurrentPrincipalAsync();
        var afterLeavingTheGroup = await As(_directory.IssueToken("oid-ada", groups: ["group-other"])).GetCurrentPrincipalAsync();

        Assert.Multiple(() =>
        {
            Assert.That(withBoth.Roles, Is.EquivalentTo(new[] { BuiltInRoles.User, BuiltInRoles.Operator }));
            Assert.That(afterLeavingTheGroup.Roles, Is.EqualTo(new[] { BuiltInRoles.Operator }),
                "Leaving a directory group takes only the role that group gave.");
        });
        var listed = await admin.GetPrincipalAsync(first.PrincipalId);
        Assert.That(listed!.ExternalSubject, Is.EqualTo("entra|oid-ada"), "Administrators see who the principal is in the directory.");
    }

    [Test]
    public async Task APersonRegisteredInAdvance_ArrivesWithTheirRolesMembershipsAndGrants()
    {
        var admin = Admin();
        // Before Ada ever signs in: register her by her directory object id and prepare everything.
        var registered = await admin.CreateExternalPrincipalAsync(new CreateExternalPrincipalRequest("oid-ada", "Ada (invited)"));
        await admin.AssignPrincipalRoleAsync(registered.Id, new AssignRoleRequest(BuiltInRoles.User));
        var team = await admin.CreateGroupAsync(new CreateGroupRequest("team-a"));
        await admin.AddGroupMemberAsync(team.Id, new AddGroupMemberRequest(registered.Id));
        await admin.AssignGroupRoleAsync(team.Id, new AssignGroupRoleRequest(BuiltInRoles.Auditor));
        var connector = await admin.CreateConnectorAsync(new CreateConnector(
            "team repositories", "repository-provider", new Dictionary<string, string>()));
        await admin.SetConnectorGrantsAsync(connector.Id, new SetConnectorGrants(
            [new AccessGrant(AccessGrantKind.Group, team.Id.ToString())]));

        var ada = As(_directory.IssueToken("oid-ada", name: "Ada Lovelace"));
        var me = await ada.GetCurrentPrincipalAsync();

        Assert.Multiple(() =>
        {
            Assert.That(me.PrincipalId, Is.EqualTo(registered.Id), "Her first token resolves to the registered principal.");
            Assert.That(me.Roles, Is.EquivalentTo(new[] { BuiltInRoles.User, BuiltInRoles.Auditor }),
                "Her direct role and her platform group's role.");
            Assert.That(me.DisplayName, Is.EqualTo("Ada Lovelace"), "The directory's name replaces the placeholder.");
        });
        Assert.That((await ada.QueryConnectorsAsync(new ConnectorQuery("repository-provider"))).Items.Select(c => c.Id),
            Is.EqualTo(new[] { connector.Id }), "The connector granted to her platform group is hers to use.");
        Assert.That((await admin.CreateExternalPrincipalAsync(new CreateExternalPrincipalRequest("oid-ada", "again"))).Id,
            Is.EqualTo(registered.Id), "Registering a known person again changes nothing.");
    }

    [Test]
    public async Task RegisteringPeople_NeedsPrincipalAdministration()
    {
        await Admin().CreateGroupMappingAsync(new CreateGroupMappingRequest("entra", "group-users", BuiltInRoles.User));

        var refused = Assert.ThrowsAsync<CoreApiException>(() =>
            As(_directory.IssueToken("oid-ada", groups: ["group-users"]))
                .CreateExternalPrincipalAsync(new CreateExternalPrincipalRequest("oid-eve", "Eve")));

        Assert.That(refused!.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task APersonWithoutAnyRole_Authenticates_ButMayDoNothing()
    {
        await RegisterActiveTypeAsync(CreateClient(), "wt",
            "docker://img@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        var nobody = As(_directory.IssueToken("oid-new"));

        var me = await nobody.GetCurrentPrincipalAsync();
        var refused = Assert.ThrowsAsync<CoreApiException>(() => nobody.RunAsync(new RunRequest("wt")));

        Assert.Multiple(() =>
        {
            Assert.That(me.Roles, Is.Empty);
            Assert.That(refused!.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        });
    }

    [Test]
    public async Task AWorkflowTypesAccessList_AdmitsThePersonOrTheirGroup_AndNobodyElse()
    {
        var admin = Admin();
        await RegisterActiveTypeAsync(CreateClient(), "wt",
            "docker://img@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await admin.CreateGroupMappingAsync(new CreateGroupMappingRequest("entra", "group-users", BuiltInRoles.User));
        var ada = As(_directory.IssueToken("oid-ada", groups: ["group-users"]));
        var bob = As(_directory.IssueToken("oid-bob", name: "Bob", groups: ["group-users"]));
        var cy = As(_directory.IssueToken("oid-cy", name: "Cy", groups: ["group-users"]));
        var adaId = (await ada.GetCurrentPrincipalAsync()).PrincipalId;
        var bobId = (await bob.GetCurrentPrincipalAsync()).PrincipalId;
        await cy.GetCurrentPrincipalAsync();
        var team = await admin.CreateGroupAsync(new CreateGroupRequest("team-b"));
        await admin.AddGroupMemberAsync(team.Id, new AddGroupMemberRequest(bobId));

        // The type's trigger list names Ada herself and Bob's platform group — all three are Users.
        await admin.GrantWorkflowTypeAccessAsync("wt",
            new WorkflowTypeAccessChange(PermissionActions.WorkflowTrigger, PrincipalId: adaId));
        await admin.GrantWorkflowTypeAccessAsync("wt",
            new WorkflowTypeAccessChange(PermissionActions.WorkflowTrigger, GroupId: team.Id));

        Assert.That((await ada.RunAsync(new RunRequest("wt"))).RunId, Is.Not.EqualTo(Guid.Empty));
        Assert.That((await bob.RunAsync(new RunRequest("wt"))).RunId, Is.Not.EqualTo(Guid.Empty));
        var refused = Assert.ThrowsAsync<CoreApiException>(() => cy.RunAsync(new RunRequest("wt")));
        Assert.That(refused!.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    private ICoreClient As(string accessToken)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return new CoreClient(client);
    }

    private ICoreClient Admin() => new CoreClient(CreateClient());
}

/// <summary>
/// The Core reads the directory's published metadata itself: the key set is parsed for real, and a
/// token signed with a key the Core has not seen makes it fetch the keys again — a rollover needs
/// no restart — while a key the directory never published stays refused.
/// </summary>
[TestFixture]
[Category("Component")]
public sealed class AccessTokenPublishedKeysTests : CoreApiComponentTestBase
{
    private TestDirectory _directory = null!;

    protected override void ConfigureHost(IWebHostBuilder builder)
    {
        _directory = new TestDirectory();
        _directory.ConfigurePublished(builder);
    }

    [TearDown]
    public void DisposeDirectory() => _directory.Dispose();

    [Test]
    public async Task TokensAreValidatedAgainstThePublishedKeys_FetchedOnceForManyRequests()
    {
        var first = await StatusAsync(_directory.IssueToken("oid-ada"));
        var fetchesAfterFirst = _directory.MetadataFetches;
        var second = await StatusAsync(_directory.IssueToken("oid-bob", name: "Bob"));
        var forged = await StatusAsync(_directory.IssueToken("oid-ada", signedByAnotherKey: true));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(second, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(forged, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(fetchesAfterFirst, Is.EqualTo(2), "The discovery document and the key set.");
        });
    }

    [Test]
    public async Task AfterTheDirectoryRollsItsKey_NewTokensAreAccepted_WithoutARestart()
    {
        Assert.That(await StatusAsync(_directory.IssueToken("oid-ada")), Is.EqualTo(HttpStatusCode.OK));

        _directory.RollSigningKey();
        var rolled = _directory.IssueToken("oid-bob", name: "Bob");

        // The refresh an unknown key triggers is rate-limited and may complete after the request
        // that triggered it — the token is accepted within moments, not necessarily at once.
        var status = HttpStatusCode.Unauthorized;
        for (var attempt = 0; attempt < 40 && status != HttpStatusCode.OK; attempt++)
        {
            status = await StatusAsync(rolled);
            if (status != HttpStatusCode.OK)
                await Task.Delay(250);
        }

        Assert.That(status, Is.EqualTo(HttpStatusCode.OK));
    }

    private async Task<HttpStatusCode> StatusAsync(string token)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (await client.GetAsync("/auth/me")).StatusCode;
    }
}
