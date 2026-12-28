{{...usings}}

namespace {{...namespace}};

{{...classAttributes}}
public sealed class {{event}}IntegrationEventHandler({{...deps}}){{...base}}
{
    {{...before}}
    public async Task HandleAsync({{event}}IntegrationEvent @event, CancellationToken token)
    {
        {{...body}}
    }
    {{...after}}
}
