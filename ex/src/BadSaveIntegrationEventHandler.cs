using Acme.Shared.Contracts;

namespace Acme.History.Api;


public sealed class BadSaveIntegrationEventHandler(IStore store)
{
    
    public async Task HandleAsync(BadSaveIntegrationEvent @event, CancellationToken token)
    {
        await store.AddAsync(@event, token); await store.SaveChangesAsync(token);
    }
    
}
