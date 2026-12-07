using Microsoft.EntityFrameworkCore;
using WebApplicationTest.Data;

namespace WebApplicationTest.Services
{
    // Emails are saved as outbox rows in the same transaction as the change.
    // This background worker sends pending rows and retries failures.
    public interface IEmailSender
    {
        Task SendAsync(string type, string payloadJson);
    }

    // Mock email sender: logs instead of sending. Replace with a real sender in production.
    public class LoggingEmailSender : IEmailSender
    {
        private readonly ILogger<LoggingEmailSender> _logger;
        public LoggingEmailSender(ILogger<LoggingEmailSender> logger) => _logger = logger;

        public Task SendAsync(string type, string payloadJson)
        {
            _logger.LogInformation("[EmailOutbox] Sending {Type}: {Payload}", type, payloadJson);
            return Task.CompletedTask;
        }
    }

    public class EmailOutboxDispatcher : BackgroundService
    {
        private readonly IServiceProvider _services;
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
        private const int MaxAttempts = 5;

        public EmailOutboxDispatcher(IServiceProvider services) => _services = services;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _services.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var mail = scope.ServiceProvider.GetRequiredService<IEmailSender>();
                    await DrainAsync(db, mail);
                }
                catch
                {
                    // Never let a transient failure kill the background loop.
                }

                try { await Task.Delay(Interval, stoppingToken); }
                catch (TaskCanceledException) { }
            }
        }

        public static async Task DrainAsync(AppDbContext db, IEmailSender mail)
        {
            var pending = await db.OutboxMessages
                .Where(m => !m.Processed && m.Attempts < MaxAttempts)
                .OrderBy(m => m.CreatedAt)
                .Take(50)
                .ToListAsync();

            foreach (var msg in pending)
            {
                try
                {
                    await mail.SendAsync(msg.Type, msg.Payload);
                    msg.Processed = true;
                }
                catch
                {
                    msg.Attempts++;
                }
            }

            if (pending.Count > 0)
                await db.SaveChangesAsync();
        }
    }
}
