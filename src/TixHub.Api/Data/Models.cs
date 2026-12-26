namespace TixHub.Api.Data;

public enum EventStatus { Draft, Published, OnSale, SoldOut, Completed, Cancelled }
public enum OrderStatus { Pending, Confirmed, Cancelled, Expired }

public enum PaymentKind { Charge, Refund }
public enum PaymentStatus { Pending, Succeeded, Failed }


public class Payment
{
    public string Id { get; set; } = "";
    public Guid OrderId { get; set; }
    public Guid EventId { get; set; }
    public PaymentKind Kind { get; set; }
    public decimal Amount { get; set; }
    public PaymentStatus Status { get; set; } = PaymentStatus.Pending;
    public int Attempts { get; set; }
    public DateTimeOffset NextTryAt { get; set; } = DateTimeOffset.UtcNow;
    public string TraceId { get; set; } = "";
}


public class GatewayRecord
{
    public string Id { get; set; } = "";
    public PaymentKind Kind { get; set; }
    public decimal Amount { get; set; }
    public bool Success { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

public class Venue
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizerId { get; set; }
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public int Capacity { get; set; }
}

public class Seat
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid VenueId { get; set; }
    public string Section { get; set; } = "";
    public string Row { get; set; } = "";
    public int Number { get; set; }
}

public class Event
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizerId { get; set; }
    public Guid VenueId { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public string City { get; set; } = "";
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public DateTimeOffset? SalesOpenAt { get; set; }
    public EventStatus Status { get; set; } = EventStatus.Draft;

    public bool CanMoveTo(EventStatus next) => next switch
    {
        EventStatus.Published => Status == EventStatus.Draft,
        EventStatus.OnSale => Status is EventStatus.Published or EventStatus.SoldOut,
        EventStatus.SoldOut => Status == EventStatus.OnSale,
        EventStatus.Completed => Status is EventStatus.OnSale or EventStatus.SoldOut,
        EventStatus.Cancelled => Status is not (EventStatus.Completed or EventStatus.Cancelled),
        _ => false
    };

    public void MoveTo(EventStatus next)
    {
        if (!CanMoveTo(next)) throw new InvalidOperationException($"Cannot change from {Status} to {next}");
        Status = next;
    }
}

public class TicketCategory
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EventId { get; set; }
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
    public decimal? EarlyBirdPrice { get; set; }
    public DateTimeOffset? EarlyBirdEndsAt { get; set; }

    public decimal PriceAt(DateTimeOffset at) =>
        EarlyBirdPrice is { } early && EarlyBirdEndsAt > at ? early : Price;
}

public class CategorySeat
{
    public Guid EventId { get; set; }
    public Guid SeatId { get; set; }
    public Guid CategoryId { get; set; }
}


public class Order
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CustomerId { get; set; }
    public Guid EventId { get; set; }
    public OrderStatus Status { get; set; } = OrderStatus.Pending;
    public decimal Total { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public bool ReminderQueued { get; set; }
}


public class OrderSeat
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrderId { get; set; }
    public Guid EventId { get; set; }
    public Guid SeatId { get; set; }
    public string CategoryName { get; set; } = "";
    public decimal Price { get; set; }
    public bool IsActive { get; set; } = true;
    public string? Code { get; set; }
}

public class WaitlistEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EventId { get; set; }
    public Guid CustomerId { get; set; }
    public int SeatCount { get; set; }
    public DateTimeOffset JoinedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class GateAssignment
{
    public Guid EventId { get; set; }
    public Guid UserId { get; set; }
}

public class Message
{
    public string Id { get; set; } = "";
    public Guid CustomerId { get; set; }
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public Guid? TicketsOrderId { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset NextTryAt { get; set; } = DateTimeOffset.UtcNow;
    public string TraceId { get; set; } = "";
}

public class SentRecord
{
    public string Id { get; set; } = "";
    public string Recipient { get; set; } = "";
    public string Subject { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}
