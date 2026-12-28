namespace Acme.History.Api;

public sealed class BadResultIntegrationEventHandler(IStore store)
{
    public async Task HandleAsync(BadResult @event, CancellationToken cancellationToken)
    {
        await store.AddAsync(@event, cancellationToken); var x = store.GetAsync().Result;
    }
}
