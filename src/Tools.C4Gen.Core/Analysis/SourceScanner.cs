using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Analysis;

internal sealed record ScanOptions(
    IReadOnlySet<string> PublishMethods,
    IReadOnlySet<string> HandlerMethods,
    IReadOnlySet<string> HttpClientMethods,
    IReadOnlySet<string> TypeMarkers)
{
    /// <summary>Способы поиска code из реестра: ключ способа → фрагмент с масками (ищется текстом по файлам проекта).</summary>
    public IReadOnlyList<(string Key, string Snippet)> CodeMarkers { get; init; } = [];
}

internal static class InterfaceNames
{
    public const string Rest = "REST API";
    public const string MinimalApi = "Minimal API";
    public const string Grpc = "gRPC";
    public const string SignalR = "SignalR";
    public const string Background = "Background jobs";
    public const string Consumer = "Message consumer";
}

/// <summary>
/// Синтаксический (без компиляции) разбор C#: находит потребителей/издателей сообщений,
/// gRPC-серверы и клиенты, HTTP-клиенты, DbContext'ы и публичные интерфейсы контейнера.
/// </summary>
internal sealed class SourceScanner(ScanOptions options)
{
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.None);

    /// <summary>Сгенерированный код (obj, *.g.cs, *.Designer.cs, миграции EF) правилами кода не проверяется.</summary>
    internal static bool IsGenerated(string file)
    {
        var name = Path.GetFileName(file);
        var normalized = file.Replace('\\', '/');
        return name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) || normalized.Contains("/Migrations/", StringComparison.OrdinalIgnoreCase);
    }

    public void Scan(ProjectInfo project)
    {
        project.CodeIssues.Clear();
        var rules = new CodeRules(project, options);
        foreach (var file in project.SourceFiles)
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var tree = CSharpSyntaxTree.ParseText(text, ParseOptions, file);
            new FactWalker(project, file, options).Visit(tree.GetRoot());
            if (!IsGenerated(file)) CodeSnippets.Find(text, file, options.CodeMarkers, project.Facts);
            if (!IsGenerated(file)) rules.Visit(tree, file);
        }
        rules.Finish();

        var distinct = project.Facts.Distinct().ToList();
        project.Facts.Clear();
        project.Facts.AddRange(distinct);
    }
}

internal sealed class FactWalker(ProjectInfo project, string file, ScanOptions options) : CSharpSyntaxWalker
{
    private readonly List<SourceFact> facts = project.Facts;

    /// <summary>Обёртки, внутри которых лежит настоящий тип сообщения.</summary>
    private static readonly HashSet<string> Wrappers = new(StringComparer.Ordinal) { "Batch", "ConsumeContext", "Task", "IEnumerable", "IReadOnlyList", "List" };

    /// <summary>
    /// Использование типов/методов из match.types ресурсов — работает, даже если драйвер спрятан
    /// за собственной обёрткой из NuGet-пакета.
    /// </summary>
    public override void VisitIdentifierName(IdentifierNameSyntax node)
    {
        if (options.TypeMarkers.Contains(node.Identifier.Text)) Add(FactKind.TypeRef, node.Identifier.Text, at: node);
        base.VisitIdentifierName(node);
    }

    public override void VisitGenericName(GenericNameSyntax node)
    {
        if (options.TypeMarkers.Contains(node.Identifier.Text)) Add(FactKind.TypeRef, node.Identifier.Text, at: node);
        VisitGenericNameCore(node);
    }

    private static readonly HashSet<string> MinimalApiMethods = new(StringComparer.Ordinal)
        { "MapGet", "MapPost", "MapPut", "MapDelete", "MapPatch", "MapMethods" };

