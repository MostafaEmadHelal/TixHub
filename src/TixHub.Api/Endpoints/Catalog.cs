using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using TixHub.Api.Data;

namespace TixHub.Api.Endpoints;

public record VenueRequest(string Name, string Address, int Capacity);
public record SeatRequest(string Section, string Row, int Number);
public record EventRequest(Guid VenueId, string Title, string Description, string Category, string City, DateTimeOffset StartsAt, DateTimeOffset EndsAt);
public record CategoryRequest(string Name, decimal Price, decimal? EarlyBirdPrice, DateTimeOffset? EarlyBirdEndsAt, List<Guid> SeatIds);
public record SalesRequest(DateTimeOffset OpensAt);

public static class CatalogEndpoints
{
    public static void MapCatalog(this WebApplication app)
    {
        var organizer = app.MapGroup("/api").RequireAuthorization("Organizer");

        organizer.MapPost("/venues", async (VenueRequest r, AppDb db, ClaimsPrincipal user) =>
        {
            if (r.Capacity <= 0 || string.IsNullOrWhiteSpace(r.Name) || string.IsNullOrWhiteSpace(r.Address))
                return Common.Error(400, "Name, address and a positive capacity are required.");
            var venue = new Venue { OrganizerId = user.Id(), Name = r.Name, Address = r.Address, Capacity = r.Capacity };
            db.Venues.Add(venue);
            await db.SaveChangesAsync();
            return Results.Created($"/api/venues/{venue.Id}", venue);
        });

        organizer.MapPost("/venues/{venueId:guid}/seats", async (Guid venueId, List<SeatRequest> seats, AppDb db, ClaimsPrincipal user) =>
        {
            var owner = user.Id();
            var venue = await db.Venues.FirstOrDefaultAsync(v => v.Id == venueId && v.OrganizerId == owner);
            if (venue is null) return Common.Error(404, "Venue not found.");
            if (await OnSaleAsync(db, venueId)) return Common.Error(409, "Venue layout cannot change while an event is on sale.");

            var existing = await db.Seats.Where(s => s.VenueId == venueId).ToListAsync();
            if (existing.Count + seats.Count > venue.Capacity) return Common.Error(400, "Layout exceeds venue capacity.");
            var keys = existing.Select(s => $"{s.Section}|{s.Row}|{s.Number}")
                .Concat(seats.Select(s => $"{s.Section}|{s.Row}|{s.Number}"));
            if (keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                return Common.Error(409, "Duplicate seats.");

            var added = seats.Select(s => new Seat { VenueId = venueId, Section = s.Section, Row = s.Row, Number = s.Number }).ToList();
            db.Seats.AddRange(added);
            await db.SaveChangesAsync();
            return Results.Ok(added);
        });

        organizer.MapDelete("/venues/{venueId:guid}/seats/{seatId:guid}", async (Guid venueId, Guid seatId, AppDb db, ClaimsPrincipal user) =>
        {
            var owner = user.Id();
            if (!await db.Venues.AnyAsync(v => v.Id == venueId && v.OrganizerId == owner)) return Common.Error(404, "Venue not found.");
            if (await OnSaleAsync(db, venueId)) return Common.Error(409, "Venue layout cannot change while an event is on sale.");
            if (await db.OrderSeats.AnyAsync(t => t.SeatId == seatId)) return Common.Error(409, "Tickets exist for this seat.");
            var seat = await db.Seats.FirstOrDefaultAsync(s => s.Id == seatId && s.VenueId == venueId);
            if (seat is null) return Common.Error(404, "Seat not found.");
            db.CategorySeats.RemoveRange(db.CategorySeats.Where(c => c.SeatId == seatId));
            db.Seats.Remove(seat);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        organizer.MapPost("/events", async (EventRequest r, AppDb db, ClaimsPrincipal user) =>
        {
            var owner = user.Id();
            if (!await db.Venues.AnyAsync(v => v.Id == r.VenueId && v.OrganizerId == owner)) return Common.Error(404, "Venue not found.");
            if (r.EndsAt <= r.StartsAt) return Common.Error(400, "End time must be after start time.");
            var ev = new Event { OrganizerId = owner, VenueId = r.VenueId };
            Apply(ev, r);
            db.Events.Add(ev);
            await db.SaveChangesAsync();
            return Results.Created($"/api/events/{ev.Id}", ev);
        });

        organizer.MapPut("/events/{eventId:guid}", async (Guid eventId, EventRequest r, AppDb db, ClaimsPrincipal user) =>
        {
            var ev = await OwnAsync(db, eventId, user);
            if (ev is null) return Common.Error(404, "Event not found.");
            if (!Editable(ev)) return Common.Error(409, "Events cannot be edited after sales open.");
            if (r.VenueId != ev.VenueId) return Common.Error(400, "The venue of an event cannot change.");
            if (r.EndsAt <= r.StartsAt) return Common.Error(400, "End time must be after start time.");
            Apply(ev, r);
            await db.SaveChangesAsync();
            return Results.Ok(ev);
        });

        organizer.MapPost("/events/{eventId:guid}/categories", async (Guid eventId, CategoryRequest r, AppDb db, ClaimsPrincipal user) =>
        {
            var ev = await OwnAsync(db, eventId, user);
            if (ev is null) return Common.Error(404, "Event not found.");
            if (!Editable(ev)) return Common.Error(409, "Categories cannot change after sales open.");
            if (r.Price < 0 || r.EarlyBirdPrice is < 0 || decimal.Round(r.Price, 2) != r.Price)
                return Common.Error(400, "Prices must be non-negative with at most two decimals.");
            var ids = r.SeatIds.Distinct().ToList();
            if (await db.Seats.CountAsync(s => s.VenueId == ev.VenueId && ids.Contains(s.Id)) != ids.Count)
                return Common.Error(400, "One or more seats do not belong to the event venue.");
            if (await db.CategorySeats.AnyAsync(c => c.EventId == eventId && ids.Contains(c.SeatId)))
                return Common.Error(409, "A seat is already assigned to a category.");

            var category = new TicketCategory
            {
                EventId = eventId, Name = r.Name, Price = r.Price,
                EarlyBirdPrice = r.EarlyBirdPrice, EarlyBirdEndsAt = r.EarlyBirdEndsAt
            };
            db.Categories.Add(category);
            db.CategorySeats.AddRange(ids.Select(id => new CategorySeat { CategoryId = category.Id, EventId = eventId, SeatId = id }));
            await db.SaveChangesAsync();
            return Results.Created($"/api/events/{eventId}/categories/{category.Id}", category);
        });

        organizer.MapDelete("/events/{eventId:guid}/categories/{categoryId:guid}", async (Guid eventId, Guid categoryId, AppDb db, ClaimsPrincipal user) =>
        {
            var ev = await OwnAsync(db, eventId, user);
            if (ev is null) return Common.Error(404, "Event not found.");
            if (!Editable(ev)) return Common.Error(409, "Categories cannot change after sales open.");
            db.CategorySeats.RemoveRange(db.CategorySeats.Where(c => c.EventId == eventId && c.CategoryId == categoryId));
            db.Categories.RemoveRange(db.Categories.Where(c => c.EventId == eventId && c.Id == categoryId));
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        organizer.MapPost("/events/{eventId:guid}/publish", async (Guid eventId, AppDb db, ClaimsPrincipal user) =>
        {
            var ev = await OwnAsync(db, eventId, user);
            if (ev is null) return Common.Error(404, "Event not found.");
            if (!ev.CanMoveTo(EventStatus.Published)) return Common.Error(409, $"A {ev.Status} event cannot be published.");
            var seats = await db.Seats.CountAsync(s => s.VenueId == ev.VenueId);
            if (seats == 0 || seats != await db.CategorySeats.CountAsync(c => c.EventId == eventId))
                return Common.Error(400, "Every venue seat must belong to exactly one ticket category.");
            ev.MoveTo(EventStatus.Published);
            await db.SaveChangesAsync();
            return Results.Ok(ev);
        });

        organizer.MapPost("/events/{eventId:guid}/sales", async (Guid eventId, SalesRequest r, AppDb db, ClaimsPrincipal user) =>
        {
            var ev = await OwnAsync(db, eventId, user);
            if (ev is null) return Common.Error(404, "Event not found.");
            if (ev.Status != EventStatus.Published) return Common.Error(409, "Only published events can schedule sales.");
            if (r.OpensAt >= ev.StartsAt) return Common.Error(400, "Sales must open before the event starts.");
            ev.SalesOpenAt = r.OpensAt.ToUniversalTime();
            await db.SaveChangesAsync();
            return Results.Ok(ev);
        });

        // ---------- public browsing ----------

        app.MapGet("/api/events", async (string? city, string? category, DateTimeOffset? from, DateTimeOffset? to, int? page, AppDb db) =>
        {
            var now = DateTimeOffset.UtcNow;
            var q = db.Events.AsNoTracking().Where(e => e.StartsAt > now &&
                (e.Status == EventStatus.Published || e.Status == EventStatus.OnSale || e.Status == EventStatus.SoldOut));
            if (!string.IsNullOrWhiteSpace(city)) q = q.Where(e => e.City == city);
            if (!string.IsNullOrWhiteSpace(category)) q = q.Where(e => e.Category == category);
            if (from is not null) q = q.Where(e => e.StartsAt >= from);
            if (to is not null) q = q.Where(e => e.StartsAt <= to);
            var index = Math.Clamp(page ?? 1, 1, 1_000_000);
            return Results.Ok(await q.OrderBy(e => e.StartsAt).ThenBy(e => e.Id).Skip((index - 1) * 50).Take(50).ToListAsync());
        });

        app.MapGet("/api/events/{eventId:guid}", async (Guid eventId, AppDb db, IMemoryCache cache) =>
        {
            var body = await cache.GetOrCreateAsync($"event:{eventId}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(3);
                var ev = await db.Events.AsNoTracking().FirstOrDefaultAsync(e => e.Id == eventId
                    && e.Status != EventStatus.Draft && e.Status != EventStatus.Cancelled);
                if (ev is null) return null;
                var now = DateTimeOffset.UtcNow;
                var categories = await db.Categories.AsNoTracking().Where(c => c.EventId == eventId).ToListAsync();
                return (object)new
                {
                    details = ev,
                    categories = categories.Select(c => new { c.Id, c.Name, c.Price, currentPrice = c.PriceAt(now), c.EarlyBirdEndsAt }).ToList()
                };
            });
            return body is null ? Common.Error(404, "Event not found.") : Results.Ok(body);
        });

        app.MapGet("/api/events/{eventId:guid}/seats", async (Guid eventId, AppDb db, IMemoryCache cache) =>
        {
            var body = await cache.GetOrCreateAsync($"seats:{eventId}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(3);
                if (!await db.Events.AnyAsync(e => e.Id == eventId && e.Status != EventStatus.Draft && e.Status != EventStatus.Cancelled))
                    return null;
                return (object)await (
                    from cs in db.CategorySeats
                    join s in db.Seats on cs.SeatId equals s.Id
                    where cs.EventId == eventId
                    orderby s.Section, s.Row, s.Number
                    select new
                    {
                        s.Id, s.Section, s.Row, s.Number, categoryId = cs.CategoryId,
                        available = !db.OrderSeats.Any(o => o.EventId == eventId && o.SeatId == s.Id && o.IsActive)
                    }).ToListAsync();
            });
            return body is null ? Common.Error(404, "Event not found.") : Results.Ok(body);
        });
    }

    public static async Task<Event?> OwnAsync(AppDb db, Guid eventId, ClaimsPrincipal user)
    {
        var owner = user.Id();
        return await db.Events.FirstOrDefaultAsync(e => e.Id == eventId && e.OrganizerId == owner);
    }

    private static bool Editable(Event e) => e.Status is EventStatus.Draft or EventStatus.Published;

    private static Task<bool> OnSaleAsync(AppDb db, Guid venueId) =>
        db.Events.AnyAsync(e => e.VenueId == venueId && (e.Status == EventStatus.OnSale || e.Status == EventStatus.SoldOut));

    private static void Apply(Event ev, EventRequest r)
    {
        ev.Title = r.Title;
        ev.Description = r.Description;
        ev.Category = r.Category;
        ev.City = r.City;
        ev.StartsAt = r.StartsAt.ToUniversalTime();
        ev.EndsAt = r.EndsAt.ToUniversalTime();
    }
}
