{{...usings}}

namespace {{...namespace}};

{{...attributes}}
public sealed class {{event}}IntegrationEventHandler({{...deps}})
{
    {{...members}}
    {{...attributes}}
    public async Task HandleAsync({{event}} @event, CancellationToken token)
    {
        {{...body}}
    }
    {{...members}}
}
