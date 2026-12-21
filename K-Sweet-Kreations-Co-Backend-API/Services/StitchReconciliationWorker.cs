using K_Sweet_Kreations_Co_Backend_API.Data;
using Microsoft.EntityFrameworkCore;
namespace K_Sweet_Kreations_Co_Backend_API.Services;

public class StitchReconciliationBatch(ApplicationDbContext db, StitchPayments payments)
{
    public async Task<int> Run(int cursor, CancellationToken cancellationToken = default)
    {
        if (!payments.Enabled) return 0;
        var cutoff = DateTime.UtcNow.AddSeconds(-15);
        var eligible = db.StitchCheckouts.AsNoTracking().Where(c =>
            (c.State == "Creating" || c.State == "Pending" || c.State == "Uncertain") && c.CreatedAt < cutoff);
        var batch = await eligible.Where(c => c.Id > cursor).OrderBy(c => c.Id).Take(10)
            .Select(c => new { c.Id, c.OrderId }).ToListAsync(cancellationToken);
        if (batch.Count == 0 && cursor > 0) batch = await eligible.OrderBy(c => c.Id).Take(10)
            .Select(c => new { c.Id, c.OrderId }).ToListAsync(cancellationToken);
        foreach (var checkout in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await payments.Check(checkout.OrderId); }
            catch (WebsiteException e) when (e.Status != 429) { /* Leave unresolved attempts for later verification or bakery review. */ }
            catch (WebsiteException e) when (e.Status == 429) { return checkout.Id; }
        }
        return batch.Count == 0 ? 0 : batch[^1].Id;
    }
}

public class StitchReconciliationWorker(IServiceScopeFactory scopes, ILogger<StitchReconciliationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        var cursor = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                cursor = await scope.ServiceProvider.GetRequiredService<StitchReconciliationBatch>().Run(cursor, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e) { logger.LogWarning("Stitch reconciliation will retry after {ErrorType}.", e.GetType().Name); }
        }
    }
}
