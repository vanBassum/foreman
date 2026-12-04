using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Foreman.Api.Auth;
using Foreman.Api.Data;

namespace Foreman.Api.Tests;

public sealed class DevLoginTests
{
    [Fact]
    public void Dev_login_outside_development_stops_the_api_from_starting()
    {
        using var factory = new ForemanApiFactory(new Dictionary<string, string> { ["Auth:DevLogin:Enabled"] = "true" });

        var error = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
        Assert.Contains("Auth:DevLogin:Enabled", error.Message);
    }

    [Fact]
    public async Task Dev_login_in_development_signs_in_the_test_user_as_bootstrap_admin()
    {
        using var factory = new ForemanApiFactory(new Dictionary<string, string>
        {
            ["environment"] = "Development",
            ["Auth:PublicOrigin"] = "http://localhost:5177",
            ["Auth:BootstrapAdminEmail"] = "dev@foreman.localhost",
            ["Auth:DevLogin:Enabled"] = "true",
        });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/auth/login?returnUrl=%2Fprojects");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/projects", response.Headers.Location?.OriginalString);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("foreman-session="));

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
        var user = await db.Users.Include(u => u.Logins).SingleAsync();
        Assert.Equal("dev@foreman.localhost", user.Email);
        Assert.True(user.IsAdmin);
        Assert.Equal(DevLogin.Issuer, Assert.Single(user.Logins).Issuer);
        Assert.Equal(1, await db.Sessions.CountAsync());
    }
}
