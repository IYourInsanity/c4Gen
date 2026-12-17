using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Analysis;

/// <summary>
/// Правила кода .NET (NET001–NET009) по синтаксическому дереву Roslyn — без компиляции, поэтому часть правил эвристики:
/// типы видны по именам, а не по символам. Находки складываются в <see cref="ProjectInfo.CodeIssues"/>, а в отчёт качества
/// их превращает <c>ArchitectureChecks</c> (уровни и исключения — quality в c4gen.json).
/// <list type="bullet">
/// <item>NET001 — запись в БД и публикация в одном методе без Outbox (двойная запись);</item>
/// <item>NET002 — срез (Vertical Slice) использует типы другого среза;</item>
/// <item>NET003 — публичные сеттеры у агрегата/сущности (DDD: состояние меняется только методами);</item>
/// <item>NET004 — async void;</item>
/// <item>NET005 — синхронное ожидание асинхронного кода (.Result, .Wait(), GetAwaiter().GetResult());</item>
/// <item>NET006 — SaveChanges в цикле;</item>
/// <item>NET007 — new HttpClient() вместо IHttpClientFactory;</item>
/// <item>NET008 — пустой catch;</item>
/// <item>NET009 — DateTime.Now/UtcNow вместо TimeProvider.</item>
/// </list>
/// </summary>
internal sealed class CodeRules(ProjectInfo project, ScanOptions options)
{
    /// <summary>Папки срезов: Features/&lt;срез&gt;/…, Slices/&lt;срез&gt;/…, UseCases/&lt;срез&gt;/….</summary>
    private static readonly HashSet<string> SliceRoots = new(StringComparer.OrdinalIgnoreCase) { "Features", "Slices", "UseCases", "Feature" };

    private readonly Dictionary<string, HashSet<string>> sliceTypes = new(StringComparer.Ordinal);       // тип → срезы, где объявлен
    private readonly List<(string Type, string Slice, string File, int Line)> sliceUses = [];
    private readonly HashSet<string> reported = new(StringComparer.Ordinal);

