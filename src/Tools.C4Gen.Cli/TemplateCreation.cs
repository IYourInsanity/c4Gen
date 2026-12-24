using System.Text.Json;
using System.Text.Json.Nodes;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Templates;

namespace Tools.C4Gen.Cli;

internal static partial class Commands
{
    private static TemplateCatalog Catalog(EngineOptions options)
    {
        if (options.Inputs.Count != 1 || !Directory.Exists(options.Inputs[0]))
            throw new C4GenException("Укажите одну существующую папку профиля.");
        var root = C4GenEngine.RootOf(options);
        return new TemplateCatalog(C4GenEngine.LoadConfig(options.ConfigPath, root).Config, root);
    }

    private static int TemplateNew(CliOptions options, CancellationToken ct)
    {
        try
        {
            var plan = Catalog(EngineOptionsOf(options, check: true)).Create(options.Name,
                options.TemplateValues!, !options.DryRun, ct);
            if (plan.Problems.Count > 0) throw new C4GenException(string.Join(Environment.NewLine, plan.Problems));
            Console.WriteLine(plan.Path);
            if (options.DryRun) Console.Write(plan.Text);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            throw new C4GenException(ex.Message);
        }
    }

    internal static JsonObject TemplateRequest(string id, EngineOptions options, JsonObject request, CancellationToken ct)
    {
        var mode = request["mode"]?.GetValue<string>();
        var catalog = Catalog(options);
        var response = new JsonObject { ["id"] = id, ["type"] = "template", ["mode"] = mode };
        if (mode == "list")
        {
            response["templates"] = JsonSerializer.SerializeToNode(catalog.List(ct), JsonSerializerOptions.Web);
            return response;
        }
        if (mode is not ("plan" or "write")) throw new C4GenException("template: укажите list, plan или write.");
        var values = request["values"]?.AsObject().ToDictionary(p => p.Key,
            p => p.Value?.GetValue<string>() ?? throw new C4GenException($"Нет значения {p.Key}")) ?? [];
        // При записи заново читаем шаблон. Путь и текст из запроса не используются.
        var plan = catalog.Create(request["name"]?.GetValue<string>(), values, mode == "write", ct);
        response["path"] = plan.Path;
        response["text"] = plan.Text;
        response["problems"] = JsonSerializer.SerializeToNode(plan.Problems);
        response["written"] = mode == "write" && plan.Problems.Count == 0;
        return response;
    }
}
