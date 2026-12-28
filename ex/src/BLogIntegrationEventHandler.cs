namespace Acme.History.Api;

public sealed class BLogIntegrationEventHandler(ILogger<X> logger, IStore<int, string> store)
{
    public async Task HandleAsync(BLog @event, CancellationToken cancellationToken)
    {
        await store.AddAsync(@event, cancellationToken);
    }
    private void Log() { }
}
