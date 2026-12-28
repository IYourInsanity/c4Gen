using Acme.Shared.Contracts;

namespace Acme.History.Api;


public sealed class GoodThirtyIntegrationEventHandler(IStore store)
{
    
    public async Task HandleAsync(GoodThirtyIntegrationEvent @event, CancellationToken token)
    {
        await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
await store.AddAsync(@event, token);
    }
    
}
