using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MoonSharp.Interpreter;
using MoonSharp.Interpreter.Debugging;
using Tools.C4Gen.Config;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Rules;

/// <summary>Файл правил: имя (путь от папки профиля, через /) и текст.</summary>
public sealed record RuleFile(string Name, string Code);

/// <summary>Вывод правила: show | print | warn.</summary>
public sealed record RuleOutput(string Kind, string At, string Text);

/// <summary>Связь, которую объявило правило: from/to — ref элементов (dotnet:&lt;fqn&gt;, id фрагмента, rules:&lt;id&gt;, resource:&lt;id&gt;).</summary>
public sealed record RuleRelationOut(
    string From,
    string To,
    string Kind,
    string? Title,
    string? Technology,
    string? Description,
    bool Inferred,
    IReadOnlyList<EvidenceRef> Evidence,
    string At);

/// <summary>Контракт правила (provide/need): связь построит обычное сопоставление контрактов.</summary>
public sealed record RuleContract(
    bool Provide,
    string Element,
    string Kind,
    string Key,
    IReadOnlyDictionary<string, string> Attributes,
    string? Relation,
    string? Title,
    bool Inferred,
    IReadOnlyList<EvidenceRef> Evidence,
    string At);

/// <summary>Элемент, которого нет в коде (element{}): внешняя система, легаси.</summary>
public sealed record RuleElementOut(string Id, string C4, string Title, string? Parent, string? Technology, string? Description, IReadOnlyList<string> Tags, string At);

/// <summary>Поправка модели после слияния: unrelate (маски), tag, describe (ref элемента).</summary>
public sealed record RuleCorrection(string Kind, string At, string? From = null, string? To = null, string? RelationKind = null, string? Element = null, string? Text = null);

/// <summary>Итог одного link: сколько пар связано и какие ключи остались без пары.</summary>
public sealed record LinkReport(string At, int Linked, IReadOnlyList<string> UnmatchedFrom, IReadOnlyList<string> UnmatchedTo, int NoOwner, int Self);

public sealed class RuleFileResult
{
    public required string Name { get; init; }
    public string? PreviewSummary { get; internal set; }
    public List<string> PreviewFindings { get; } = [];
    public TimeSpan Elapsed { get; set; }
    /// <summary>Ошибка с файл:строка; результаты такого файла не применяются.</summary>
    public string? Error { get; set; }
    public List<RuleOutput> Output { get; } = [];
    public List<RuleRelationOut> Relations { get; } = [];
    public List<RuleContract> Contracts { get; } = [];
    public List<RuleElementOut> Elements { get; } = [];
    public List<RuleCorrection> Corrections { get; } = [];
    public List<LinkReport> Links { get; } = [];
    /// <summary>Объявления первого прохода: override, classify_messages (что и где) — для отчёта.</summary>
    public List<(string What, string At)> Declarations { get; } = [];
    public List<(string Name, string At)> Overrides { get; } = [];
    public List<string> DomainMessages { get; } = [];
    public List<string> IntegrationMessages { get; } = [];
    /// <summary>Сколько связей убрал каждый unrelate (заполняется после слияния): место → число.</summary>
    public Dictionary<string, int> Removed { get; } = new(StringComparer.Ordinal);

    /// <summary>Правило что-то дало: связи, контракты, элементы, поправки или объявления.</summary>
    public bool Produced => Relations.Count + Contracts.Count + Elements.Count + Corrections.Count + Declarations.Count > 0;

    /// <summary>Правило даёт связи вместо встроенной связки: свои связи или контракты.</summary>
    public bool Replaces => Relations.Count + Contracts.Count > 0;

    /// <summary>
    /// override без замены: встроенная связка выключена, а правило не дало ни связей, ни контрактов — ошибка в <see cref="Error"/>
    /// (0.7.22). Связка остаётся выключенной: первый проход прошёл до построения модели.
    /// </summary>
    public bool EmptyOverride { get; set; }