    private static int LineOf(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    /// <summary>Факт с номером строки (доказательство для отчёта и explain).</summary>
    private void Add(FactKind kind, string? value, string? detail = null, SyntaxNode? at = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var line = at is null ? 0 : at.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        facts.Add(new SourceFact(kind, value, file, detail, Line: line));
    }

    // ---------- Типы ----------

    public override void VisitClassDeclaration(ClassDeclarationSyntax node)
    {
        HandleType(node);
        base.VisitClassDeclaration(node);
    }

    public override void VisitRecordDeclaration(RecordDeclarationSyntax node)
    {
        HandleType(node);
        base.VisitRecordDeclaration(node);
    }

    public override void VisitInterfaceDeclaration(InterfaceDeclarationSyntax node)
    {
        RecordBases(node);
        base.VisitInterfaceDeclaration(node);
    }

    private void RecordBases(TypeDeclarationSyntax node)
    {
        if (node.BaseList is null) return;
        var name = node.Identifier.Text;
        if (!project.TypeBases.TryGetValue(name, out var set)) project.TypeBases[name] = set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var baseType in node.BaseList.Types)
            if (Rightmost(baseType.Type) is { } baseName) set.Add(baseName);
    }

    private void HandleType(TypeDeclarationSyntax node)
    {
        RecordBases(node);
        var isAbstract = node.Modifiers.Any(m => m.IsKind(SyntaxKind.AbstractKeyword));

        if (node.AttributeLists.SelectMany(a => a.Attributes).Any(a => Rightmost(a.Name) is "ApiController" or "ApiControllerAttribute"))
            Add(FactKind.Interface, InterfaceNames.Rest);

        if (node.BaseList is null) return;

        foreach (var baseType in node.BaseList.Types)
        {
            var type = baseType.Type;
            var name = Rightmost(type);
            if (name is null) continue;

            if (name is "IConsumer" or "IJobConsumer")
            {
                if (!isAbstract && LastTypeArgument(type) is { } arg) Add(FactKind.Consumes, Message(arg), at: node);
            }
            else if (name is "ControllerBase" or "Controller")
            {
                Add(FactKind.Interface, InterfaceNames.Rest);
            }
            else if (name is "BackgroundService" or "IHostedService")
            {
                Add(FactKind.Interface, InterfaceNames.Background);
            }
            else if (name == "Hub")
            {
                Add(FactKind.Interface, InterfaceNames.SignalR);
            }

            if (!isAbstract && IsDbContext(name))
                Add(FactKind.DbContext, node.Identifier.Text, at: node);

            // gRPC-сервер: class FooService : Foo.FooBase
            if (type is QualifiedNameSyntax q && Rightmost(q.Left) is { } left && q.Right.Identifier.Text == left + "Base")
            {
                Add(FactKind.GrpcServer, left, at: node);
                Add(FactKind.Interface, InterfaceNames.Grpc);
            }
        }
    }

    private static bool IsDbContext(string baseName) =>
        !(baseName.Length > 1 && baseName[0] == 'I' && char.IsUpper(baseName[1])) // интерфейсы IAppDbContext не считаем
        && (baseName == "DbContext"
        || baseName.StartsWith("IdentityDbContext", StringComparison.Ordinal)
        || baseName.EndsWith("DbContext", StringComparison.Ordinal));

    // ---------- Использование типов ----------

    private void VisitGenericNameCore(GenericNameSyntax node)
    {
        var last = node.TypeArgumentList.Arguments.LastOrDefault();
        if (last is not null)
        {
            switch (node.Identifier.Text)
            {
                case "ITopicProducer":
                    Add(FactKind.Publishes, Message(last), at: node);
                    break;
                case "IRequestClient":
                    Add(FactKind.Requests, Message(last), at: node);
                    break;
            }
        }
        base.VisitGenericName(node);
    }

    public override void VisitQualifiedName(QualifiedNameSyntax node)
    {
        // gRPC-клиент: Foo.FooClient (в т.ч. AddGrpcClient<Foo.FooClient>, new Foo.FooClient(channel))
        if (node.Right is IdentifierNameSyntax right
            && Rightmost(node.Left) is { } left
            && left != "Http"
            && right.Identifier.Text == left + "Client")
        {
            Add(FactKind.GrpcClient, left, at: node);
        }
        base.VisitQualifiedName(node);
    }

    // ---------- Кандидаты в события (фильтруются позже по наследникам IntegrationEvent) ----------

