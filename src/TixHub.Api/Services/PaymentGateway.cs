using Microsoft.EntityFrameworkCore;
using TixHub.Api.Data;

namespace TixHub.Api.Services;

public enum GatewayResult { Success, Declined, Error }

public interface IPaymentGateway
{
    Task<GatewayResult> SendAsync(string requestId, PaymentKind kind, decimal amount);
}


public class FakePaymentGateway(IServiceScopeFactory scopes) : IPaymentGateway
{
    public async Task<GatewayResult> SendAsync(string requestId, PaymentKind kind, decimal amount)
    {
        await Task.Delay(Random.Shared.Next(200, 5001));
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();

        
        var old = await db.GatewayRecords.FirstOrDefaultAsync(r => r.Id == requestId);
        if (old is not null) return old.Success ? GatewayResult.Success : GatewayResult.Declined;

        var success = true;
        if (Random.Shared.Next(100) < 20)
        {
          
            if (kind == PaymentKind.Refund || Random.Shared.Next(2) == 0) return GatewayResult.Error;
            success = false;
        }

        db.GatewayRecords.Add(new GatewayRecord { Id = requestId, Kind = kind, Amount = amount, Success = success });
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { return GatewayResult.Error; } 

        if (Random.Shared.Next(100) < 5) await Task.Delay(TimeSpan.FromSeconds(35));
        return success ? GatewayResult.Success : GatewayResult.Declined;
    }
}
