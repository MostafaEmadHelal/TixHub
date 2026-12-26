using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using TixHub.Api.Data;
using TixHub.Api.Services;

namespace TixHub.Api.Endpoints;

public record ReserveRequest(List<Guid> SeatIds);
public record WaitlistRequest(int SeatCount);

public static class OrderEndpoints
{
    public static void MapOrders(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapPost("/events/{eventId:guid}/reservations", async (Guid eventId, ReserveRequest r, BookingService booking, ClaimsPrincipal user) =>
            (await booking.ReserveAsync(eventId, user.Id(), r.SeatIds)).ToResult());

        api.MapPost("/orders/{orderId:guid}/pay", async (Guid orderId, PaymentService payments, ClaimsPrincipal user, HttpContext http) =>
            (await payments.PayAsync(orderId, user.Id(), http.TraceIdentifier)).ToResult());

        api.MapPost("/orders/{orderId:guid}/cancel", async (Guid orderId, BookingService booking, ClaimsPrincipal user, HttpContext http) =>
            (await booking.CancelAsync(orderId, user.Id(), http.TraceIdentifier)).ToResult());

        api.MapGet("/orders/mine", async (AppDb db, ClaimsPrincipal user) =>
        {
            var me = user.Id();
            var orders = await db.Orders.AsNoTracking().Where(o => o.CustomerId == me)
                .OrderByDescending(o => o.CreatedAt).ToListAsync();
            return Results.Ok(orders.Select(o => new
            {
                o.Id, o.EventId, o.Status, o.Total, o.ExpiresAt,
                secondsLeft = o.Status == OrderStatus.Pending
                    ? Math.Max(0, (int)(o.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds) : 0
            }));
        });

        api.MapGet("/orders/{orderId:guid}/tickets", async (Guid orderId, AppDb db, ClaimsPrincipal user) =>
        {
            if (!await OwnsAsync(db, orderId, user.Id())) return Common.Error(404, "Order not found.");
            var tickets = await TicketDocuments.TicketsAsync(db, orderId);
            var status = await db.Orders.Where(o => o.Id == orderId).Select(o => o.Status).FirstAsync();
            return Results.Ok(tickets.Select(t => new
            {
                t.Ticket.Id, t.Ticket.Code, t.Seat, t.Ticket.CategoryName, t.Ticket.Price,
                valid = status == OrderStatus.Confirmed, qr = $"/api/tickets/{t.Ticket.Id}/qr"
            }));
        });

        api.MapGet("/tickets/{ticketId:guid}/qr", async (Guid ticketId, AppDb db, ClaimsPrincipal user) =>
        {
            var me = user.Id();
            var code = await db.OrderSeats
                .Where(t => t.Id == ticketId && db.Orders.Any(o => o.Id == t.OrderId && o.CustomerId == me))
                .Select(t => t.Code).FirstOrDefaultAsync();
            return code is null ? Common.Error(404, "Ticket not found.") : Results.File(TicketDocuments.QrPng(code), "image/png");
        });

        api.MapGet("/orders/{orderId:guid}/pdf", async (Guid orderId, AppDb db, ClaimsPrincipal user) =>
        {
            if (!await OwnsAsync(db, orderId, user.Id())) return Common.Error(404, "Order not found.");
            var pdf = await TicketDocuments.ForOrderAsync(db, orderId);
            return pdf is null ? Common.Error(404, "No tickets for this order.") : Results.File(pdf, "application/pdf", "tickets.pdf");
        });

        api.MapPost("/events/{eventId:guid}/waitlist", async (Guid eventId, WaitlistRequest r, AppDb db, ClaimsPrincipal user) =>
        {
            var me = user.Id();
            if (r.SeatCount < 1 || r.SeatCount > BookingService.SeatLimit) return Common.Error(400, "Seat count must be 1 to 6.");
            if (!await db.Events.AnyAsync(e => e.Id == eventId && e.Status == EventStatus.SoldOut))
                return Common.Error(409, "The waitlist is open only for sold-out events.");
            if (await db.Waitlist.AnyAsync(w => w.EventId == eventId && w.CustomerId == me))
                return Common.Error(409, "You are already on this waitlist.");
            db.Waitlist.Add(new WaitlistEntry { EventId = eventId, CustomerId = me, SeatCount = r.SeatCount });
            await db.SaveChangesAsync();
            return Results.StatusCode(201);
        });

        api.MapDelete("/events/{eventId:guid}/waitlist", async (Guid eventId, AppDb db, ClaimsPrincipal user) =>
        {
            var me = user.Id();
            var removed = await db.Waitlist.Where(w => w.EventId == eventId && w.CustomerId == me).ExecuteDeleteAsync();
            return removed == 0 ? Common.Error(404, "You are not on this waitlist.") : Results.NoContent();
        });
    }

    private static Task<bool> OwnsAsync(AppDb db, Guid orderId, Guid me) =>
        db.Orders.AnyAsync(o => o.Id == orderId && o.CustomerId == me);
}