    public override void VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        if (options.HandlerMethods.Contains(node.Identifier.Text) && node.ParameterList.Parameters.FirstOrDefault()?.Type is { } paramType)
        {
            var inner = Unwrap(paramType);
            if (inner is not null && !IsTypeParameter(inner) && Rightmost(inner) is { } message)
                project.HandledTypes.Add((message, file, LineOf(node)));
        }
        base.VisitMethodDeclaration(node);
    }

    public override void VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
    {
        if (Rightmost(node.Type) is "RouteConfig" or "ClusterConfig" && node.Initializer is not null)
            HandleYarpCodeConfig(node, Rightmost(node.Type)!);

        if (node.Type is not GenericNameSyntax && Rightmost(node.Type) is { } name && !InsideOwnType(node, name))
            project.CreatedTypes.Add((name, file, LineOf(node)));
        base.VisitObjectCreationExpression(node);
    }

    public override void VisitImplicitObjectCreationExpression(ImplicitObjectCreationExpressionSyntax node)
    {
        // OrderCreated evt = new(...);
        if (node.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }
            && !declaration.Type.IsVar
            && Rightmost(declaration.Type) is { } name
            && !InsideOwnType(node, name))
            project.CreatedTypes.Add((name, file, LineOf(node)));
        base.VisitImplicitObjectCreationExpression(node);
    }

    /// <summary>YARP, сконфигурированный в коде: new RouteConfig { RouteId, ClusterId, Match = new RouteMatch { Path } }, new ClusterConfig { … Address }.</summary>
    private void HandleYarpCodeConfig(ObjectCreationExpressionSyntax node, string typeName)
    {
        string? Assigned(SyntaxNode scope, string property) => scope.DescendantNodes()
            .OfType<AssignmentExpressionSyntax>()
            .Where(a => a.Left is IdentifierNameSyntax id && id.Identifier.Text == property)
            .Select(a => Literal(a.Right))
            .FirstOrDefault(v => v is not null);

        var initializer = node.Initializer!;
        var clusterId = Assigned(initializer, "ClusterId");
        if (typeName == "RouteConfig")
        {
            var routeId = Assigned(initializer, "RouteId");
            var path = Assigned(initializer, "Path");
            // всё из переменных (маршруты строятся по конфигу) — в коде ничего нет, маршруты найдутся в appsettings
            if (routeId is null && clusterId is null && path is null) return;
            project.GatewayRoutes.Add(new GatewayRoute(routeId ?? clusterId ?? path ?? "code", clusterId, path, path, file, "YARP (code)"));
            return;
        }

        foreach (var address in initializer.DescendantNodes()
                     .OfType<AssignmentExpressionSyntax>()
                     .Where(a => a.Left is IdentifierNameSyntax id && id.Identifier.Text == "Address")
                     .Select(a => Literal(a.Right))
                     .OfType<string>())
            project.AddClusterAddress(clusterId ?? "code", address);
    }

    /// <summary>Только строковый литерал (адреса из настроек угадывать не пытаемся).</summary>
    private static string? Literal(ExpressionSyntax expression) =>
        expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression) ? literal.Token.ValueText : null;

    /// <summary>Создание внутри самого типа (фабрика в контракте) — не публикация.</summary>
    private static bool InsideOwnType(SyntaxNode node, string typeName) =>
        node.Ancestors().OfType<BaseTypeDeclarationSyntax>().Any(t => t.Identifier.Text == typeName);

    // ---------- Вызовы ----------

    public override void VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        var (name, typeArgs, receiver) = Callee(node);
        if (name is not null) HandleInvocation(node, name, typeArgs, receiver);

        // Статическая фабрика: OrderCreated.Create(...)
        if (receiver is IdentifierNameSyntax typeName
            && typeName.Identifier.Text.Length > 0
            && char.IsUpper(typeName.Identifier.Text[0])
            && !InsideOwnType(node, typeName.Identifier.Text))
            project.CreatedTypes.Add((typeName.Identifier.Text, file, LineOf(node)));
        base.VisitInvocationExpression(node);
    }

    private void HandleInvocation(InvocationExpressionSyntax node, string name, TypeArgumentListSyntax? typeArgs, ExpressionSyntax? receiver)
    {
        var args = node.ArgumentList.Arguments;
        var firstTypeArg = typeArgs?.Arguments.FirstOrDefault();
        var lastTypeArg = typeArgs?.Arguments.LastOrDefault();

        // Publish / PublishAsync, Send / SendAsync: Wolverine и MassTransit называют одно и то же по-разному —
        // в настройках достаточно имени без Async
        if (options.PublishMethods.Contains(name)
            || (name.EndsWith("Async", StringComparison.Ordinal) && options.PublishMethods.Contains(name[..^"Async".Length])))
        {
            if (IsNotBusReceiver(receiver)) return;
            string? message = null;
            if (lastTypeArg is not null) message = Message(lastTypeArg);
            else if (args.Count > 0 && args[0].Expression is ObjectCreationExpressionSyntax creation) message = Message(creation.Type);
            if (message is not null && NotMessages.Contains(message)) return; // httpClient.SendAsync(new HttpRequestMessage(…))
            Add(FactKind.Publishes, message, at: node);
            return;
        }

        if (options.HttpClientMethods.Contains(name))
        {
            var client = firstTypeArg is not null ? Rightmost(firstTypeArg) : StringArg(args);
            Add(FactKind.HttpClient, client, name == "AddRefitClient" ? "refit" : "httpclient", node);
            return;
        }

        switch (name)
        {
            case "AddProducer" when lastTypeArg is not null: // MassTransit Kafka rider
                Add(FactKind.Publishes, Message(lastTypeArg), StringArg(args), node);
                break;
            case "TopicEndpoint" when lastTypeArg is not null:
                Add(FactKind.Consumes, Message(lastTypeArg), StringArg(args), node);
                break;
            case "MapControllers":
                Add(FactKind.Interface, InterfaceNames.Rest);
                break;
            case "MapGrpcService":
                Add(FactKind.Interface, InterfaceNames.Grpc);
                break;
            case "MapHub":
                Add(FactKind.Interface, InterfaceNames.SignalR);
                break;
            default:
                if (MinimalApiMethods.Contains(name)) Add(FactKind.Interface, InterfaceNames.MinimalApi);
                break;
        }
    }

    /// <summary>MediatR тоже называет метод Send — его не считаем публикацией в брокер.</summary>
    /// <summary>
    /// Send/Publish не у шины: медиатор (MediatR ISender/IMediator), HTTP-клиент, почта, сокеты, клиенты хаба SignalR (Clients.All.SendAsync).
    /// Синтаксически — по имени получателя.
    /// </summary>
    private static bool IsNotBusReceiver(ExpressionSyntax? receiver)
    {
        if (receiver is null) return false;
        var text = receiver.ToString();
        return NotBusReceivers.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] NotBusReceivers = ["mediator", "sender", "http", "smtp", "mail", "socket", "clients"];

    /// <summary>Типы, которые отправляют через Send/SendAsync, но это не сообщения шины.</summary>
    private static readonly HashSet<string> NotMessages = new(StringComparer.Ordinal)
    {
        "HttpRequestMessage", "HttpResponseMessage", "HttpContent", "StringContent", "MailMessage", "MimeMessage",
    };

    private static (string? Name, TypeArgumentListSyntax? TypeArgs, ExpressionSyntax? Receiver) Callee(InvocationExpressionSyntax node) =>
        node.Expression switch
        {
            MemberAccessExpressionSyntax m => (m.Name.Identifier.Text, (m.Name as GenericNameSyntax)?.TypeArgumentList, m.Expression),
            MemberBindingExpressionSyntax b => (b.Name.Identifier.Text, (b.Name as GenericNameSyntax)?.TypeArgumentList, null),
            GenericNameSyntax g => (g.Identifier.Text, g.TypeArgumentList, null),
            IdentifierNameSyntax i => (i.Identifier.Text, null, null),
            _ => (null, null, null),
        };

    // ---------- Хелперы ----------

    private static string? StringArg(SeparatedSyntaxList<ArgumentSyntax> args) =>
        args.Count == 0 ? null : StringValue(args[0].Expression);

    private static string? StringValue(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
        InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } nameOf
            when nameOf.ArgumentList.Arguments.Count == 1 => nameOf.ArgumentList.Arguments[0].Expression switch
            {
                MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
                IdentifierNameSyntax id => id.Identifier.Text,
                var other => other.ToString(),
            },
        MemberAccessExpressionSyntax member => member.ToString(),
        _ => null,
    };

    private static string? Rightmost(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
        SimpleNameSyntax s => s.Identifier.Text,
        _ => null,
    };

    private static GenericNameSyntax? AsGeneric(TypeSyntax type) => type switch
    {
        GenericNameSyntax g => g,
        QualifiedNameSyntax { Right: GenericNameSyntax g } => g,
        AliasQualifiedNameSyntax { Name: GenericNameSyntax g } => g,
        _ => null,
    };

    private static TypeSyntax? LastTypeArgument(TypeSyntax type) => AsGeneric(type)?.TypeArgumentList.Arguments.LastOrDefault();

    /// <summary>Имя типа сообщения: разворачивает Batch&lt;T&gt;/ConsumeContext&lt;T&gt;, отбрасывает generic-параметры и Fault.</summary>
    private static string? Message(TypeSyntax type)
    {
        var inner = Unwrap(type);
        if (inner is null || IsTypeParameter(inner)) return null;
        return Rightmost(inner);
    }

    private static TypeSyntax? Unwrap(TypeSyntax type)
    {
        while (true)
        {
            switch (type)
            {
                case NullableTypeSyntax nullable:
                    type = nullable.ElementType;
                    continue;
                case ArrayTypeSyntax array:
                    type = array.ElementType;
                    continue;
                case PredefinedTypeSyntax:
                    return null;
            }

            var generic = AsGeneric(type);
            if (generic is null) return type;
            if (generic.Identifier.Text == "Fault") return null;
            if (Wrappers.Contains(generic.Identifier.Text) && generic.TypeArgumentList.Arguments.Count > 0)
            {
                type = generic.TypeArgumentList.Arguments.Last();
                continue;
            }
            return type;
        }
    }

    private static bool IsTypeParameter(TypeSyntax type)
    {
        if (type is not IdentifierNameSyntax id) return false;
        var name = id.Identifier.Text;
        foreach (var ancestor in type.Ancestors())
        {
            var list = ancestor switch
            {
                TypeDeclarationSyntax t => t.TypeParameterList,
                MethodDeclarationSyntax m => m.TypeParameterList,
                LocalFunctionStatementSyntax l => l.TypeParameterList,
                DelegateDeclarationSyntax d => d.TypeParameterList,
                _ => null,
            };
            if (list is not null && list.Parameters.Any(p => p.Identifier.Text == name)) return true;
        }
        return false;
    }
}

