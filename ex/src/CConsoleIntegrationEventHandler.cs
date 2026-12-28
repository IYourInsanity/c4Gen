namespace Acme.History.Api;

public sealed class CConsoleIntegrationEventHandler(ILogger<X> logger, IStore<int, string> store)
{
    public async Task HandleAsync(CConsole @event, CancellationToken cancellationToken)
    {
        logger.LogInformation("x"); await store.AddAsync(@event, cancellationToken); Console.WriteLine(1);
    }
    private void Log() { }
}
