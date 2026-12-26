using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using TixHub.Api.Data;
using TixHub.Api.Services;

namespace TixHub.Api.Endpoints;

public static class Common
{
    public static Guid Id(this ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub"), out var id)
            ? id : Guid.Empty;

    public static IResult ToResult(this Result o) => Results.Json(o.Body, statusCode: o.Status);

    public static IResult Error(int status, string message) => Results.Json(new { message }, statusCode: status);
}

public static class Startup
{
    public static async Task InitialiseAsync(WebApplication app)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var scope = app.Services.CreateScope();
                var sp = scope.ServiceProvider;
                await sp.GetRequiredService<AppDb>().Database.EnsureCreatedAsync();

                var roles = sp.GetRequiredService<RoleManager<IdentityRole>>();
                foreach (var role in new[] { "Admin", "Organizer", "GateStaff" })
                    if (!await roles.RoleExistsAsync(role)) await roles.CreateAsync(new IdentityRole(role));

                var users = sp.GetRequiredService<UserManager<IdentityUser>>();
                var email = app.Configuration["Admin:Email"]!;
                var admin = await users.FindByEmailAsync(email);
                if (admin is null)
                {
                    admin = new IdentityUser { UserName = email, Email = email };
                    var created = await users.CreateAsync(admin, app.Configuration["Admin:Password"]!);
                    if (!created.Succeeded)
                        throw new InvalidOperationException(string.Join("; ", created.Errors.Select(e => e.Description)));
                }
                if (!await users.IsInRoleAsync(admin, "Admin")) await users.AddToRoleAsync(admin, "Admin");
                return;
            }
            catch (Exception ex) when (attempt < 30)
            {
                app.Logger.LogWarning("Database not ready ({Message}); retrying", ex.Message);
                await Task.Delay(2000);
            }
        }
    }
}
