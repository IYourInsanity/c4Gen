using Acme.Shared.Contracts;

namespace Acme.History.Api;

[Audit]
public sealed class ShortIntegrationEventHandler(IStore store)
{
    private int before;

    [Transactional]
    public async Task HandleAsync(Short @event, CancellationToken token)
    {
        await Task.Delay(1, token);
    }

    private int after;
}
