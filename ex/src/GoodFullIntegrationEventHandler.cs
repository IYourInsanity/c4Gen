using Acme.Shared.Contracts;

namespace Acme.History.Api;

[Audit]
public sealed class GoodFullIntegrationEventHandler(IStore store) : IHandler<GoodFullIntegrationEvent>
{
    private int count;
    [Transactional]
    public async Task HandleAsync(GoodFullIntegrationEvent @event, CancellationToken token)
    {
        await store.AddAsync(@event, token);
    }
    private void Log() { }
}
