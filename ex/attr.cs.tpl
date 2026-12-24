public sealed class {{event}}Handler
{
    {{...attributes}}
    public async Task Handle({{event}} message{{...deps}})
    {
        {{...body}}
    }
    {{...members}}
}
