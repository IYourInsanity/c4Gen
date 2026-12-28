using Acme.Shared.Contracts;

namespace Acme.History.Api;


public sealed class BadLongIntegrationEventHandler(IStore store)
{
    
    public async Task HandleAsync(BadLongIntegrationEvent @event, CancellationToken token)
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
await store.AddAsync(@event, token);
    }
    
}