    /// <summary>Выключенные связки (override) без повторов — для отчёта и метки в Desktop.</summary>
    public IReadOnlyList<string> OverrideNames => Overrides.Select(o => o.Name).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
}

public sealed class RuleLimits
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Наибольший файл для read и json.</summary>
    public long MaxFileBytes { get; init; } = 5 * 1024 * 1024;
    /// <summary>Наибольшее число совпадений grep.</summary>
    public int MaxGrep { get; init; } = 10_000;
}

/// <summary>
/// Выполнение одного файла правил в песочнице MoonSharp (Lua 5.2): без io, os, debug, load*, require.
/// Файл работает как сопрограмма с AutoYieldCounter — так лимит времени прерывает и бесконечный цикл.
/// Со стороны C# — только данные и функции без обратных вызовов в Lua; удобный API — в prelude.lua.
/// <para>
/// Два режима: <c>declare</c> — первый проход до построения модели, собирает только override и classify_messages
/// (первое обращение к данным останавливает файл); <c>run</c> — обычный прогон по снимку.
/// </para>
/// </summary>
public static partial class RuleHost
{
    public const string PreludeName = "c4gen-prelude.lua";
    /// <summary>Сигнал prelude «объявления кончились» в режиме declare — не ошибка.</summary>
    private const string StopMarker = "__c4gen_declarations_end__";

    private const CoreModules Sandbox = CoreModules.Basic | CoreModules.GlobalConsts | CoreModules.TableIterators
                                        | CoreModules.Metatables | CoreModules.String | CoreModules.Table
                                        | CoreModules.ErrorHandling | CoreModules.Math | CoreModules.Bit32;

    private static readonly Lazy<string> Prelude = new(() => Resource("Tools.C4Gen.Rules.prelude.lua")
                                                             ?? throw new InvalidOperationException("prelude.lua не встроен в сборку"));

