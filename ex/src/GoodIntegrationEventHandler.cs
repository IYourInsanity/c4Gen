namespace Acme.History.Api;

public sealed class GoodIntegrationEventHandler(IStore store)
{
    public async Task HandleAsync(Good @event, CancellationToken cancellationToken)
    {
        await store.AddAsync(@event, cancellationToken);
    }
}
