{{...usings}}

namespace {{...namespace}};

{{...classAttributes}}
public sealed class {{event}}IntegrationEventHandler({{...deps}}){{...base}}
{
    {{...before}}
    public async Task HandleAsync({{event}} @event, CancellationToken cancellationToken)
    {
        {{...body}}
    }
    {{...after}}
}
