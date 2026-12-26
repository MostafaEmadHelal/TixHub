using Microsoft.EntityFrameworkCore;
using TixHub.Api.Data;

namespace TixHub.Api.Services;

public class EventWorker(IServiceScopeFactory scopes, ILogger<EventWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                List<Guid> ids;
                using (var scope = scopes.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDb>();
                    ids = await db.Events.Where(e => e.Status == EventStatus.Published
                        || e.Status == EventStatus.OnSale || e.Status == EventStatus.SoldOut)
                        .Select(e => e.Id).ToListAsync(stop);
                }
                foreach (var id in ids)
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<BookingService>().RefreshEventAsync(id);
                }
                await QueueRemindersAsync();
            }
            catch (Exception ex) { log.LogError(ex, "Event worker failed, will retry"); }
            await Task.Delay(1000, stop);
        }
    }

    private async Task QueueRemindersAsync()
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var booking = scope.ServiceProvider.GetRequiredService<BookingService>();
        var now = DateTimeOffset.UtcNow;
        var until = now.AddHours(24);
        var due = await db.Orders.Where(o => o.Status == OrderStatus.Confirmed && !o.ReminderQueued
            && db.Events.Any(e => e.Id == o.EventId && e.StartsAt > now && e.StartsAt <= until)).Take(200).ToListAsync();

        foreach (var order in due)
        {
            var ev = await db.Events.FirstAsync(e => e.Id == order.EventId);
            await booking.QueueAsync($"reminder:{ev.Id:N}:{order.CustomerId:N}", order.CustomerId,
                $"Reminder: {ev.Title}", $"Starts at {ev.StartsAt:u}.", $"reminder-{order.Id:N}");
            order.ReminderQueued = true;
        }
        await db.SaveChangesAsync();
    }
}

public class PaymentWorker(IServiceScopeFactory scopes, ILogger<PaymentWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                List<string> ids;
                using (var scope = scopes.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDb>();
                    var now = DateTimeOffset.UtcNow;
                    ids = await db.Payments.Where(p => p.Status == PaymentStatus.Pending && p.NextTryAt <= now)
                        .OrderBy(p => p.NextTryAt).Select(p => p.Id).Take(25).ToListAsync(stop);
                }
                await Task.WhenAll(ids.Select(async id =>
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<PaymentService>().ProcessAsync(id);
                }));
            }
            catch (Exception ex) { log.LogError(ex, "Payment worker failed, will retry"); }
            await Task.Delay(1000, stop);
        }
    }
}

public class EmailWorker(IServiceScopeFactory scopes, MessagingSimulator provider, ILogger<EmailWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                List<string> ids;
                using (var scope = scopes.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDb>();
                    var now = DateTimeOffset.UtcNow;
                    ids = await db.Messages.Where(m => m.SentAt == null && m.NextTryAt <= now)
                        .OrderBy(m => m.NextTryAt).Select(m => m.Id).Take(50).ToListAsync(stop);
                }
                await Task.WhenAll(ids.Select(SendAsync));
            }
            catch (Exception ex) { log.LogError(ex, "Email worker failed, will retry"); }
            await Task.Delay(1000, stop);
        }
    }

    private async Task SendAsync(string id)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var message = await db.Messages.FirstAsync(m => m.Id == id);
        var userId = message.CustomerId.ToString();
        var email = await db.Users.Where(u => u.Id == userId).Select(u => u.Email).FirstOrDefaultAsync();

        byte[]? pdf = message.TicketsOrderId is { } orderId ? await TicketDocuments.ForOrderAsync(db, orderId) : null;

        if (await provider.SendAsync(message.Id, email ?? "unknown", message.Subject, pdf))
        {
            message.SentAt = DateTimeOffset.UtcNow;
            log.LogInformation("Sent {Id} TraceId:{TraceId}", id, message.TraceId);
        }
        else message.NextTryAt = DateTimeOffset.UtcNow.AddSeconds(5);
        await db.SaveChangesAsync();
    }
}
