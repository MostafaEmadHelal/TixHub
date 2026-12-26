using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TixHub.Api.Data;

namespace TixHub.Api.Services;


public class EventLocks
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    public async Task<IDisposable> LockAsync(Guid eventId)
    {
        var gate = _locks.GetOrAdd(eventId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}

public record Result(int Status, object Body)
{
    public static Result Fail(int status, string message) => new(status, new { message });
}

public class BookingService(AppDb db, EventLocks locks)
{
    public const int SeatLimit = 6;

    public async Task<Result> ReserveAsync(Guid eventId, Guid customerId, List<Guid> seatIds)
    {
        seatIds = seatIds.Distinct().ToList();
        if (seatIds.Count < 1 || seatIds.Count > SeatLimit) return Result.Fail(400, "Select 1 to 6 seats.");

        using var _ = await locks.LockAsync(eventId);
        await ExpireAsync(eventId);
        await OfferWaitlistAsync(eventId);

        var ev = await db.Events.FirstOrDefaultAsync(e => e.Id == eventId);
        if (ev is null) return Result.Fail(404, "Event not found.");
        if (!IsSelling(ev)) return Result.Fail(409, "Event is not on sale.");
        if (await db.Waitlist.AnyAsync(w => w.EventId == eventId))
            return Result.Fail(409, "Free seats are reserved for the waitlist.");
        if (await HeldAsync(eventId, customerId) + seatIds.Count > SeatLimit)
            return Result.Fail(409, "Maximum 6 seats per customer per event.");

        var taken = await db.OrderSeats.Where(s => s.EventId == eventId && s.IsActive && seatIds.Contains(s.SeatId))
            .Select(s => s.SeatId).ToListAsync();
        if (taken.Count > 0) return new Result(409, new { message = "Some seats are unavailable.", seatIds = taken });

        var assigned = await db.CategorySeats.Where(c => c.EventId == eventId && seatIds.Contains(c.SeatId)).ToListAsync();
        if (assigned.Count != seatIds.Count) return Result.Fail(400, "A selected seat does not exist for this event.");

        var order = await AddOrderAsync(eventId, customerId, assigned, TimeSpan.FromMinutes(10));
        await db.SaveChangesAsync();
        return new Result(201, new { orderId = order.Id, order.ExpiresAt, order.Total });
    }

    public async Task SettleChargeAsync(string paymentId, bool success)
    {
        var eventId = await db.Payments.Where(p => p.Id == paymentId).Select(p => p.EventId).FirstAsync();
        using var _ = await locks.LockAsync(eventId);
        await ExpireAsync(eventId);
        db.ChangeTracker.Clear();

        var payment = await db.Payments.FirstAsync(p => p.Id == paymentId);
        if (payment.Status != PaymentStatus.Pending) return;
        payment.Status = success ? PaymentStatus.Succeeded : PaymentStatus.Failed;
        if (!success)
        {
            await db.SaveChangesAsync();
            return;
        }

        var order = await db.Orders.FirstAsync(o => o.Id == payment.OrderId);
        var ev = await db.Events.FirstAsync(e => e.Id == eventId);
        var seats = await db.OrderSeats.Where(s => s.OrderId == order.Id).ToListAsync();
        var canConfirm = IsSelling(ev) && order.Status == OrderStatus.Pending;

        if (IsSelling(ev) && order.Status == OrderStatus.Expired)
        {
            var ids = seats.Select(s => s.SeatId).ToList();
            var taken = await db.OrderSeats.AnyAsync(s => s.EventId == eventId && s.IsActive && ids.Contains(s.SeatId));
            canConfirm = !taken && await HeldAsync(eventId, order.CustomerId) + seats.Count <= SeatLimit;
        }

        if (canConfirm)
        {
            order.Status = OrderStatus.Confirmed;
            order.ConfirmedAt = DateTimeOffset.UtcNow;
            foreach (var seat in seats)
            {
                seat.IsActive = true;
                seat.Code = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            }
            await QueueAsync($"confirmed:{order.Id:N}", order.CustomerId, $"Your tickets for {ev.Title}",
                $"Order {order.Id} is confirmed. Paid: {order.Total:0.00}.", payment.TraceId, order.Id);
        }
        else
        {
            AddRefund(order, payment.Amount, payment.TraceId);
            await QueueAsync($"latepay:{order.Id:N}", order.CustomerId, "Your payment is being refunded",
                $"The seats of order {order.Id} are no longer available, so you get a full refund.", payment.TraceId);
        }
        await db.SaveChangesAsync(); 
    }

    private void AddRefund(Order order, decimal amount, string traceId) =>
        db.Payments.Add(new Payment
        {
            Id = $"refund:{order.Id:N}", OrderId = order.Id, EventId = order.EventId,
            Kind = PaymentKind.Refund, Amount = amount, TraceId = traceId
        });

    public async Task<Result> CancelAsync(Guid orderId, Guid customerId, string traceId)
    {
        var eventId = await EventOfAsync(orderId, customerId);
        if (eventId is null) return Result.Fail(404, "Order not found.");
        using var _ = await locks.LockAsync(eventId.Value);
        await ExpireAsync(eventId.Value);

        var order = await db.Orders.FirstAsync(o => o.Id == orderId);
        if (order.Status is not (OrderStatus.Pending or OrderStatus.Confirmed))
            return Result.Fail(409, $"Order is {order.Status}.");

        if (order.Status == OrderStatus.Confirmed)
        {
            var ev = await db.Events.FirstAsync(e => e.Id == order.EventId);
            var deadline = ev.StartsAt.AddHours(-48);
            if (DateTimeOffset.UtcNow > deadline) return Result.Fail(409, $"Cancellation closed at {deadline:u}.");
            var refund = Math.Floor(order.Total * 90m) / 100m; // BR-5 and BR-11
            AddRefund(order, refund, traceId);
            await QueueAsync($"cancelled:{orderId:N}", customerId, "Your order was cancelled",
                $"Order {orderId} for {ev.Title} was cancelled. Refund: {refund:0.00}.", traceId);
        }
        await CloseAsync(order, OrderStatus.Cancelled);
        await db.SaveChangesAsync();
        await OfferWaitlistAsync(eventId.Value);
        return new Result(200, new { orderId, order.Status });
    }

    public async Task<Result> CancelEventAsync(Guid eventId, Guid organizerId, string traceId)
    {
        using var _ = await locks.LockAsync(eventId);
        var ev = await db.Events.FirstOrDefaultAsync(e => e.Id == eventId && e.OrganizerId == organizerId);
        if (ev is null) return Result.Fail(404, "Event not found.");
        if (!ev.CanMoveTo(EventStatus.Cancelled)) return Result.Fail(409, $"A {ev.Status} event cannot be cancelled.");

        await using var tx = await db.Database.BeginTransactionAsync();
        ev.MoveTo(EventStatus.Cancelled);
        var confirmed = await db.Orders.Where(o => o.EventId == eventId && o.Status == OrderStatus.Confirmed).ToListAsync();
        foreach (var order in confirmed) AddRefund(order, order.Total, traceId); // BR-6:
        var buyers = confirmed.Select(o => o.CustomerId).Distinct().ToList();
        db.Messages.AddRange(buyers.Select(id => new Message
        {
            Id = $"eventcancel:{eventId:N}:{id:N}", CustomerId = id, TraceId = traceId,
            Subject = $"{ev.Title} was cancelled", Body = "Your orders for this event are cancelled and will be refunded in full."
        }));
        await db.OrderSeats.Where(s => s.EventId == eventId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsActive, false));
        await db.Orders.Where(o => o.EventId == eventId && (o.Status == OrderStatus.Pending || o.Status == OrderStatus.Confirmed))
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.Status, OrderStatus.Cancelled));
        await db.Waitlist.Where(w => w.EventId == eventId).ExecuteDeleteAsync();
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return new Result(200, new { eventId, buyersNotified = buyers.Count });
    }

   
    public async Task RefreshEventAsync(Guid eventId)
    {
        using var _ = await locks.LockAsync(eventId);
        await ExpireAsync(eventId);

        var ev = await db.Events.FirstAsync(e => e.Id == eventId);
        var now = DateTimeOffset.UtcNow;
        var total = await db.CategorySeats.CountAsync(c => c.EventId == eventId);

        if (ev.Status == EventStatus.Published && ev.SalesOpenAt <= now && ev.StartsAt > now)
        {
            if (total == await db.Seats.CountAsync(s => s.VenueId == ev.VenueId)) ev.MoveTo(EventStatus.OnSale);
        }
        else if (ev.Status is EventStatus.OnSale or EventStatus.SoldOut)
        {
            if (ev.EndsAt <= now) ev.MoveTo(EventStatus.Completed);
            else
            {
                await OfferWaitlistAsync(eventId);
                var taken = await db.OrderSeats.CountAsync(s => s.EventId == eventId && s.IsActive);
                var next = taken >= total ? EventStatus.SoldOut : EventStatus.OnSale;
                if (ev.Status != next) ev.MoveTo(next);
            }
        }
        await db.SaveChangesAsync();
    }

    public async Task QueueAsync(string id, Guid customerId, string subject, string body, string traceId, Guid? ticketsOrderId = null)
    {
        if (db.Messages.Local.Any(m => m.Id == id) || await db.Messages.AnyAsync(m => m.Id == id)) return;
        db.Messages.Add(new Message
        {
            Id = id, CustomerId = customerId, Subject = subject, Body = body,
            TraceId = traceId, TicketsOrderId = ticketsOrderId
        });
    }

    private static bool IsSelling(Event ev) =>
        ev.Status is EventStatus.OnSale or EventStatus.SoldOut && ev.StartsAt > DateTimeOffset.UtcNow;

    private Task<Guid?> EventOfAsync(Guid orderId, Guid customerId) =>
        db.Orders.Where(o => o.Id == orderId && o.CustomerId == customerId)
            .Select(o => (Guid?)o.EventId).FirstOrDefaultAsync();

    private Task<int> HeldAsync(Guid eventId, Guid customerId) =>
        db.OrderSeats.CountAsync(s => s.EventId == eventId && s.IsActive
            && db.Orders.Any(o => o.Id == s.OrderId && o.CustomerId == customerId));

    private async Task<Order> AddOrderAsync(Guid eventId, Guid customerId, List<CategorySeat> seats, TimeSpan holdFor)
    {
        var now = DateTimeOffset.UtcNow;
        var categories = await db.Categories.Where(c => c.EventId == eventId).ToDictionaryAsync(c => c.Id);
        var order = new Order { EventId = eventId, CustomerId = customerId, ExpiresAt = now.Add(holdFor) };
        foreach (var seat in seats)
        {
            var category = categories[seat.CategoryId];
            var price = category.PriceAt(now);
            order.Total += price;
            db.OrderSeats.Add(new OrderSeat
            {
                OrderId = order.Id, EventId = eventId, SeatId = seat.SeatId,
                CategoryName = category.Name, Price = price
            });
        }
        db.Orders.Add(order);
        return order;
    }

    private async Task CloseAsync(Order order, OrderStatus status)
    {
        order.Status = status;
        foreach (var seat in await db.OrderSeats.Where(s => s.OrderId == order.Id).ToListAsync())
            seat.IsActive = false;
    }

    private async Task ExpireAsync(Guid eventId)
    {
        var now = DateTimeOffset.UtcNow;
        var old = await db.Orders.Where(o => o.EventId == eventId && o.Status == OrderStatus.Pending && o.ExpiresAt <= now).ToListAsync();
        foreach (var order in old) await CloseAsync(order, OrderStatus.Expired);
        if (old.Count > 0) await db.SaveChangesAsync();
    }

    private async Task OfferWaitlistAsync(Guid eventId)
    {
        var waiting = await db.Waitlist.Where(w => w.EventId == eventId).OrderBy(w => w.JoinedAt).ToListAsync();
        if (waiting.Count == 0) return;
        var ev = await db.Events.FirstAsync(e => e.Id == eventId);
        if (!IsSelling(ev)) return;

        var free = await db.CategorySeats
            .Where(c => c.EventId == eventId && !db.OrderSeats.Any(s => s.EventId == eventId && s.SeatId == c.SeatId && s.IsActive))
            .ToListAsync();

        foreach (var entry in waiting)
        {
            if (await HeldAsync(eventId, entry.CustomerId) + entry.SeatCount > SeatLimit)
            {
                db.Waitlist.Remove(entry);
                continue;
            }
            if (free.Count < entry.SeatCount) 
                break; // keep the joining order

            var order = await AddOrderAsync(eventId, entry.CustomerId, free.Take(entry.SeatCount).ToList(), TimeSpan.FromMinutes(15));
            free.RemoveRange(0, entry.SeatCount);
            db.Waitlist.Remove(entry);
            await QueueAsync($"offer:{entry.Id:N}", entry.CustomerId, $"Seats available for {ev.Title}",
                $"Confirm order {order.Id} within 15 minutes.", entry.Id.ToString("N"));
        }
        await db.SaveChangesAsync();
    }
}
