using System.Security.Claims;
using Foreman.Api.Data;

namespace Foreman.Api.Auth;

/// <summary>
/// The claims of a signed-in Foreman user. The principal is rebuilt from the
/// database on every request (see <see cref="DbTicketStore"/>), so a role
/// change or a block takes effect on the next request.
/// </summary>
public static class ForemanClaims
{
    public const string UserId = "sub";
    public const string Name = "name";
    public const string Email = "email";
    public const string Role = "role";
    public const string AdminRole = "admin";

    public static ClaimsPrincipal CreatePrincipal(User user, string authenticationType)
    {
        var claims = new List<Claim>
        {
            new(UserId, user.Id.ToString()),
            new(Email, user.Email),
            new(Name, user.DisplayName ?? user.Email),
        };
        if (user.IsAdmin) claims.Add(new Claim(Role, AdminRole));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType, Name, Role));
    }

    public static Guid? GetUserId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(UserId), out var id) ? id : null;
}
