using Acme.Shared.Contracts;
using Microsoft.Extensions.Logging;

namespace Acme.History.Api;

public sealed class PaymentCancelledHandler(HistoryDbContext db, ILogger<PaymentCancelledHandler> logger)
{
    public const string Queue = "billing.PaymentCancelled";

    public async Task Handle(PaymentCancelled message, CancellationToken ct)
    {
        db.Add(new Entry(message.Id, DateTime.Now));
        await db.SaveChangesAsync(ct);
    }
}