    /// <summary>Встроенный ресурс сборки Core (prelude, заготовки правил) или null.</summary>
    internal static string? Resource(string name)
    {
        using var stream = typeof(RuleHost).Assembly.GetManifestResourceStream(name);
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static RuleFileResult Run(RuleSnapshot snapshot, RuleFile file, TimeSpan timeout, CancellationToken ct = default) =>
        Run(snapshot, file, new RuleLimits { Timeout = timeout }, declare: false, ct);

    public static RuleFileResult Run(RuleSnapshot snapshot, RuleFile file, RuleLimits limits, bool declare, CancellationToken ct = default) =>
        Execute(snapshot, file, limits, declare, ct, null);

    internal static void CheckLibrary(RuleFile file, RuleFileResult result)
    {
        try
        {
            new Script(Sandbox).LoadString(file.Code, null, file.Name);
            result.PreviewSummary = "Синтаксис верен. Библиотека сама не запускается, её подключают через use.";
        }
        catch (InterpreterException ex)
        {
            result.Error = NormalizePosition(ex);
        }
    }

    internal static RuleFileResult RunTemplate(RuleFile file, RuleLimits limits, CancellationToken ct, Action<Script> register,
        RuleSnapshot? facts = null) =>
        Execute(facts ?? new RuleSnapshot(), file, limits, false, ct, register);

    private static RuleFileResult Execute(RuleSnapshot snapshot, RuleFile file, RuleLimits limits, bool declare,
        CancellationToken ct, Action<Script>? registerTemplate)
    {
        ct.ThrowIfCancellationRequested();
        var result = new RuleFileResult { Name = file.Name };
        var watch = Stopwatch.StartNew();
        var header = ScriptHeaderReader.Read(file.Name, file.Code);
        if (header.Problems.Count > 0)
        {
            result.Error = $"{file.Name}:{header.Problems[0].Line}: {header.Problems[0].Message}";
            result.Elapsed = watch.Elapsed;
            return result;
        }
        var script = new Script(Sandbox);
        script.Options.DebugPrint = _ => { };
        var session = new Session(script, snapshot, file, result, limits, declare, header.Found);
        try
        {
            if (registerTemplate is null)
            {
                session.Register();
                script.DoString(Prelude.Value, null, PreludeName);
                session.WrapApi();
            }
            else
            {
                // У шаблона нет доступа к чтению произвольных файлов профиля или изменению модели.
                session.Register(outputOnly: true);
                foreach (var name in new[] { "__files", "__read", "__json", "__grep", "__element_files" })
                    script.Globals.Set(name, DynValue.Nil);
                script.DoString(Prelude.Value, null, PreludeName);
                foreach (var name in new[] { "read", "files", "json", "grep", "link", "relate", "element",
                    "tag", "describe", "unrelate", "override", "classify_messages", "provide", "need" })
                    script.Globals.Set(name, DynValue.Nil);
                session.RegisterHeader();
                registerTemplate(script);
            }

            var function = script.LoadString(file.Code, null, file.Name);
            MoonSharpFix.RestoreCallLocations(script); // строки у вызовов-операторов (ошибка MoonSharp 2.0.0)
            Resume(script, function, session, limits, watch, ct);
        }
        catch (RuleTimeoutException ex)
        {
            result.Error = ex.Message;
        }
        catch (InterpreterException ex) when (declare && IsStop(ex))
        {
            // первый проход: дошли до данных — объявления кончились
        }
        catch (InterpreterException ex)
        {
            result.Error = session.Describe(ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Error = $"{file.Name}: {ex.Message}";
        }
        // ошибка — файл не применяется целиком: половина правила хуже, чем ничего
        if (result.Error is not null)
        {
            result.Relations.Clear();
            result.Contracts.Clear();
            result.Elements.Clear();
            result.Corrections.Clear();
        }
        result.Elapsed = watch.Elapsed;
        return result;
    }

    internal static DynValue Check(Script script, RuleSnapshot snapshot, RuleFile file, RuleLimits limits,
        DynValue function, DynValue argument, CancellationToken ct)
    {
        var session = new Session(script, snapshot, file, new RuleFileResult { Name = file.Name }, limits, false, true);
        try { return Resume(script, function, session, limits, Stopwatch.StartNew(), ct, argument); }
        catch (InterpreterException ex) { throw new FormatException(session.Describe(ex), ex); }
        catch (RuleTimeoutException ex) { throw new FormatException(ex.Message, ex); }
    }

    private static DynValue Resume(Script script, DynValue function, Session session, RuleLimits limits,
        Stopwatch watch, CancellationToken ct, params DynValue[] argument)
    {
        var coroutine = script.CreateCoroutine(function).Coroutine;
        coroutine.AutoYieldCounter = 1000;
        var state = coroutine.Resume(argument);
        while (state.Type == DataType.YieldRequest)
        {
            ct.ThrowIfCancellationRequested();
            if (watch.Elapsed > limits.Timeout)
            {
                var at = session.Locate(SafeStack(coroutine));
                throw new RuleTimeoutException($"{at}: превышен лимит времени {limits.Timeout.TotalSeconds:0.#} с — бесконечный цикл? (rules.timeoutSeconds)");
            }
            state = coroutine.Resume();
        }
        return state;
    }

    private static bool IsStop(InterpreterException ex) =>
        (ex.DecoratedMessage ?? ex.Message ?? "").Contains(StopMarker, StringComparison.Ordinal);

    private static IEnumerable<WatchItem> SafeStack(MoonSharp.Interpreter.Coroutine coroutine)
    {
        try
        {
            return coroutine.GetStackTrace(0);
        }
        catch (Exception)
        {
            return [];
        }
    }

    private sealed class RuleTimeoutException(string message) : Exception(message);

    /// <summary>Мост одного прогона: данные снимка → таблицы Lua, вызовы __emit → результат.</summary>
    private sealed partial class Session(Script script, RuleSnapshot snapshot, RuleFile file, RuleFileResult result, RuleLimits limits, bool declare, bool hasHeader)
    {
        private Dictionary<string, string>? unitNames;
        private bool headerSeen;
        private int grepCount;

        public void RegisterHeader() =>
            script.Globals.Set("script", DynValue.NewCallback((_, _) => Header(), "script"));

        public void Register(bool outputOnly = false)
        {
            var g = script.Globals;
            void Fn(string name, Func<CallbackArguments, DynValue> body) =>
                g.Set(name, DynValue.NewCallback((_, a) => body(a), name));

            Fn("__mode", _ => DynValue.NewString(declare ? "declare" : "run"));
            Fn("__stop_marker", _ => DynValue.NewString(StopMarker));
            Fn("__switches", _ => Map(RuleDirectives.Switches));
            Fn("__facts", a => Facts(Text(a, 0)));
            Fn("__fact_kinds", _ => Strings(snapshot.Facts.Select(f => f.Kind).Distinct(StringComparer.Ordinal)));
            Fn("__elements", _ => Elements());
            Fn("__units", _ => Units());
            Fn("__relations", _ => Relations());
            Fn("__users", a => Strings(snapshot.Users(Text(a, 0))));
            Fn("__glob", a => Glob(Text(a, 0), Text(a, 1)));
            Fn("__files", a => Strings(snapshot.Files(Text(a, 0))));
            Fn("__element_files", a => Strings(snapshot.ElementFiles(Text(a, 0), Text(a, 1))));
            Fn("__read", a => DynValue.NewString(Read(Text(a, 0))));
            Fn("__json", a => Json(Text(a, 0)));
            Fn("__grep", a => Grep(Text(a, 0), Text(a, 1)));
            Fn("__host", a => Host(Text(a, 0)));
            Fn("__script", _ => Header());
            // Prelude сохраняет мост локально и убирает его из глобальных имён.
            // Проверяем вид здесь, в том числе для косвенных вызовов через provide_http и другие функции.
            Fn("__emit", a =>
            {
                var kind = Text(a, 0);
                if (outputOnly && kind is not ("show" or "print" or "warn"))
                    throw new ScriptRuntimeException($"В проверках и шаблонах запрещён __emit вида «{kind}».");
                return Emit(kind, a.Count > 1 ? a[1] : DynValue.Nil);
            });
            g.Set("__where", DynValue.NewCallback((ctx, _) => DynValue.NewString(Where(ctx)), "__where"));
        }

        // ------------------------------------------------------------------ данные

        private static string Text(CallbackArguments args, int index)
        {
            if (args.Count <= index) return "";
            var v = args[index];
            return v.Type == DataType.String ? v.String : v.CastToString() ?? "";
        }

        private static DynValue Str(string? s) => s is null ? DynValue.Nil : DynValue.NewString(s);

        private DynValue Strings(IEnumerable<string> values)
        {
            var t = new Table(script);
            var i = 1;
            foreach (var v in values) t.Set(i++, DynValue.NewString(v));
            return DynValue.NewTable(t);
        }

        private DynValue Map(IEnumerable<KeyValuePair<string, string>> values)
        {
            var t = new Table(script);
            foreach (var (k, v) in values) t.Set(k, DynValue.NewString(v));
            return DynValue.NewTable(t);
        }

        private string UnitName(string id)
        {
            unitNames ??= snapshot.Units.GroupBy(u => u.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Name, StringComparer.Ordinal);
            return unitNames.GetValueOrDefault(id) ?? id;
        }

        private DynValue Facts(string kind)
        {
            var list = new Table(script);
            var i = 1;
            foreach (var f in snapshot.Facts.Where(f => kind == "all" || f.Kind == kind))
            {
                var t = new Table(script);
                t.Set("kind", DynValue.NewString(f.Kind));
                t.Set("value", DynValue.NewString(f.Value));
                t.Set("detail", Str(f.Attrs.GetValueOrDefault("detail")));
                t.Set("extra", Str(f.Attrs.GetValueOrDefault("extra")));
                t.Set("attrs", Map(f.Attrs));
                t.Set("file", Str(f.File));
                t.Set("line", DynValue.NewNumber(f.Line));
                t.Set("project", DynValue.NewString(UnitName(f.Unit)));
                t.Set("unit", DynValue.NewString(f.Unit));
                t.Set("analyzer", DynValue.NewString(f.Analyzer));
                t.Set("owner_ref", Str(f.Owner));
                list.Set(i++, DynValue.NewTable(t));
            }
            return DynValue.NewTable(list);
        }

        /// <summary>Метаданные уже прочитаны по тексту. При выполнении остаётся проверить, что блок первый и один.</summary>
        private DynValue Header()
        {
            if (!hasHeader || headerSeen)
                throw new ScriptRuntimeException("script: блок метаданных — один и в самом начале файла, до остального кода");
            headerSeen = true;
            return DynValue.Nil;
        }

        private DynValue Elements()
        {
            var list = new Table(script);
            var i = 1;
            foreach (var e in snapshot.Elements)
            {
                var t = new Table(script);
                t.Set("ref", DynValue.NewString(e.Ref));
                t.Set("id", DynValue.NewString(e.Id));
                t.Set("fqn", DynValue.NewString(e.Fqn));
                t.Set("title", DynValue.NewString(e.Title));
                t.Set("kind", DynValue.NewString(e.Kind));
                t.Set("analyzer", DynValue.NewString(e.Analyzer));
                t.Set("tags", Strings(e.Tags));
                t.Set("meta", Map(e.Meta));
                t.Set("system", Str(e.System));
                t.Set("units", Strings(e.Units));
                t.Set("projects", Strings(e.Units.Select(UnitName)));
                t.Set("hosts", Strings(e.Hosts));
                list.Set(i++, DynValue.NewTable(t));
            }
            return DynValue.NewTable(list);
        }

        private DynValue Units()
        {
            var list = new Table(script);
            var i = 1;
            foreach (var u in snapshot.Units)
            {
                var t = new Table(script);
                t.Set("id", DynValue.NewString(u.Id));
                t.Set("name", DynValue.NewString(u.Name));
                t.Set("path", DynValue.NewString(u.Path));
                t.Set("kind", DynValue.NewString(u.Kind));
                t.Set("analyzer", DynValue.NewString(u.Analyzer));
                t.Set("owner_ref", Str(u.Owner));
                t.Set("refs", Strings(u.Refs.Select(UnitName)));
                t.Set("packages", Strings(u.Packages));
                list.Set(i++, DynValue.NewTable(t));
            }
            return DynValue.NewTable(list);
        }

        private DynValue Relations()
        {
            var list = new Table(script);
            var i = 1;
            foreach (var r in snapshot.Relations)
            {
                var t = new Table(script);
                t.Set("from_ref", DynValue.NewString(r.From));
                t.Set("to_ref", DynValue.NewString(r.To));
                t.Set("kind", Str(r.Kind));
                t.Set("title", Str(r.Title));
                t.Set("inferred", DynValue.NewBoolean(r.Inferred));
                list.Set(i++, DynValue.NewTable(t));
            }
            return DynValue.NewTable(list);
        }

        private static DynValue Glob(string text, string mask)
        {
            try
            {
                return DynValue.NewBoolean(RuleGlob.IsMatch(text, mask));
            }
            catch (ArgumentException ex)
            {
                throw new ScriptRuntimeException($"маска «{mask}»: неверное регулярное выражение — {ex.Message}");
            }
            catch (RegexMatchTimeoutException)
            {
                throw new ScriptRuntimeException($"маска «{mask}»: регулярное выражение работает слишком долго");
            }
        }

        // ------------------------------------------------------------------ файлы

        /// <summary>Файл внутри папки профиля, не больше лимита; иначе ошибка правила.</summary>
        private string FileOf(string relative, string what)
        {
            var full = snapshot.Inside(relative)
                       ?? throw new ScriptRuntimeException($"{what}: «{relative}» — вне папки профиля или в bin/obj/node_modules/.git");
            if (!File.Exists(full)) throw new ScriptRuntimeException($"{what}: файл «{relative}» не найден");
            if (new FileInfo(full).Length > limits.MaxFileBytes)
                throw new ScriptRuntimeException($"{what}: «{relative}» больше {limits.MaxFileBytes / 1024 / 1024} МБ");
            return full;
        }

        private string Read(string relative) => File.ReadAllText(FileOf(relative, "read"));

        private DynValue Json(string relative)
        {
            var text = File.ReadAllText(FileOf(relative, "json"));
            try
            {
                using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                return ToLua(doc.RootElement);
            }
            catch (JsonException ex)
            {
                throw new ScriptRuntimeException($"json: «{relative}» не разобран — {ex.Message}");
            }
        }

        private DynValue ToLua(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    var t = new Table(script);
                    foreach (var p in e.EnumerateObject()) t.Set(p.Name, ToLua(p.Value));
                    return DynValue.NewTable(t);
                }
                case JsonValueKind.Array:
                {
                    var t = new Table(script);
                    var i = 1;
                    foreach (var item in e.EnumerateArray()) t.Set(i++, ToLua(item));
                    return DynValue.NewTable(t);
                }
                case JsonValueKind.String:
                    return DynValue.NewString(e.GetString() ?? "");
                case JsonValueKind.Number:
                    return DynValue.NewNumber(e.GetDouble());
                case JsonValueKind.True:
                    return DynValue.True;
                case JsonValueKind.False:
                    return DynValue.False;
                default:
                    return DynValue.Nil;
            }
        }

        /// <summary>Совпадения по строкам: file, line, text, owner_ref, project, группы [1], [2]…, match — всё совпадение.</summary>
        private DynValue Grep(string mask, string pattern)
        {
            Regex regex;
            try
            {
                regex = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException ex)
            {
                throw new ScriptRuntimeException($"grep: неверное регулярное выражение — {ex.Message}");
            }

            var list = new Table(script);
            var n = 1;
            foreach (var relative in snapshot.Files(mask))
            {
                var full = snapshot.Inside(relative);
                if (full is null || new FileInfo(full).Length > limits.MaxFileBytes) continue;
                var unit = snapshot.UnitOfFile(relative);
                var lineNo = 0;
                foreach (var line in File.ReadLines(full))
                {
                    lineNo++;
                    MatchCollection matches;
                    try
                    {
                        matches = regex.Matches(line);
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        throw new ScriptRuntimeException($"grep: регулярное выражение работает слишком долго ({relative}:{lineNo})");
                    }
                    foreach (Match m in matches)
                    {
                        if (++grepCount > limits.MaxGrep)
                        {
                            result.Output.Add(new RuleOutput("warn", file.Name, $"grep: больше {limits.MaxGrep} совпадений — остальные пропущены"));
                            return DynValue.NewTable(list);
                        }
                        var t = new Table(script);
                        t.Set("file", DynValue.NewString(relative));
                        t.Set("line", DynValue.NewNumber(lineNo));
                        t.Set("text", DynValue.NewString(line.Trim()));
                        t.Set("match", DynValue.NewString(m.Value));
                        t.Set("owner_ref", Str(unit?.Owner));
                        t.Set("project", Str(unit?.Name));
                        t.Set("unit", Str(unit?.Id));
                        for (var gi = 1; gi < m.Groups.Count; gi++)
                            t.Set(gi, m.Groups[gi].Success ? DynValue.NewString(m.Groups[gi].Value) : DynValue.Nil);
                        foreach (var name in regex.GetGroupNames().Where(x => !int.TryParse(x, out _)))
                            if (m.Groups[name].Success) t.Set(name, DynValue.NewString(m.Groups[name].Value));
                        list.Set(n++, DynValue.NewTable(t));
                    }
                }
            }
            return DynValue.NewTable(list);
        }

        private DynValue Host(string value)
        {
            var refs = snapshot.Host(value, out var inferred);
            var t = new Table(script);
            var i = 1;
            foreach (var r in refs) t.Set(i++, DynValue.NewString(r));
            t.Set("inferred", DynValue.NewBoolean(inferred));
            return DynValue.NewTable(t);
        }

        // ------------------------------------------------------------------ результат

        private DynValue Emit(string kind, DynValue payload)
        {
            if (payload.Type != DataType.Table) return DynValue.Nil;
            var t = payload.Table;
            var at = Get(t, "at") ?? file.Name;
            switch (kind)
            {
                case "relation":
                    result.Relations.Add(new RuleRelationOut(
                        Get(t, "from") ?? "",
                        Get(t, "to") ?? "",
                        Get(t, "kind") ?? "uses",
                        Get(t, "title"),
                        Get(t, "tech"),
                        Get(t, "desc"),
                        t.Get("inferred").CastToBool(),
                        EvidenceOf(t.Get("evidence")),
                        at));
                    break;
                case "provide" or "need":
                    result.Contracts.Add(new RuleContract(
                        kind == "provide",
                        Get(t, "element") ?? "",
                        Get(t, "contract") ?? "",
                        Get(t, "key") ?? "",
                        Pairs(t.Get("attrs")),
                        Get(t, "relation"),
                        Get(t, "title"),
                        t.Get("inferred").CastToBool(),
                        EvidenceOf(t.Get("evidence")),
                        at));
                    break;
                case "element":
                    result.Elements.Add(new RuleElementOut(Get(t, "id") ?? "", Get(t, "c4") ?? C4Levels.Container, Get(t, "title") ?? "",
                        Get(t, "parent"), Get(t, "tech"), Get(t, "desc"), List(t.Get("tags")), at));
                    break;
                case "unrelate":
                    result.Corrections.Add(new RuleCorrection("unrelate", at, From: Get(t, "from"), To: Get(t, "to"), RelationKind: Get(t, "kind")));
                    break;
                case "tag" or "describe":
                    result.Corrections.Add(new RuleCorrection(kind, at, Element: Get(t, "element"), Text: Get(t, "text")));
                    break;
                case "override":
                    result.Overrides.Add((Get(t, "name") ?? "", at));
                    result.Declarations.Add(($"override {Get(t, "name")}", at));
                    break;
                case "classify":
                    var domain = List(t.Get("domain"));
                    var integration = List(t.Get("integration"));
                    result.DomainMessages.AddRange(domain);
                    result.IntegrationMessages.AddRange(integration);
                    result.Declarations.Add(($"classify_messages domain={string.Join(",", domain)}" +
                                             (integration.Count > 0 ? $" integration={string.Join(",", integration)}" : ""), at));
                    break;
                case "link":
                    result.Links.Add(new LinkReport(at, (int)Number(t, "linked"), List(t.Get("unmatched_from")), List(t.Get("unmatched_to")),
                        (int)Number(t, "no_owner"), (int)Number(t, "self")));
                    break;
                default:
                    if (!declare) result.Output.Add(new RuleOutput(kind, at, Get(t, "text") ?? ""));
                    break;
            }
            return DynValue.Nil;
        }

        private static string? Get(Table t, string key)
        {
            var v = t.Get(key);
            return v.Type switch
            {
                DataType.String => v.String,
                DataType.Number => v.Number.ToString(CultureInfo.InvariantCulture),
                DataType.Boolean => v.Boolean ? "true" : "false",
                _ => null,
            };
        }

        private static double Number(Table t, string key)
        {
            var v = t.Get(key);
            return v.Type == DataType.Number ? v.Number : 0;
        }

        private static List<string> List(DynValue v)
        {
            if (v.Type != DataType.Table) return [];
            var list = new List<string>();
            for (var i = 1; i <= v.Table.Length; i++)
                if (v.Table.Get(i).CastToString() is { } s) list.Add(s);
            return list;
        }

        private static Dictionary<string, string> Pairs(DynValue v)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (v.Type != DataType.Table) return map;
            foreach (var pair in v.Table.Pairs)
                if (pair.Key.Type == DataType.String && pair.Value.CastToString() is { } value) map[pair.Key.String] = value;
            return map;
        }