/// <summary>
/// Фрагменты кода из способов поиска code: текстом по файлу, маски * (любые символы в пределах строки) и ?,
/// пробелы во фрагменте — любые пробелы в коде (в том числе ни одного). Совпадение — факт CodeMatch со строкой.
/// </summary>
internal static class CodeSnippets
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Text.RegularExpressions.Regex> Cache = new(StringComparer.Ordinal);

    public static System.Text.RegularExpressions.Regex RegexOf(string snippet) => Cache.GetOrAdd(snippet, s =>
    {
        var sb = new System.Text.StringBuilder();
        var core = s.Trim().Trim('*');
        foreach (var ch in core)
        {
            sb.Append(ch switch
            {
                '*' => "[^\\n]*?",
                '?' => "[^\\n]",
                _ when char.IsWhiteSpace(ch) => "\\s*",
                _ => System.Text.RegularExpressions.Regex.Escape(ch.ToString()),
            });
        }
        return new System.Text.RegularExpressions.Regex(sb.ToString().Replace("\\s*\\s*", "\\s*"),
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    });

    public static void Find(string text, string file, IReadOnlyList<(string Key, string Snippet)> markers, List<SourceFact> facts)
    {
        foreach (var (key, snippet) in markers)
        {
            if (string.IsNullOrWhiteSpace(snippet.Trim('*'))) continue;
            try
            {
                var offset = 0;
                var line = 1;
                var previous = 0;
                foreach (System.Text.RegularExpressions.Match match in RegexOf(snippet).Matches(text))
                {
                    while (offset < match.Index)
                        if (text[offset++] == '\n') line++;
                    if (line == previous) continue;
                    facts.Add(new SourceFact(FactKind.CodeMatch, key, file, Line: line));
                    previous = line;
                }
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                continue;
            }
        }
    }
}
