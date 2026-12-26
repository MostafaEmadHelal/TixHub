using Microsoft.EntityFrameworkCore;
using TixHub.Api.Data;

namespace TixHub.Api.Services;

public class PaymentService(AppDb db, EventLocks locks, IPaymentGateway gateway, BookingService booking, ILogger<PaymentService> log)
{
    public async Task<Result> PayAsync(Guid orderId, Guid customerId, string traceId)
    {
        var eventId = await db.Orders.Where(o => o.Id == orderId && o.CustomerId == customerId)
            .Select(o => (Guid?)o.EventId).FirstOrDefaultAsync();
        if (eventId is null) return Result.Fail(404, "Order not found.");

        string paymentId;
        using (await locks.LockAsync(eventId.Value))
        {
            var order = await db.Orders.FirstAsync(o => o.Id == orderId);
            if (order.Status == OrderStatus.Confirmed) return new Result(200, new { orderId, order.Status });
            if (order.Status != OrderStatus.Pending || order.ExpiresAt <= DateTimeOffset.UtcNow)
                return Result.Fail(409, "The reservation is no longer valid.");

            var charges = await db.Payments.Where(p => p.OrderId == orderId && p.Kind == PaymentKind.Charge).ToListAsync();
            var payment = charges.FirstOrDefault(p => p.Status != PaymentStatus.Failed);
            if (payment is null)
            {
                payment = new Payment
                {
                    Id = $"charge:{orderId:N}:{charges.Count + 1}", OrderId = orderId, EventId = order.EventId,
                    Kind = PaymentKind.Charge, Amount = order.Total, TraceId = traceId,
                    NextTryAt = DateTimeOffset.UtcNow.AddSeconds(15)
                };
                db.Payments.Add(payment);
                await db.SaveChangesAsync();
            }
            paymentId = payment.Id;
        }

        await ProcessAsync(paymentId);

        var status = await db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.Status).FirstAsync();
        var paid = await db.Payments.AsNoTracking().Where(p => p.Id == paymentId).Select(p => p.Status).FirstAsync();
        if (status == OrderStatus.Confirmed) return new Result(200, new { orderId, status });
        if (paid == PaymentStatus.Failed) return Result.Fail(402, "Payment failed. Try again while your reservation is valid.");
        if (paid == PaymentStatus.Pending)
            return new Result(202, new { orderId, message = "Payment is pending. Check your order shortly." });
        return Result.Fail(409, "Seats are no longer available. Your payment will be refunded.");
    }

   
    public async Task ProcessAsync(string paymentId)
    {
        var payment = await db.Payments.AsNoTracking().FirstAsync(p => p.Id == paymentId);
        if (payment.Status != PaymentStatus.Pending) return;

        GatewayResult result;
        try
        {
            result = await gateway.SendAsync(payment.Id, payment.Kind, payment.Amount)
                .WaitAsync(TimeSpan.FromSeconds(5.5));
        }
        catch (TimeoutException)
        {
            log.LogWarning("Timeout for {Id} TraceId:{TraceId}, will retry with the same id", paymentId, payment.TraceId);
            await db.Payments.Where(p => p.Id == paymentId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.NextTryAt, DateTimeOffset.UtcNow.AddSeconds(10)));
            return;
        }
        log.LogInformation("{Id} result {Result} TraceId:{TraceId}", paymentId, result, payment.TraceId);
        db.ChangeTracker.Clear();

        if (payment.Kind == PaymentKind.Charge)
        {
            await booking.SettleChargeAsync(paymentId, result == GatewayResult.Success);
            return;
        }

        var refund = await db.Payments.FirstAsync(p => p.Id == paymentId);
        if (result == GatewayResult.Success) refund.Status = PaymentStatus.Succeeded;
        else
        {
            refund.Attempts++;
            if (refund.Attempts >= 5) refund.Status = PaymentStatus.Failed; // organizer can retry
            refund.NextTryAt = DateTimeOffset.UtcNow.AddSeconds(5 * refund.Attempts);
        }
        await db.SaveChangesAsync();
    }
}
