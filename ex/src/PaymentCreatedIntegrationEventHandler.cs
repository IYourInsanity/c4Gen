namespace Acme.History.Api;

public sealed class PaymentCreatedIntegrationEventHandler(ILogger<X> logger, IStore<int, string> store)
{
    public async Task HandleAsync(PaymentCreated @event, CancellationToken cancellationToken)
    {
        // SaveChangesAsync( DateTime.Now  catch
        logger.LogInformation("x"); await store.AddAsync(@event, cancellationToken);
    }
    private void Log() { }
}
