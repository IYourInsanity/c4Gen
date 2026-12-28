using Acme.Shared.Contracts;

namespace Acme.History.Api;

[Audit]
public sealed class IfaceIntegrationEventHandler(IStore store) : IHandler<IfaceIntegrationEvent>
{
    private int before;

    [Transactional]
    public async Task HandleAsync(IfaceIntegrationEvent @event, CancellationToken token)
    {
        await Task.Delay(1, token);
    }

    private int after;
}
