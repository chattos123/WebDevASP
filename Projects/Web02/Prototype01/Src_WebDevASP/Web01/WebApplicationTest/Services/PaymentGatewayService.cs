namespace WebApplicationTest.Services
{
    public record AuthorizeResult(string TransactionRef, bool Success);

    // Simulates an external Payment Gateway call. In the sequence diagram this
    // step happens with NO database transaction open (external I/O must never
    // hold a DB lock), which is why OrdersController calls this *outside* of
    // any `BeginTransactionAsync()` block.
    public class PaymentGatewayService
    {
        public async Task<AuthorizeResult> AuthorizeAsync(string idempotencyKey, decimal amount)
        {
            // Simulate network latency to the gateway.
            await Task.Delay(150);

            // Deterministic pseudo transaction ref derived from the idempotency
            // key so repeated calls with the same key are easy to reason about
            // in logs/tests (the real dedupe guarantee comes from the unique
            // index on Payment.IdempotencyKey in the database, not from here).
            var transactionRef = "TXN-" + idempotencyKey[..Math.Min(8, idempotencyKey.Length)].ToUpperInvariant();
            return new AuthorizeResult(transactionRef, true);
        }
    }
}
