using K_Sweet_Kreations_Co_Backend_API.Data;
using Microsoft.EntityFrameworkCore;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

public class EmailDeliveryBatch(ApplicationDbContext db, BrevoEmailClient client, IConfiguration? configuration = null)
{
    public async Task<int> Run(CancellationToken cancellationToken = default)
    {
        if (!client.Ready) return 0;
        var now = DateTime.UtcNow;
        var from = configuration?.GetValue<DateTimeOffset?>("LocalPreview:EmailSendingFrom")?.UtcDateTime ?? DateTime.MinValue;
        var ids = await db.EmailDeliveries.AsNoTracking().Where(e => e.CreatedAt >= from &&
            (e.State == "Pending" || e.State == "Sending") && e.NextAttemptAt <= now)
            .OrderBy(e => e.NextAttemptAt).Select(e => e.Id).Take(10).ToListAsync(cancellationToken);
        var count = 0;
        foreach (var id in ids)
        {
            // Atomic database claim works across multiple app instances. A crashed worker's lease
            // expires, but uncertain sends are never blindly retried after provider deduplication expires.
            var claimed = await db.EmailDeliveries.Where(e => e.Id == id &&
                (e.State == "Pending" || e.State == "Sending") && e.NextAttemptAt <= now)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.State, "Sending")
                    .SetProperty(e => e.NextAttemptAt, now.AddMinutes(2)), cancellationToken);
            if (claimed == 0) continue;
            var email = await db.EmailDeliveries.AsNoTracking().SingleAsync(e => e.Id == id, cancellationToken);
            if (email.FirstAttemptAt.HasValue && email.FirstAttemptAt < now.AddMinutes(-10))
            {
                await db.EmailDeliveries.Where(e => e.Id == id).ExecuteUpdateAsync(s =>
                    s.SetProperty(e => e.State, "Uncertain").SetProperty(e => e.LastError, "Check provider logs before resending"), cancellationToken);
                continue;
            }
            await db.EmailDeliveries.Where(e => e.Id == id).ExecuteUpdateAsync(s =>
                s.SetProperty(e => e.FirstAttemptAt, e => e.FirstAttemptAt ?? now)
                    .SetProperty(e => e.Attempts, e => e.Attempts + 1), cancellationToken);
            var result = await client.Send(email, cancellationToken);
            var state = result.State is "Retry" or "Ambiguous" ? "Pending" : result.State;
            var retryAt = now + (result.RetryAfter ?? TimeSpan.FromMinutes(1));
            await db.EmailDeliveries.Where(e => e.Id == id).ExecuteUpdateAsync(s =>
                s.SetProperty(e => e.State, state).SetProperty(e => e.NextAttemptAt, retryAt)
                    .SetProperty(e => e.ProviderMessageId, result.MessageId)
                    .SetProperty(e => e.LastError, result.Error)
                    .SetProperty(e => e.FirstAttemptAt, e => result.State == "Retry" && email.FirstAttemptAt == null ? null : e.FirstAttemptAt)
                    .SetProperty(e => e.AcceptedAt, result.State == "Accepted" ? (DateTime?)now : null), cancellationToken);
            count++;
            if (result.State == "Retry") break;
        }
        return count;
    }
}

public class EmailDeliveryWorker(IServiceScopeFactory scopes, IConfiguration config, ILogger<EmailDeliveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue<bool>("Brevo:Enabled") || (config.GetValue<bool>("LocalPreview:Enabled") && !config.GetValue<bool>("LocalPreview:SendEmails"))) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<EmailDeliveryBatch>().Run(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e) { logger.LogWarning("Email delivery will retry after {ErrorType}.", e.GetType().Name); }
        }
    }
}
