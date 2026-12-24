using Acme.Shared.Contracts;
using Microsoft.Extensions.Logging;

namespace Acme.History.Api;

/// <summary>Пишет платёж в историю.</summary>
public sealed class PaymentCreatedHandler(IHistoryStore store, ILogger<PaymentCreatedHandler> logger)
{
    public const string Queue = "history.PaymentCreated";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task Handle(PaymentCreated message, TimeProvider clock, CancellationToken ct)
    {
        logger.LogInformation("Получено {Event}", nameof(PaymentCreated));
        await store.AppendAsync(message, clock.GetUtcNow(), ct);
    }
}
