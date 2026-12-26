using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TixHub.Api.Data;
using TixHub.Api.Services;
using Xunit;

namespace TixHub.Tests;

// A gateway the tests control, so results are not random.
public class TestGateway : IPaymentGateway
{
    public bool Decline { get; set; }
    public bool HangOnce { get; set; }
    public ConcurrentDictionary<string, decimal> Money { get; } = new();

    public async Task<GatewayResult> SendAsync(string requestId, PaymentKind kind, decimal amount)
    {
        if (Decline && kind == PaymentKind.Charge) return GatewayResult.Declined;
        Money.TryAdd(requestId, amount); // the same request id moves money once
        if (HangOnce && kind == PaymentKind.Charge)
        {
            HangOnce = false;
            await Task.Delay(TimeSpan.FromSeconds(30));
        }
        return GatewayResult.Success;
    }
}

public class TestMessaging : IMessagingProvider
{
    public bool Down { get; set; }
    public ConcurrentDictionary<string, string> Sent { get; } = new();

    public Task<bool> SendAsync(string messageId, string recipient, string subject, byte[]? attachment)
    {
        if (!Down) Sent.TryAdd(messageId, recipient);
        return Task.FromResult(!Down);
    }
}

// Starts the real API against a temporary SQL Server database.
public class TestApp : WebApplicationFactory<Program>, IAsyncLifetime
{
    public TestGateway Gateway { get; } = new();
    public TestMessaging Messaging { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var server = Environment.GetEnvironmentVariable("TIXHUB_TEST_SERVER") ?? ".";
        builder.UseSetting("ConnectionStrings:Default",
            $"Server={server};Database=TixHubTests_{Guid.NewGuid():N};Integrated Security=True;TrustServerCertificate=True");
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IPaymentGateway>(Gateway);
            services.AddSingleton<IMessagingProvider>(Messaging);
        });
    }

    public Task InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync()
    {
        using (var scope = Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDb>().Database.EnsureDeletedAsync();
        await base.DisposeAsync();
    }

    public async Task WithDbAsync(Func<AppDb, Task> action)
    {
        using var scope = Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDb>());
    }

    // ---------- helpers ----------

    public async Task<HttpClient> LoginAsync(string email, string password = "Passw0rd!x")
    {
        var client = CreateClient();
        var body = await client.PostAsJsonAsync("/api/auth/login", new { email, password }).Json(HttpStatusCode.OK);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return client;
    }

    public async Task<(HttpClient Client, string Email)> NewUserAsync(string? role = null)
    {
        var email = $"{Guid.NewGuid():N}@test.local";
        await CreateClient().PostAsJsonAsync("/api/auth/register", new { email, password = "Passw0rd!x" })
            .Json(HttpStatusCode.Created);
        if (role is not null)
        {
            var admin = await LoginAsync("admin@tixhub.local", "Admin_12345!");
            await admin.PutAsync($"/api/admin/users/{email}/roles/{role}", null).Json(HttpStatusCode.OK);
        }
        return (await LoginAsync(email), email);
    }

    // Creates a venue and an event that is already on sale. Price is 100 per seat.
    public async Task<SaleEvent> NewEventAsync(int seatCount = 8, int startsInHours = 240)
    {
        var (organizer, _) = await NewUserAsync("Organizer");
        var venue = await organizer.PostAsJsonAsync("/api/venues", new { name = "Hall", address = "1 Main", capacity = seatCount })
            .Json(HttpStatusCode.Created);
        var seats = await organizer.PostAsJsonAsync($"/api/venues/{venue.Id()}/seats",
            Enumerable.Range(1, seatCount).Select(n => new { section = "A", row = "1", number = n })).Json(HttpStatusCode.OK);
        var seatIds = seats.EnumerateArray().Select(s => s.Id()).ToList();
        var start = DateTimeOffset.UtcNow.AddHours(startsInHours);
        var ev = await organizer.PostAsJsonAsync("/api/events", new
        {
            venueId = venue.Id(), title = "Show", description = "d", category = "music", city = "Cairo",
            startsAt = start, endsAt = start.AddHours(2)
        }).Json(HttpStatusCode.Created);
        var path = $"/api/events/{ev.Id()}";
        await organizer.PostAsJsonAsync($"{path}/categories", new { name = "Regular", price = 100m, seatIds })
            .Json(HttpStatusCode.Created);
        await organizer.PostAsync($"{path}/publish", null).Json(HttpStatusCode.OK);
        await organizer.PostAsJsonAsync($"{path}/sales", new { opensAt = DateTimeOffset.UtcNow }).Json(HttpStatusCode.OK);
        await Eventually(async () =>
            (await organizer.GetAsync(path).Json(HttpStatusCode.OK)).GetProperty("details").GetProperty("status").GetString() == "OnSale");
        return new SaleEvent(ev.Id(), path, seatIds, organizer);
    }

    public static async Task Eventually(Func<Task<bool>> condition, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (await condition()) return;
            await Task.Delay(500);
        }
        Assert.Fail($"Condition was not met within {seconds} seconds.");
    }
}

public record SaleEvent(Guid Id, string Path, List<Guid> SeatIds, HttpClient Organizer);

public static class HttpExtensions
{
    public static async Task<JsonElement> Json(this Task<HttpResponseMessage> call, HttpStatusCode expected)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    public static Guid Id(this JsonElement e) => e.GetProperty("id").GetGuid();

    public static Task<HttpResponseMessage> ReserveAsync(this HttpClient client, SaleEvent ev, params Guid[] seatIds) =>
        client.PostAsJsonAsync($"{ev.Path}/reservations", new { seatIds });

    public static async Task<Guid> BuyAsync(this HttpClient client, SaleEvent ev, params Guid[] seatIds)
    {
        var order = await client.ReserveAsync(ev, seatIds).Json(HttpStatusCode.Created);
        var orderId = order.GetProperty("orderId").GetGuid();
        await client.PostAsync($"/api/orders/{orderId}/pay", null).Json(HttpStatusCode.OK);
        return orderId;
    }
}

[CollectionDefinition("api")]
public class ApiCollection : ICollectionFixture<TestApp> { }
