using Acme.Shared.Contracts;

namespace Acme.History.Api;


public sealed class GoodPlainIntegrationEventHandler(IStore store)
{
    
    public async Task HandleAsync(GoodPlainIntegrationEvent @event, CancellationToken token)
    {
        await store.AddAsync(@event, token);
    }
    
}
