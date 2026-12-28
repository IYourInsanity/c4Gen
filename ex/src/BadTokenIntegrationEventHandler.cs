namespace Acme.History.Api;

public sealed class BadTokenIntegrationEventHandler(IStore store)
{
    public async Task HandleAsync(BadToken @event, CancellationToken cancellationToken)
    {
        await store.AddAsync(@event);
    }
}
