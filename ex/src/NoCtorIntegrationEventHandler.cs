using Acme.Shared.Contracts;

namespace Acme.History.Api;

[Audit]
public sealed class NoCtorIntegrationEventHandler
{
    private int before;

    [Transactional]
    public async Task HandleAsync(NoCtorIntegrationEvent @event, CancellationToken token)
    {
        await Task.Delay(1, token);
    }

    private int after;
}
