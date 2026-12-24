using Acme.Shared.Contracts;
using Microsoft.Extensions.Logging;

namespace Acme.History.Api;

public sealed class PaymentRejectedHandler(ILogger<PaymentRejectedHandler> logger)
{
    public const string Queue = "history.PaymentRejected";

    public async Task Handle(PaymentCreated message, CancellationToken ct)
    {
        logger.LogInformation("Получено");
    }
}
