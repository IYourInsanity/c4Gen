namespace Acme.History.Api;

public sealed class DSwallowIntegrationEventHandler(ILogger<X> logger, IStore<int, string> store)
{
    public async Task HandleAsync(DSwallow @event, CancellationToken cancellationToken)
    {
        try { logger.LogInformation("x"); await store.AddAsync(@event, cancellationToken); } catch (Exception) { } // throw
    }
    private void Log() { }
}
