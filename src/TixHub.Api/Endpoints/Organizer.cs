using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TixHub.Api.Data;
using TixHub.Api.Services;

namespace TixHub.Api.Endpoints;

public record StaffRequest(string Email);

public static class OrganizerEndpoints
{
    public static void MapOrganizer(this WebApplication app)
    {
        var organizer = app.MapGroup("/api/events/{eventId:guid}").RequireAuthorization("Organizer");

        organizer.MapPost("/staff", async (Guid eventId, StaffRequest r, AppDb db, UserManager<IdentityUser> users, ClaimsPrincipal user) =>
        {
            if (await CatalogEndpoints.OwnAsync(db, eventId, user) is null) return Common.Error(404, "Event not found.");
            var staff = await users.FindByEmailAsync(r.Email);
            if (staff is null || !await users.IsInRoleAsync(staff, "GateStaff"))
                return Common.Error(400, "That user does not have the GateStaff role.");
            var staffId = Guid.Parse(staff.Id);
            if (!await db.GateAssignments.AnyAsync(a => a.EventId == eventId && a.UserId == staffId))
            {
                db.GateAssignments.Add(new GateAssignment { EventId = eventId, UserId = staffId });
                await db.SaveChangesAsync();
            }
            return Results.NoContent();
        });

        organizer.MapPost("/cancel", async (Guid eventId, BookingService booking, ClaimsPrincipal user, HttpContext http) =>
            (await booking.CancelEventAsync(eventId, user.Id(), http.TraceIdentifier)).ToResult());

        organizer.MapGet("/cancellation", async (Guid eventId, AppDb db, ClaimsPrincipal user) =>
        {
            var ev = await CatalogEndpoints.OwnAsync(db, eventId, user);
            if (ev is null || ev.Status != EventStatus.Cancelled) return Common.Error(404, "Cancelled event not found.");
            var emails = db.Messages.Where(m => m.Id.StartsWith($"eventcancel:{eventId.ToString("N")}:"));
            var refunds = await db.Payments.AsNoTracking()
                .Where(p => p.EventId == eventId && p.Kind == PaymentKind.Refund).ToListAsync();
            return Results.Ok(new
            {
                refunded = refunds.Count(p => p.Status == PaymentStatus.Succeeded),
                refundsPending = refunds.Count(p => p.Status == PaymentStatus.Pending),
                refundsFailed = refunds.Where(p => p.Status == PaymentStatus.Failed).Select(p => new { p.OrderId, p.Amount }),
                cancelledOrders = await db.Orders.CountAsync(o => o.EventId == eventId && o.Status == OrderStatus.Cancelled),
                emailsSent = await emails.CountAsync(m => m.SentAt != null),
                emailsPending = await emails.CountAsync(m => m.SentAt == null)
            });
        });

        organizer.MapPost("/cancellation/retry", async (Guid eventId, AppDb db, ClaimsPrincipal user) =>
        {
            if (await CatalogEndpoints.OwnAsync(db, eventId, user) is null) return Common.Error(404, "Event not found.");
            var now = DateTimeOffset.UtcNow;
            var retried = await db.Payments
                .Where(p => p.EventId == eventId && p.Kind == PaymentKind.Refund && p.Status == PaymentStatus.Failed)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, PaymentStatus.Pending)
                    .SetProperty(p => p.Attempts, 0).SetProperty(p => p.NextTryAt, now));
            return Results.Ok(new { retried });
        });

        organizer.MapGet("/dashboard", async (Guid eventId, AppDb db, ClaimsPrincipal user) =>
        {
            if (await CatalogEndpoints.OwnAsync(db, eventId, user) is null) return Common.Error(404, "Event not found.");
            var sold = await (
                from s in db.OrderSeats
                join o in db.Orders on s.OrderId equals o.Id
                where o.EventId == eventId && o.Status == OrderStatus.Confirmed
                select new { s.CategoryName, s.Price, o.ConfirmedAt }).ToListAsync();
            return Results.Ok(new
            {
                byCategory = sold.GroupBy(x => x.CategoryName)
                    .Select(g => new { category = g.Key, tickets = g.Count(), revenue = g.Sum(x => x.Price) }),
                perDay = sold.GroupBy(x => x.ConfirmedAt!.Value.UtcDateTime.Date).OrderBy(g => g.Key)
                    .Select(g => new { day = g.Key.ToString("yyyy-MM-dd"), tickets = g.Count(), revenue = g.Sum(x => x.Price) })
            });
        });

        app.MapGet("/api/sim/payments", async (AppDb db) =>
            Results.Ok(await db.GatewayRecords.OrderByDescending(x => x.At).Take(1000).ToListAsync()))
            .RequireAuthorization("Admin");

        app.MapGet("/api/sim/messages", async (AppDb db) =>
            Results.Ok(await db.SentRecords.OrderByDescending(x => x.At).Take(1000).ToListAsync()))
            .RequireAuthorization("Admin");
    }
}
