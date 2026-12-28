namespace Acme.History.Api;

public sealed class FPublicIntegrationEventHandler(ILogger<X> logger, IStore<int, string> store)
{
    public async Task HandleAsync(FPublic @event, CancellationToken cancellationToken)
    {
        logger.LogInformation("x"); await store.AddAsync(@event, cancellationToken);
    }
    public void X() { }
}
