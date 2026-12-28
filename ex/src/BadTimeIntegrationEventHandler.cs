using Acme.Shared.Contracts;

namespace Acme.History.Api;


public sealed class BadTimeIntegrationEventHandler(IStore store)
{
    
    public async Task HandleAsync(BadTimeIntegrationEvent @event, CancellationToken token)
    {
        var now = DateTime.Now; await store.AddAsync(@event, token);
    }
    
}
