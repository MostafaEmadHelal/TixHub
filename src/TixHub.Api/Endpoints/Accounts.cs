using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;

namespace TixHub.Api.Endpoints;

public record Credentials(string Email, string Password);

public static class AccountEndpoints
{
    public static void MapAccounts(this WebApplication app)
    {
        app.MapPost("/api/auth/register", async (Credentials r, UserManager<IdentityUser> users) =>
        {
            var user = new IdentityUser { UserName = r.Email, Email = r.Email };
            var result = await users.CreateAsync(user, r.Password);
            return result.Succeeded
                ? Results.Json(new { userId = user.Id }, statusCode: 201)
                : Results.BadRequest(result.Errors);
        });

        app.MapPost("/api/auth/login", async (Credentials r, UserManager<IdentityUser> users, IConfiguration config) =>
        {
            var user = await users.FindByEmailAsync(r.Email);
            if (user is null || !await users.CheckPasswordAsync(user, r.Password))
                return Common.Error(401, "Wrong email or password.");

            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user.Id) };
            claims.AddRange((await users.GetRolesAsync(user)).Select(role => new Claim(ClaimTypes.Role, role)));
            var signing = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Jwt:Key"]!)), SecurityAlgorithms.HmacSha256);
            var token = new JwtSecurityToken(config["Jwt:Issuer"], config["Jwt:Audience"], claims,
                expires: DateTime.UtcNow.AddHours(8), signingCredentials: signing);
            return Results.Ok(new { token = new JwtSecurityTokenHandler().WriteToken(token) });
        });

        app.MapPut("/api/admin/users/{email}/roles/{role}", async (string email, string role, UserManager<IdentityUser> users) =>
        {
            if (role is not ("Organizer" or "GateStaff")) return Common.Error(400, "Role must be Organizer or GateStaff.");
            var user = await users.FindByEmailAsync(email);
            if (user is null) return Common.Error(404, "User not found.");
            if (!await users.IsInRoleAsync(user, role)) await users.AddToRoleAsync(user, role);
            return Results.Ok(new { email, role, note = "Sign in again to use the new role." });
        }).RequireAuthorization("Admin");
    }
}
