using Auxilia.Core.Api.Auth;

namespace Auxilia.Core.Api.Tests.UnitTests;

[TestFixture]
[Category("Unit")]
public sealed class AccessTokenAuthenticatorTests
{
    [TestCase("eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJhIn0.c2ln", true)]
    [TestCase("eyJhbGciOiJub25lIn0.eyJzdWIiOiJhIn0.", true, Description = "shaped like one — refused by validation, not by shape")]
    [TestCase("aux-test-key-0123456789abcdef", false)]
    [TestCase("auxu_abc.def.ghi", false, Description = "a Core-minted bearer is not a directory token")]
    [TestCase("eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJhIn0", false)]
    [TestCase("eyJ.a.b.c", false)]
    [TestCase("", false)]
    public void OnlyAThreeSegmentJwt_IsTakenForAnAccessToken(string bearer, bool expected)
        => Assert.That(AccessTokenAuthenticator.LooksLikeJwt(bearer), Is.EqualTo(expected));

    [Test]
    public void TheAcceptedAudiences_DefaultToTheAppsOwnId_InBothForms()
    {
        var settings = new OidcSettings { ClientId = "app-id" };

        Assert.That(AccessTokenAuthenticator.AudiencesOf(settings), Is.EqualTo(new[] { "app-id", "api://app-id" }));
    }

    [Test]
    public void ConfiguredAudiences_ReplaceTheDefault_AndBlankEntriesAreIgnored()
    {
        var settings = new OidcSettings { ClientId = "app-id" };
        settings.Api.Audiences.Add("");
        settings.Api.Audiences.Add("api://custom");

        Assert.That(AccessTokenAuthenticator.AudiencesOf(settings), Is.EqualTo(new[] { "api://custom" }));
    }

    [Test]
    public void WithoutAnAudienceOrAnAppId_NothingIsAccepted()
        => Assert.That(AccessTokenAuthenticator.AudiencesOf(new OidcSettings()), Is.Empty);
}
