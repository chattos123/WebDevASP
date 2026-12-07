using Microsoft.EntityFrameworkCore;
using WebApplicationTest.Data;

namespace WebApplicationTest.Services
{
    // Background job that cancels unpaid orders after the payment window
    // (15 minutes) and puts the reserved stock back.
    public class PaymentExpirySweeper : BackgroundService
    {
        private readonly IServiceProvider _services;
        private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

        public PaymentExpirySweeper(IServiceProvider services) => _services = services;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _services.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    await SweepAsync(db);
                }
                catch
                {
                    // Never let a transient failure kill the background loop.
                }

                try { await Task.Delay(Interval, stoppingToken); }
                catch (TaskCanceledException) { }
            }
        }

        public static async Task SweepAsync(AppDbContext db)
        {
            var now = DateTime.UtcNow;

            // Find expired unpaid orders.
            var expired = await db.Orders
                .Include(o => o.Items)
                .Where(o => o.Status == "PendingPayment"
                         && o.PendingPaymentExpiresAt != null
                         && o.PendingPaymentExpiresAt < now)
                .ToListAsync();

            foreach (var order in expired)
            {
                await using var tx = await db.Database.BeginTransactionAsync();

                // Restock the items.
                foreach (var item in order.Items)
                {
                    await db.Products.Where(p => p.Id == item.ProductId)
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.Stock, p => p.Stock + item.Quantity));
                }

                // Cancel the order.
                order.Status = "Cancelled";
                order.PendingPaymentExpiresAt = null;
                await db.SaveChangesAsync();

                await tx.CommitAsync();
            }
        }
    }
}
