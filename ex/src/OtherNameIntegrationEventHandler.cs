using Acme.Shared.Contracts;

namespace Acme.History.Api;

[Audit]
public sealed class OtherNameIntegrationEventHandler(IStore store)
{
    private int before;

    [Transactional]
    public async Task HandleAsync(OtherNameIntegrationEvent @event, CancellationToken ct)
    {
        await Task.Delay(1, ct);
    }

    private int after;
}
