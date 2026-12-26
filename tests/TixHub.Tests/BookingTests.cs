using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using TixHub.Api.Data;
using Xunit;

namespace TixHub.Tests;

[Collection("api")]
public class BookingTests(TestApp app)
{
    [Fact] // NFR-2, BR-1
    public async Task Hundred_customers_one_seat_exactly_one_wins()
    {
        var ev = await app.NewEventAsync();
        var clients = new List<HttpClient>();
        for (var i = 0; i < 100; i++) clients.Add((await app.NewUserAsync()).Client);

        var responses = await Task.WhenAll(clients.Select(c => c.ReserveAsync(ev, ev.SeatIds[0])));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(99, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    [Fact] // BR-3, also with requests sent at the same time
    public async Task Customer_cannot_hold_more_than_six_seats()
    {
        var ev = await app.NewEventAsync();
        var (customer, _) = await app.NewUserAsync();

        var responses = await Task.WhenAll(
            customer.ReserveAsync(ev, ev.SeatIds.Take(4).ToArray()),
            customer.ReserveAsync(ev, ev.SeatIds.Skip(4).Take(4).ToArray()));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
    }

    [Fact] // US-5.1: all seats or nothing
    public async Task One_taken_seat_means_nothing_is_reserved()
    {
        var ev = await app.NewEventAsync();
        var (first, _) = await app.NewUserAsync();
        var (second, _) = await app.NewUserAsync();
        await first.ReserveAsync(ev, ev.SeatIds[0]).Json(HttpStatusCode.Created);

        var body = await second.ReserveAsync(ev, ev.SeatIds[0], ev.SeatIds[1]).Json(HttpStatusCode.Conflict);

        Assert.Equal(ev.SeatIds[0], body.GetProperty("seatIds")[0].GetGuid());
        await first.ReserveAsync(ev, ev.SeatIds[1]).Json(HttpStatusCode.Created); // seat 2 stayed free
    }

    [Fact] // BR-2
    public async Task Expired_reservation_frees_its_seats()
    {
        var ev = await app.NewEventAsync();
        var (first, _) = await app.NewUserAsync();
        var (second, _) = await app.NewUserAsync();
        var order = await first.ReserveAsync(ev, ev.SeatIds[0]).Json(HttpStatusCode.Created);
        var orderId = order.GetProperty("orderId").GetGuid();

        await app.WithDbAsync(db => db.Orders.Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(u => u.SetProperty(o => o.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));

        await second.ReserveAsync(ev, ev.SeatIds[0]).Json(HttpStatusCode.Created);
        var mine = await first.GetAsync("/api/orders/mine").Json(HttpStatusCode.OK);
        Assert.Equal("Expired", mine[0].GetProperty("status").GetString());
    }

    [Fact] // US-10, BR-8
    public async Task Freed_seat_is_offered_to_the_first_waiting_customer()
    {
        var ev = await app.NewEventAsync(seatCount: 2);
        var (buyer, _) = await app.NewUserAsync();
        var (first, _) = await app.NewUserAsync();
        var (second, _) = await app.NewUserAsync();
        var orderId = await buyer.BuyAsync(ev, ev.SeatIds.ToArray());

        await TestApp.Eventually(async () =>
            (await first.PostAsJsonAsync($"{ev.Path}/waitlist", new { seatCount = 2 })).StatusCode == HttpStatusCode.Created);
        await second.PostAsJsonAsync($"{ev.Path}/waitlist", new { seatCount = 2 }).Json(HttpStatusCode.Created);

        await buyer.PostAsync($"/api/orders/{orderId}/cancel", null).Json(HttpStatusCode.OK);

        var offers = await first.GetAsync("/api/orders/mine").Json(HttpStatusCode.OK);
        Assert.Equal("Pending", offers[0].GetProperty("status").GetString());
        Assert.InRange(offers[0].GetProperty("secondsLeft").GetInt32(), 800, 900);
        Assert.Equal(0, (await second.GetAsync("/api/orders/mine").Json(HttpStatusCode.OK)).GetArrayLength());
    }
}
