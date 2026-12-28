namespace Acme.History.Api;

public sealed class BadSaveIntegrationEventHandler(IStore store)
{
    public async Task HandleAsync(BadSave @event, CancellationToken cancellationToken)
    {
        await store.AddAsync(@event, cancellationToken); await store.SaveChangesAsync(cancellationToken);
    }
}
