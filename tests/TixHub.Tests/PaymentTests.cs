using System.Net;
using Xunit;

namespace TixHub.Tests;

[Collection("api")]
public class PaymentTests(TestApp app)
{
    [Fact] // US-6.1, BR-4
    public async Task Successful_payment_confirms_the_order_and_issues_one_ticket_per_seat()
    {
        var ev = await app.NewEventAsync();
        var (customer, _) = await app.NewUserAsync();

        var orderId = await customer.BuyAsync(ev, ev.SeatIds[0], ev.SeatIds[1]);

        var tickets = await customer.GetAsync($"/api/orders/{orderId}/tickets").Json(HttpStatusCode.OK);
        Assert.Equal(2, tickets.GetArrayLength());
        Assert.NotEqual(tickets[0].GetProperty("code").GetString(), tickets[1].GetProperty("code").GetString());
        Assert.Equal(200m, app.Gateway.Money[$"charge:{orderId:N}:1"]);
    }

    [Fact] // US-6.2
    public async Task Declined_payment_keeps_the_reservation_and_can_be_retried()
    {
        var ev = await app.NewEventAsync();
        var (customer, _) = await app.NewUserAsync();
        var order = await customer.ReserveAsync(ev, ev.SeatIds[0]).Json(HttpStatusCode.Created);
        var pay = $"/api/orders/{order.GetProperty("orderId").GetGuid()}/pay";

        app.Gateway.Decline = true;
        try { await customer.PostAsync(pay, null).Json(HttpStatusCode.PaymentRequired); }
        finally { app.Gateway.Decline = false; }

        await customer.PostAsync(pay, null).Json(HttpStatusCode.OK);
    }

    [Fact] // NFR-5: a timeout must not charge twice
    public async Task Gateway_timeout_is_retried_with_the_same_id()
    {
        var ev = await app.NewEventAsync();
        var (customer, _) = await app.NewUserAsync();
        var order = await customer.ReserveAsync(ev, ev.SeatIds[0]).Json(HttpStatusCode.Created);
        var orderId = order.GetProperty("orderId").GetGuid();

        app.Gateway.HangOnce = true;
        await customer.PostAsync($"/api/orders/{orderId}/pay", null).Json(HttpStatusCode.Accepted);

        await TestApp.Eventually(async () =>
            (await customer.GetAsync("/api/orders/mine").Json(HttpStatusCode.OK))[0].GetProperty("status").GetString() == "Confirmed", 40);
        Assert.Single(app.Gateway.Money.Keys, k => k.Contains(orderId.ToString("N")));
    }

    [Fact] // BR-5, BR-11
    public async Task Customer_cancellation_refunds_ninety_percent()
    {
        var ev = await app.NewEventAsync();
        var (customer, _) = await app.NewUserAsync();
        var orderId = await customer.BuyAsync(ev, ev.SeatIds[0]);

        await customer.PostAsync($"/api/orders/{orderId}/cancel", null).Json(HttpStatusCode.OK);

        await TestApp.Eventually(() => Task.FromResult(app.Gateway.Money.ContainsKey($"refund:{orderId:N}")));
        Assert.Equal(90m, app.Gateway.Money[$"refund:{orderId:N}"]);
    }

    [Fact] // BR-5: closed during the last 48 hours
    public async Task Cancellation_is_rejected_close_to_the_event()
    {
        var ev = await app.NewEventAsync(startsInHours: 30);
        var (customer, _) = await app.NewUserAsync();
        var orderId = await customer.BuyAsync(ev, ev.SeatIds[0]);

        var body = await customer.PostAsync($"/api/orders/{orderId}/cancel", null).Json(HttpStatusCode.Conflict);

        Assert.Contains("closed", body.GetProperty("message").GetString());
    }

    [Fact] // F9, BR-6
    public async Task Cancelling_an_event_refunds_everyone_in_full()
    {
        var ev = await app.NewEventAsync();
        var (customer, _) = await app.NewUserAsync();
        var orderId = await customer.BuyAsync(ev, ev.SeatIds[0]);

        await ev.Organizer.PostAsync($"{ev.Path}/cancel", null).Json(HttpStatusCode.OK);

        await TestApp.Eventually(async () =>
            (await ev.Organizer.GetAsync($"{ev.Path}/cancellation").Json(HttpStatusCode.OK)).GetProperty("refunded").GetInt32() == 1);
        Assert.Equal(100m, app.Gateway.Money[$"refund:{orderId:N}"]);
        await customer.ReserveAsync(ev, ev.SeatIds[1]).Json(HttpStatusCode.Conflict);
    }
}
