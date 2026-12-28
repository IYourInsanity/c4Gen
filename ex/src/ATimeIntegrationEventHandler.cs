namespace Acme.History.Api;

public sealed class ATimeIntegrationEventHandler(ILogger<X> logger, IStore<int, string> store)
{
    public async Task HandleAsync(ATime @event, CancellationToken cancellationToken)
    {
        logger.LogInformation("x"); await store.AddAsync(@event, cancellationToken); var t = DateTime
  .Now;
    }
    private void Log() { }
}
