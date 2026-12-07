using Serilog.Context;

namespace WebApplicationTest.Services
{
    // Log propagation: every request gets an X-Correlation-Id. It is taken from
    // the incoming header when present (so callers/gateways can trace across
    // systems) or generated otherwise. It is pushed into Serilog's LogContext so
    // every log line written during the request carries it, and it is returned
    // in the response header. Outbox messages and the payment gateway call
    // capture the same ID so background workers can log it too.
    public class CorrelationIdMiddleware
    {
        public const string HeaderName = "X-Correlation-Id";
        public const string ItemKey = "CorrelationId";

        private readonly RequestDelegate _next;
        public CorrelationIdMiddleware(RequestDelegate next) => _next = next;

        public async Task InvokeAsync(HttpContext context)
        {
            var incoming = context.Request.Headers[HeaderName].FirstOrDefault();
            // Accept a caller-supplied ID only if it is short and printable, to avoid log injection.
            var id = !string.IsNullOrWhiteSpace(incoming) && incoming.Length <= 64 && incoming.All(c => !char.IsControl(c))
                ? incoming
                : Guid.NewGuid().ToString("N");

            context.Items[ItemKey] = id;
            context.Response.OnStarting(() =>
            {
                context.Response.Headers[HeaderName] = id;
                return Task.CompletedTask;
            });

            using (LogContext.PushProperty("CorrelationId", id))
            {
                await _next(context);
            }
        }
    }
}