    public void Visit(SyntaxTree tree, string file)
    {
        var relative = Path.GetRelativePath(project.ProjectDir, file).Replace('\\', '/');
        var slice = SliceOf(relative);
        var root = tree.GetRoot();

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case MethodDeclarationSyntax method:
                    AsyncVoid(method, file, relative);
                    DualWrite(method, file, relative);
                    break;
                case ClassDeclarationSyntax type:
                    PublicSetters(type, file, relative);
                    if (slice is not null) Declare(type.Identifier.Text, slice);
                    break;
                case RecordDeclarationSyntax record when slice is not null:
                    Declare(record.Identifier.Text, slice);
                    break;
                case InterfaceDeclarationSyntax @interface when slice is not null:
                    Declare(@interface.Identifier.Text, slice);
                    break;
                case InvocationExpressionSyntax invocation:
                    SyncOverAsync(invocation, file, relative);
                    SaveInLoop(invocation, file, relative);
                    break;
                case MemberAccessExpressionSyntax member:
                    Result(member, file, relative);
                    Clock(member, file, relative);
                    break;
                case ObjectCreationExpressionSyntax creation when Name(creation.Type) == "HttpClient":
                    Add("NET007", file, Line(creation), $"new HttpClient() в {Member(creation)}: сокеты не переиспользуются (исчерпание портов), DNS не обновляется. Используйте IHttpClientFactory / типизированный клиент.",
                        $"{relative}|{Member(creation)}|httpclient");
                    break;
                case CatchClauseSyntax { Block.Statements.Count: 0 } @catch:
                    Add("NET008", file, Line(@catch), $"Пустой catch в {Member(@catch)}: ошибка молча проглатывается. Залогируйте её, обработайте или пробросьте дальше.",
                        $"{relative}|{Member(@catch)}|catch-{CatchType(@catch)}");
                    break;
                case IdentifierNameSyntax id when slice is not null:
                    sliceUses.Add((id.Identifier.Text, slice, file, Line(id)));
                    break;
            }
        }
    }

    /// <summary>Межфайловые правила проекта — после всех файлов.</summary>
    public void Finish()
    {
        // NET002: тип объявлен ровно в одном срезе, а используется в другом
        foreach (var group in sliceUses
                     .Where(u => sliceTypes.TryGetValue(u.Type, out var owners) && owners.Count == 1 && !owners.Contains(u.Slice))
                     .GroupBy(u => (u.Slice, Owner: sliceTypes[u.Type].First())))
        {
            var first = group.OrderBy(u => u.File, StringComparer.Ordinal).ThenBy(u => u.Line).First();
            var types = group.Select(u => u.Type).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            Add("NET002", first.File, first.Line,
                $"Срез {group.Key.Slice} использует типы среза {group.Key.Owner}: {string.Join(", ", types.Take(6))}{(types.Count > 6 ? "…" : "")}. " +
                "Срезы должны быть независимы: общее вынесите в Shared/домен, а взаимодействие — через сообщения или публичный контракт.",
                $"slice|{group.Key.Slice}|{group.Key.Owner}");
        }
    }

    // ================================================================== правила

    private void AsyncVoid(MethodDeclarationSyntax method, string file, string relative)
    {
        if (!method.Modifiers.Any(SyntaxKind.AsyncKeyword) || method.ReturnType is not PredefinedTypeSyntax { Keyword.Text: "void" }) return;
        var parameters = method.ParameterList.Parameters;
        if (parameters.Count == 2 && Name(parameters[1].Type) is { } second && second.EndsWith("EventArgs", StringComparison.Ordinal)) return; // обработчик события UI
        Add("NET004", file, Line(method), $"async void {method.Identifier.Text}: исключение уронит процесс, а вызывающий не может дождаться завершения. Верните Task.",
            $"{relative}|{method.Identifier.Text}|async-void");
    }

    /// <summary>NET001: SaveChanges и Publish/Send в одном методе, и ни одного признака Outbox.</summary>
    private void DualWrite(MethodDeclarationSyntax method, string file, string relative)
    {
        var body = (SyntaxNode?)method.Body ?? method.ExpressionBody;
        if (body is null) return;
        var calls = body.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(i => (Call: i, Name: MethodName(i))).Where(x => x.Name is not null).ToList();
        var save = calls.FirstOrDefault(x => x.Name is "SaveChanges" or "SaveChangesAsync");
        if (save.Call is null) return;
        var publish = calls.FirstOrDefault(x => IsPublish(x.Name!) && !Receiver(x.Call).Contains("outbox", StringComparison.OrdinalIgnoreCase));
        if (publish.Call is null) return;
        var text = body.ToString();
        if (text.Contains("Outbox", StringComparison.OrdinalIgnoreCase) || text.Contains("SaveChangesAndFlushMessages", StringComparison.Ordinal)) return;
        Add("NET001", file, Line(publish.Call),
            $"{method.Identifier.Text}: SaveChanges и {publish.Name} в одном методе без Outbox — при сбое между ними событие потеряется или уйдёт без записи. " +
            "Публикуйте через Outbox (Wolverine: IDbContextOutbox / SaveChangesAndFlushMessagesAsync, MassTransit: EF Outbox).",
            $"{relative}|{method.Identifier.Text}|dual-write");
    }

    private void PublicSetters(ClassDeclarationSyntax type, string file, string relative)
    {
        if (type.BaseList is null || !type.BaseList.Types.Any(b => IsAggregateBase(Name(b.Type)))) return;
        var open = type.Members.OfType<PropertyDeclarationSyntax>()
            .Where(p => p.Modifiers.Any(SyntaxKind.PublicKeyword) && !p.Modifiers.Any(SyntaxKind.StaticKeyword))
            .Where(p => p.AccessorList?.Accessors.Any(a => a.IsKind(SyntaxKind.SetAccessorDeclaration) && a.Modifiers.Count == 0) == true)
            .Select(p => p.Identifier.Text)
            .ToList();
        if (open.Count == 0) return;
        Add("NET003", file, Line(type),
            $"{type.Identifier.Text} — агрегат/сущность с публичными сеттерами ({string.Join(", ", open.Take(6))}{(open.Count > 6 ? "…" : "")}): инварианты можно обойти снаружи. " +
            "Сделайте сеттеры private/init, а изменения — методами домена.",
            $"{relative}|{type.Identifier.Text}|setters");
    }

    private void SyncOverAsync(InvocationExpressionSyntax invocation, string file, string relative)
    {
        // x.GetAwaiter().GetResult(), task.Wait()
        if (invocation.Expression is not MemberAccessExpressionSyntax member) return;
        var name = member.Name.Identifier.Text;
        var blocking = name == "GetResult" && member.Expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "GetAwaiter" } }
                       || name == "Wait" && invocation.ArgumentList.Arguments.Count == 0 && member.Expression is InvocationExpressionSyntax inner && MethodName(inner)?.EndsWith("Async", StringComparison.Ordinal) == true;
        if (blocking)
            Add("NET005", file, Line(invocation), $"Синхронное ожидание ({name}) в {Member(invocation)}: блокирует поток пула, под нагрузкой — взаимоблокировки и голодание потоков. Используйте await.",
                $"{relative}|{Member(invocation)}|block-{name}");
    }

    /// <summary>FooAsync().Result</summary>
    private void Result(MemberAccessExpressionSyntax member, string file, string relative)
    {
        if (member.Name.Identifier.Text != "Result" || member.Expression is not InvocationExpressionSyntax call) return;
        if (MethodName(call)?.EndsWith("Async", StringComparison.Ordinal) != true) return;
        Add("NET005", file, Line(member), $"Синхронное ожидание (.Result) в {Member(member)}: блокирует поток пула, под нагрузкой — взаимоблокировки и голодание потоков. Используйте await.",
            $"{relative}|{Member(member)}|block-Result");
    }

    private void SaveInLoop(InvocationExpressionSyntax invocation, string file, string relative)
    {
        if (MethodName(invocation) is not ("SaveChanges" or "SaveChangesAsync")) return;
        for (var current = invocation.Parent; current is not null; current = current.Parent)
        {
            if (current is LambdaExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax) return;
            if (current is ForEachStatementSyntax or ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax)
            {
                Add("NET006", file, Line(invocation), $"SaveChanges в цикле ({Member(invocation)}): отдельная транзакция и запрос к БД на каждую итерацию, частичная запись при сбое. Сохраняйте один раз после цикла.",
                    $"{relative}|{Member(invocation)}|save-in-loop");
                return;
            }
        }
    }

    private void Clock(MemberAccessExpressionSyntax member, string file, string relative)
    {
        if (member.Expression is not IdentifierNameSyntax { Identifier.Text: "DateTime" or "DateTimeOffset" } type) return;
        if (member.Name.Identifier.Text is not ("Now" or "UtcNow")) return;
        // одна находка на файл: правило про подход, а не про каждую строку
        Add("NET009", file, Line(member), $"{type.Identifier.Text}.{member.Name.Identifier.Text} в {Path.GetFileName(file)}: время нельзя подменить в тестах, а Now зависит от пояса сервера. Внедрите TimeProvider (.NET 8+).",
            $"{relative}|clock");
    }

    // ================================================================== помощники

    private void Declare(string type, string slice)
    {
        if (!sliceTypes.TryGetValue(type, out var set)) sliceTypes[type] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        set.Add(slice);
    }

    private void Add(string rule, string file, int line, string message, string key)
    {
        if (reported.Add(rule + "|" + key)) project.CodeIssues.Add(new CodeIssue(rule, file, line, message, $"{project.Name}|{key}"));
    }

    private bool IsPublish(string name)
    {
        var bare = name.EndsWith("Async", StringComparison.Ordinal) ? name[..^5] : name;
        return options.PublishMethods.Contains(bare);
    }

    /// <summary>«Entity», «Entity&lt;Guid&gt;», «AggregateRoot», «BaseAggregate», «IAggregateRoot».</summary>
    private static bool IsAggregateBase(string? name) =>
        name is not null && (name is "Entity" or "BaseEntity" or "DomainEntity" || name.Contains("Aggregate", StringComparison.Ordinal));

    private static string? SliceOf(string relative)
    {
        var parts = relative.Split('/');
        for (var i = 0; i < parts.Length - 2; i++)
            if (SliceRoots.Contains(parts[i])) return parts[i + 1];
        return null;
    }

    private static string? Name(TypeSyntax? type) => type switch
    {
        IdentifierNameSyntax id => id.Identifier.Text,
        GenericNameSyntax generic => generic.Identifier.Text,
        QualifiedNameSyntax qualified => Name(qualified.Right),
        _ => null,
    };

    private static string? MethodName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
        IdentifierNameSyntax id => id.Identifier.Text,
        GenericNameSyntax generic => generic.Identifier.Text,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.Text,
        _ => null,
    };

    private static string Receiver(InvocationExpressionSyntax invocation) =>
        invocation.Expression is MemberAccessExpressionSyntax member ? member.Expression.ToString() : "";

    private static string CatchType(CatchClauseSyntax node) => node.Declaration?.Type.ToString() ?? "all";

    /// <summary>Имя метода/свойства, где находится узел (для сообщения и стабильного ключа без номера строки).</summary>
    private static string Member(SyntaxNode node)
    {
        foreach (var ancestor in node.Ancestors())
        {
            switch (ancestor)
            {
                case MethodDeclarationSyntax m: return m.Identifier.Text;
                case ConstructorDeclarationSyntax c: return c.Identifier.Text + "()";
                case PropertyDeclarationSyntax p: return p.Identifier.Text;
                case LocalFunctionStatementSyntax l: return l.Identifier.Text;
                case TypeDeclarationSyntax t: return t.Identifier.Text;
            }
        }
        return "(верхний уровень)";
    }

    private static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
}
