namespace Acme.History.Api;

public sealed class SuffixIntegrationEventHandler(IStore store)
{
    public async Task HandleAsync(SuffixIntegrationEvent @event, CancellationToken cancellationToken)
    {
        await store.AddAsync(@event, cancellationToken);
    }
}
