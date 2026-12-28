using Acme.Shared.Contracts;

namespace Acme.History.Api;


public class BadShapeIntegrationEventHandler(IStore store)
{
    
    public async Task HandleAsync(BadShapeIntegrationEvent @event, CancellationToken token)
    {
        await store.AddAsync(@event, token);
    }
    
}