        private static List<EvidenceRef> EvidenceOf(DynValue v)
        {
            if (v.Type != DataType.Table) return [];
            var list = new List<EvidenceRef>();
            for (var i = 1; i <= v.Table.Length; i++)
            {
                var item = v.Table.Get(i);
                if (item.Type != DataType.Table || Get(item.Table, "file") is not { Length: > 0 } f) continue;
                list.Add(new EvidenceRef(f, (int)Number(item.Table, "line"), Get(item.Table, "what")));
            }
            return list;
        }

        // ------------------------------------------------------------------ где мы в файле правил

        /// <summary>Строка правила, из которой вызвана последняя функция API (место вызова видно на границе с C#).</summary>
        private string? apiAt;

        /// <summary>
        /// Глобальные функции API из prelude (relate, link, show, expect…) → обёртки C#: запоминают строку правила, откуда
        /// их вызвали, и передают вызов исходной функции хвостовым вызовом (сопрограмма и лимит времени не ломаются).
        /// Стек вызовов MoonSharp не даёт строку правила за кадрами prelude — место берётся отсюда.
        /// </summary>
        public void WrapApi()
        {
            var g = script.Globals;
            var names = RulesApi.Functions.Where(f => f.Owner is null).Select(f => f.Name)
                .Concat(new[] { "show", "print", "warn", "expect", "fail" })
                .Distinct(StringComparer.Ordinal);
            foreach (var name in names)
            {
                var original = g.Get(name);
                if (original.Type != DataType.Function) continue;
                g.Set(name, DynValue.NewCallback((ctx, args) =>
                {
                    if (RuleLine(ctx.CallingLocation) is { } at) apiAt = at;
                    return DynValue.NewTailCallReq(original, args.GetArray());
                }, name));
            }
        }

