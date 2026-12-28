namespace Acme.History.Api;

public sealed class GSaveIntegrationEventHandler(ILogger<X> logger, IStore<int, string> store)
{
    public async Task HandleAsync(GSave @event, CancellationToken cancellationToken)
    {
        logger.LogInformation("x"); await store.AddAsync(@event, cancellationToken); await store.SaveChangesAsync(cancellationToken);
    }
    private void Log() { }
}
