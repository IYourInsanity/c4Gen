using Acme.Shared.Contracts;
using Microsoft.Extensions.Logging;

namespace Acme.History.Api;

/// <summary>Пишет платёж в историю.</summary>
public sealed class PaymentArchivedHandler(IHistoryStore store, ILogger<PaymentArchivedHandler> logger)
{
    public const string Queue = "history.PaymentArchived";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task Handle(PaymentArchived message, TimeProvider clock, CancellationToken ct)
    {
        logger.LogInformation("Получено {Event}", nameof(PaymentArchived));
        store.Step(0);
        store.Step(1);
        store.Step(2);
        store.Step(3);
        store.Step(4);
        store.Step(5);
        store.Step(6);
        store.Step(7);
        store.Step(8);
        store.Step(9);
        store.Step(10);
        store.Step(11);
        store.Step(12);
        store.Step(13);
        store.Step(14);
        store.Step(15);
        store.Step(16);
        store.Step(17);
        store.Step(18);
        store.Step(19);
        await store.AppendAsync(message, clock.GetUtcNow(), ct);
    }
}
