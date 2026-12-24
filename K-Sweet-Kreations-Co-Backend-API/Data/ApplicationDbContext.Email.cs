using K_Sweet_Kreations_Co_Backend_API.Models;
using K_Sweet_Kreations_Co_Backend_API.Services;
using Microsoft.EntityFrameworkCore;

namespace K_Sweet_Kreations_Co_Backend_API.Data;

public partial class ApplicationDbContext
{
    // Request-scoped only; captured into the guest notification before the request ends.
    public Dictionary<string, string> GuestCodesForEmail { get; } = new();
    public DbSet<EmailDelivery> EmailDeliveries { get; set; }

    public override int SaveChanges(bool acceptAllChangesOnSuccess) =>
        SaveChangesAsync(acceptAllChangesOnSuccess).GetAwaiter().GetResult();

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (emailConfiguration?.GetValue<bool>("Brevo:Enabled") != true)
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        ChangeTracker.DetectChanges();
        var events = EmailEvents.Capture(this, emailConfiguration, guestEmailProtection);
        if (events.Count == 0) return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (!acceptAllChangesOnSuccess) throw new InvalidOperationException("Email event capture requires accepting saved changes.");
        // Existing controller/payment transactions own the commit. Otherwise create one so a
        // successful order/payment can never be committed without its notification record.
        await using var transaction = Database.IsRelational() && Database.CurrentTransaction == null
            ? await Database.BeginTransactionAsync(cancellationToken) : null;
        var result = await base.SaveChangesAsync(true, cancellationToken);
        foreach (var capture in events) await capture();
        await base.SaveChangesAsync(true, cancellationToken);
        if (transaction != null) await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
