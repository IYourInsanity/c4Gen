using Acme.Shared.Contracts;

namespace Acme.History.Api;

[Audit]
public sealed class FullIntegrationEventHandler(IStore store)
{
    private int before;

    [Transactional]
    public async Task HandleAsync(FullIntegrationEvent @event, CancellationToken token)
    {
        await Task.Delay(1, token);
    }

    private int after;
}
