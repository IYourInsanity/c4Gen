using Acme.Shared.Contracts;

namespace Acme.History.Api;


public sealed class BadTokenIntegrationEventHandler(IStore store)
{
    
    public async Task HandleAsync(BadTokenIntegrationEvent @event, CancellationToken token)
    {
        await store.AddAsync(@event, tokenSource);
    }
    
}
