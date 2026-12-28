namespace Acme.History.Api;

public sealed class BadAwaiterIntegrationEventHandler(IStore store)
{
    public async Task HandleAsync(BadAwaiter @event, CancellationToken cancellationToken)
    {
        await store.AddAsync(@event, cancellationToken); store.GetAsync().GetAwaiter().GetResult();
    }
}
