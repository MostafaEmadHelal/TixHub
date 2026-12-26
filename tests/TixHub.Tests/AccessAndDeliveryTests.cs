using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace TixHub.Tests;

[Collection("api")]
public class AccessAndDeliveryTests(TestApp app)
{
    [Fact] // NFR-9
    public async Task Roles_and_ownership_are_enforced()
    {
        var ev = await app.NewEventAsync();
        var (owner, _) = await app.NewUserAsync();
        var (stranger, _) = await app.NewUserAsync();
        var orderId = await owner.BuyAsync(ev, ev.SeatIds[0]);

        await stranger.GetAsync($"/api/orders/{orderId}/tickets").Json(HttpStatusCode.NotFound);
        await stranger.PostAsJsonAsync("/api/venues", new { name = "x", address = "y", capacity = 1 }).Json(HttpStatusCode.Forbidden);
        await app.CreateClient().GetAsync("/api/orders/mine").Json(HttpStatusCode.Unauthorized);
    }

    [Fact] // F11, NFR-6
    public async Task Messaging_outage_does_not_block_buying_and_email_arrives_later()
    {
        var ev = await app.NewEventAsync();
        var (customer, _) = await app.NewUserAsync();
        app.Messaging.Down = true;
        Guid orderId;
        try { orderId = await customer.BuyAsync(ev, ev.SeatIds[0]); }
        finally { app.Messaging.Down = false; }

        await TestApp.Eventually(() => Task.FromResult(app.Messaging.Sent.ContainsKey($"confirmed:{orderId:N}")));
    }

    [Fact] // US-11.2
    public async Task Reminder_is_sent_in_the_last_24_hours()
    {
        var ev = await app.NewEventAsync(startsInHours: 23);
        var (customer, _) = await app.NewUserAsync();
        await customer.BuyAsync(ev, ev.SeatIds[0]);

        await TestApp.Eventually(() => Task.FromResult(
            app.Messaging.Sent.Keys.Any(k => k.StartsWith($"reminder:{ev.Id:N}:"))));
    }

    [Fact] // US-7.3
    public async Task Tickets_can_be_downloaded_as_pdf()
    {
        var ev = await app.NewEventAsync();
        var (customer, _) = await app.NewUserAsync();
        var orderId = await customer.BuyAsync(ev, ev.SeatIds[0]);

        var pdf = await customer.GetByteArrayAsync($"/api/orders/{orderId}/pdf");

        Assert.Equal("%PDF"u8.ToArray(), pdf.Take(4).ToArray());
    }

    [Fact] // F12
    public async Task Dashboard_excludes_cancelled_orders()
    {
        var ev = await app.NewEventAsync();
        var (customer, _) = await app.NewUserAsync();
        await customer.BuyAsync(ev, ev.SeatIds[0], ev.SeatIds[1]);
        var cancelled = await customer.BuyAsync(ev, ev.SeatIds[2]);
        await customer.PostAsync($"/api/orders/{cancelled}/cancel", null).Json(HttpStatusCode.OK);

        var body = await ev.Organizer.GetAsync($"{ev.Path}/dashboard").Json(HttpStatusCode.OK);

        Assert.Equal(2, body.GetProperty("byCategory")[0].GetProperty("tickets").GetInt32());
        Assert.Equal(200m, body.GetProperty("byCategory")[0].GetProperty("revenue").GetDecimal());
    }

    [Fact] // F13, BR-7
    public async Task Two_gates_scanning_one_ticket_admit_it_once()
    {
        var ev = await app.NewEventAsync();
        var (customer, _) = await app.NewUserAsync();
        var (staff, email) = await app.NewUserAsync("GateStaff");
        await ev.Organizer.PostAsJsonAsync($"{ev.Path}/staff", new { email }).Json(HttpStatusCode.NoContent);
        var orderId = await customer.BuyAsync(ev, ev.SeatIds[0]);
        var tickets = await customer.GetAsync($"/api/orders/{orderId}/tickets").Json(HttpStatusCode.OK);
        var code = tickets[0].GetProperty("code").GetString();

        var results = await Task.WhenAll(
            staff.PostAsJsonAsync($"{ev.Path}/scan", new { code, gate = "G1" }).Json(HttpStatusCode.OK),
            staff.PostAsJsonAsync($"{ev.Path}/scan", new { code, gate = "G2" }).Json(HttpStatusCode.OK));

        Assert.Single(results, r => r.GetProperty("admitted").GetBoolean());
    }
}