        /// <summary>«rule.lua:7», если место — в файле правил (не в prelude).</summary>
        private string? RuleLine(SourceRef? location)
        {
            if (location is null || location.SourceIdx < 0 || location.SourceIdx >= script.SourceCodeCount) return null;
            var source = script.GetSourceCode(location.SourceIdx);
            return source is null || source.Name == PreludeName ? null : $"{source.Name}:{location.FromLine}";
        }

        /// <summary>Первая строка из файла правил в стеке: ошибки и вывод prelude показывают место в правиле, а не в API.</summary>
        private string Where(ScriptExecutionContext ctx)
        {
            if (RuleLine(ctx.CallingLocation) is { } direct) return direct;
            try
            {
                return Locate(ctx.GetCallingCoroutine().GetStackTrace(0, ctx.CallingLocation));
            }
            catch (Exception)
            {
                return apiAt ?? file.Name;
            }
        }

        public string Locate(IEnumerable<WatchItem>? stack)
        {
            foreach (var item in stack ?? Array.Empty<WatchItem>())
                if (RuleLine(item?.Location) is { } at) return at;
            // в стеке нет строки правила (вызов шёл через prelude) — место последнего вызова API
            return apiAt ?? file.Name;
        }

        /// <summary>«grpc.lua:(7,4-15): текст» → «grpc.lua:7: текст»; ошибка внутри API — место в правиле из стека.</summary>
        public string Describe(InterpreterException ex)
        {
            var message = NormalizePosition(ex);
            if (message.StartsWith(PreludeName, StringComparison.Ordinal))
            {
                var tail = message[PreludeName.Length..].TrimStart(':');
                var colon = tail.IndexOf(':');
                var text = colon >= 0 ? tail[(colon + 1)..].Trim() : tail;
                // fail() в prelude уже начинает сообщение с места в правиле
                return text.StartsWith(file.Name + ":", StringComparison.Ordinal) ? text : $"{Locate(ex.CallStack)}: {text}";
            }
            // ScriptRuntimeException из C# (read, json, grep) — без места; берём строку правила из стека
            if (!message.StartsWith(file.Name + ":", StringComparison.Ordinal))
                return $"{Locate(ex.CallStack)}: {message}";
            return message;
        }
    }

    private static string NormalizePosition(InterpreterException ex) =>
        Position().Replace(ex.DecoratedMessage ?? ex.Message, "$1:$2:");

    [GeneratedRegex(@"^(.*?):\((\d+),[^)]*\):")]
    private static partial Regex Position();
}
