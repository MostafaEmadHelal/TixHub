using Microsoft.EntityFrameworkCore;
using TixHub.Api.Data;

namespace TixHub.Api.Services;

public class MessagingSimulator(IServiceScopeFactory scopes)
{
    public async Task<bool> SendAsync(string messageId, string recipient, string subject, byte[]? attachment)
    {
        await Task.Delay(Random.Shared.Next(100, 3001));
        if (Random.Shared.Next(100) < 10) 
            return false; 

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();

        // The same message id is never delivered twice
        if (!await db.SentRecords.AnyAsync(r => r.Id == messageId))
        {
            db.SentRecords.Add(new SentRecord { Id = messageId, Recipient = recipient, Subject = subject });
            await db.SaveChangesAsync();
        }
        return true;
    }
}
