{{...usings}}

namespace {{...namespace}};

public sealed class {{event}}Handler({{...services}}ILogger<{{event}}Handler> logger)
{
    public const string Queue = "{{service}}.{{event}}";
    {{...members}}

    public async Task Handle({{event}} message{{...deps}}, CancellationToken ct)
    {
        {{...body}}
    }
}
