using Acme.Shared.Contracts;

namespace Acme.History.Api;


public sealed class BadTwoIntegrationEventHandler(IStore store)
{
    
    public async Task HandleAsync(BadTwoIntegrationEvent @event, CancellationToken token)
    {
        await store.AddAsync(@event, token);
    }
    public Task HandleAsync(OtherIntegrationEvent e, CancellationToken token) => Task.CompletedTask;
}
