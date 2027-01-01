using System.Security.Claims;
using TeamsGateway.Gateway.Auth;

namespace TeamsGateway.Gateway.UnitTests;

public class AuthTests
{
    // With an Issuer but no Audience, JWTs of other Access apps in the same team would be accepted too: better not to start
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void Cloudflare_issuer_without_audience_is_rejected(string? audience)
    {
        var settings = new CloudflareAccessSettings { Issuer = "https://team.cloudflareaccess.com", Audience = audience };

        Assert.Throws<InvalidOperationException>(() => CloudflareAccess.EnsureValid(settings));
    }

    // No Issuer = this kind of identity isn't accepted, whatever the other fields say; it is only configured with both Issuer and Audience
    [Fact]
    public void Cloudflare_settings_disabled_or_complete_are_accepted()
    {
        CloudflareAccess.EnsureValid(null);
        CloudflareAccess.EnsureValid(new CloudflareAccessSettings());
        CloudflareAccess.EnsureValid(new CloudflareAccessSettings { Issuer = "https://team.cloudflareaccess.com", Audience = "aud" });
    }

    // A role that comes from the scheme itself (an API key's api) needs no list: once the list is in the DB, requests that only need api won't cost a query either
    [Fact]
    public async Task Role_from_the_scheme_does_not_touch_the_directory()
    {
        var directory = new CountingDirectory();
        var user = User(directory, new Claim(ClaimTypes.Role, GatewayRoles.Api), new Claim("email", "owner@example.com"));

        Assert.True(await user.IsInRoleAsync(GatewayRoles.Api));
        Assert.Equal(0, directory.Calls);
    }

    // The list is only consulted for an identity known by its email, once per request
    [Fact]
    public async Task Email_identity_asks_the_directory_once_per_request()
    {
        var directory = new CountingDirectory(admins: "owner@example.com");
        var user = User(directory, new Claim("email", "owner@example.com"));

        Assert.True(await user.IsInRoleAsync(GatewayRoles.Admin));
        Assert.False(await user.IsInRoleAsync(GatewayRoles.Api));
        Assert.Equal(1, directory.Calls);
    }

    // Neither an email nor a role (such as a service token's JWT): no role at all, and no lookup
    [Fact]
    public async Task Identity_without_email_or_role_has_no_roles()
    {
        var directory = new CountingDirectory();
        var user = User(directory, new Claim("sub", "service-token"));

        Assert.False(await user.IsInRoleAsync(GatewayRoles.Admin));
        Assert.Equal(0, directory.Calls);
    }

    // A new authentication method that forgets to say which chats it may reach must not work, rather than see everything
    [Fact]
    public void Identity_that_does_not_say_which_chats_can_access_none()
    {
        var access = ChatAccess.Of(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, GatewayRoles.Api)], "test")));

        Assert.True(access.Restricted);
        Assert.False(access.Allows("19:a@thread.v2"));
        Assert.Empty(access.Narrow(null)!);
    }

    [Fact]
    public void Chat_access_follows_the_list_the_key_was_created_with()
    {
        var (all, one, none) = (Access(null), Access(["19:a@thread.v2"]), Access([]));

        Assert.False(all.Restricted);
        Assert.Null(all.Narrow(null));
        Assert.Equal(["19:b@thread.v2"], all.Narrow(["19:b@thread.v2"])!);
        Assert.Equal(["19:a@thread.v2"], one.Narrow(null)!);
        Assert.Equal(["19:a@thread.v2"], one.Narrow(["19:a@thread.v2", "19:b@thread.v2"])!);
        Assert.False(none.Allows("19:a@thread.v2"));
    }

    private static ChatAccess Access(string[]? chats) => ChatAccess.Of(new ClaimsPrincipal(new ClaimsIdentity(ChatAccess.ClaimsFor(chats), "test")));

    private static CurrentUser User(IRoleDirectory directory, params Claim[] claims)
    {
        var user = new CurrentUser(directory);
        user.Set(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), TestContext.Current.CancellationToken);
        return user;
    }

    private sealed class CountingDirectory(params string[] admins) : IRoleDirectory
    {
        public int Calls { get; private set; }

        public ValueTask<IReadOnlySet<string>> GetRolesAsync(string email, CancellationToken ct)
        {
            Calls++;
            IReadOnlySet<string> roles = admins.Contains(email) ? new HashSet<string> { GatewayRoles.Admin } : new HashSet<string>();
            return ValueTask.FromResult(roles);
        }
    }
}
