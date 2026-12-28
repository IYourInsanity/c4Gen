namespace Acme.History.Api;

public sealed class EDepsIntegrationEventHandler(A a, B b, C c, D d, E e, F f)
{
    public async Task HandleAsync(EDeps @event, CancellationToken cancellationToken)
    {
        logger.LogInformation("x"); await store.AddAsync(@event, cancellationToken);
    }
    private void Log() { }
}
