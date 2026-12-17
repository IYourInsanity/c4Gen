using System.Text.RegularExpressions;

namespace Tools.C4Gen.Analyzer.Node;

/// <param name="Method">GET, POST… или * (метод не известен: каталог endpoints, переменная).</param>
/// <param name="Target">Путь (/api/payments/{x}) или абсолютный адрес.</param>
/// <param name="Title">Имя из каталога (createPayment) или сам путь.</param>
/// <param name="Source">Откуда: endpoints, fetch, axios, http.get…</param>
/// <param name="Weak">Путь без базового (из каталога без ведущего «/»): сопоставится только как слабое требование.</param>
internal sealed record HttpCall(string Method, string Target, string File, int Line, string Title, string Source, bool Weak = false);

/// <summary>
/// Вызовы API в коде фронта или сервиса.
/// <list type="bullet">
/// <item>каталог endpoints (настройка endpointFiles): каждый строковый литерал, похожий на путь API, — вызов с любым методом;
/// имя — ключ свойства перед литералом (createPayment: `${API}/api/payments/create`); путь без ведущего «/»
/// («policy/list» под baseURL клиента) — слабый вызов;</item>
/// <item>клиенты в коде: fetch/$fetch/useFetch/ky/axios(…), &lt;клиент&gt;.get/post/put/patch/delete(…) — метод из имени
/// или из options.method; клиент — по именам из настройки clients (axios, http, *api, *client…), маршрутизаторы Express не считаются;</item>
/// <item>аргумент: литерал, шаблон `${base}/x/${id}`, «base + '/x'» или ссылка на каталог (endpoints.createPayment).</item>
/// </list>
/// </summary>
internal static partial class CallScanner
{
    /// <summary>Имена клиентов по умолчанию (маски без учёта регистра): последний сегмент перед .get(…).</summary>
    public static readonly string[] DefaultClients =
        ["axios", "http", "*http", "*api", "*client", "request", "requests", "fetcher", "instance", "ky", "got", "$axios", "$fetch", "ofetch"];

    /// <summary>Каталог endpoints: литералы-пути файла.</summary>
    public static List<HttpCall> Catalog(JsText js, string file)
    {
        var result = new List<HttpCall>();
        var text = js.Text;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\'' or '"' or '`')) continue;
            if (js.LiteralAt(i) is not { } literal) continue;
            if (ApiPath.NormalizeCatalog(literal.Content, out var relative) is { } target)
                result.Add(new HttpCall("*", target, file, js.LineOf(i), KeyBefore(text, i) ?? target, "endpoints", relative));
            i = literal.End - 1;
        }
        return result;
    }

    /// <summary>
    /// Все строки кода, похожие на путь API (два и более сегмента, не ресурс, не импорт): слабые вызовы. Сами по себе они
    /// ничего не значат — оркестратор сопоставит их только с операциями OpenAPI и маршрутами сервисов.
    /// </summary>
    public static List<HttpCall> Literals(JsText js, string file)
    {
        var result = new List<HttpCall>();
        var text = js.Text;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\'' or '"' or '`')) continue;
            if (js.LiteralAt(i) is not { } literal) continue;
            var start = i;
            i = literal.End - 1;
            if (IsImport(text, start)) continue;
            if (ApiPath.Normalize(literal.Content) is not { } target || ApiPath.IsAbsolute(target)) continue;
            if (target.Split('/', StringSplitOptions.RemoveEmptyEntries).Count(s => s != "{x}") < 2) continue;
            result.Add(new HttpCall("*", target, file, js.LineOf(start), KeyBefore(text, start) ?? target, "literal"));
        }
        return result;
    }

    /// <summary>import … from '…', require('…'), import('…'), export … from '…'.</summary>
    private static bool IsImport(string text, int index)
    {
        var lineStart = text.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        var prefix = text[lineStart..index].TrimStart();
        return prefix.StartsWith("import", StringComparison.Ordinal) || prefix.StartsWith("export", StringComparison.Ordinal) && prefix.Contains(" from", StringComparison.Ordinal)
               || prefix.EndsWith("from ", StringComparison.Ordinal) || prefix.EndsWith("require(", StringComparison.Ordinal)
               || prefix.EndsWith("import(", StringComparison.Ordinal);
    }

    /// <summary>Имя перед литералом в той же строке: «createPayment: '…'», «payment: (id) => `…`», «const url = '…'».</summary>
    private static string? KeyBefore(string text, int index)
    {
        var lineStart = text.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        var prefix = text[lineStart..index];
        var m = PropertyKey().Match(prefix);
        return m.Success ? m.Groups["key"].Value : null;
    }

    /// <param name="isClient">Похоже ли имя на HTTP-клиента (настройка clients).</param>
    /// <param name="routers">Переменные-маршрутизаторы сервиса (express.Router() и т. п.) — их .get(…) не вызовы.</param>
    /// <param name="catalog">Имя из каталога endpoints → путь: endpoints.createPayment в вызове.</param>
    public static List<HttpCall> Calls(JsText js, string file, Func<string, bool> isClient, IReadOnlySet<string> routers,
        IReadOnlyDictionary<string, string> catalog)
    {
        var result = new List<HttpCall>();
        var text = js.Text;

        foreach (Match m in MethodCall().Matches(text))
        {
            var receiver = m.Groups["recv"].Value;
            var last = receiver[(receiver.LastIndexOf('.') + 1)..].Trim();
            if (routers.Contains(last) || !isClient(last)) continue;
            var method = m.Groups["method"].Value.ToUpperInvariant();
            var open = m.Index + m.Length - 1;
            var call = method == "REQUEST"
                ? FromConfig(js, open, file, $"{last}.request")
                : FromArgument(js, open, method, file, $"{last}.{m.Groups["method"].Value}", catalog);
            if (call is not null) result.Add(call);
        }

        foreach (Match m in FetchCall().Matches(text))
        {
            var fn = m.Groups["fn"].Value;
            var open = m.Index + m.Length - 1;
            var first = js.SkipSpaces(open + 1);
            HttpCall? call;
            if (fn == "axios" && first < text.Length && text[first] == '{') call = FromConfig(js, open, file, "axios");
            else
            {
                var method = MethodOption(js, open) ?? "GET";
                call = FromArgument(js, open, method, file, fn, catalog);
            }
            if (call is not null) result.Add(call);
        }
        return result;
    }

    /// <summary>Первый аргумент вызова (после «(» в <paramref name="open"/>) → вызов.</summary>
    private static HttpCall? FromArgument(JsText js, int open, string method, string file, string source, IReadOnlyDictionary<string, string> catalog)
    {
        var (raw, key) = Argument(js, open + 1);
        string? target;
        var title = key;
        if (raw is not null) target = ApiPath.Normalize(raw);
        else if (key is not null && catalog.TryGetValue(key, out var fromCatalog)) target = fromCatalog;
        else return null;
        if (target is null) return null;
        return new HttpCall(method, target, file, js.LineOf(open), title ?? target, source);
    }

    /// <summary>axios({ url, method }) / client.request({ … }).</summary>
    private static HttpCall? FromConfig(JsText js, int open, string file, string source)
    {
        var start = js.SkipSpaces(open + 1);
        if (start >= js.Text.Length || js.Text[start] != '{') return null;
        var close = js.MatchingClose(start);
        if (close < 0) return null;
        var url = UrlKey().Match(js.Text, start, close - start);
        if (!url.Success) return null;
        var (raw, _) = Argument(js, url.Index + url.Length);
        if (raw is null || ApiPath.Normalize(raw) is not { } target) return null;
        var method = MethodIn(js.Text, start, close) ?? "GET";
        return new HttpCall(method, target, file, js.LineOf(start), target, source);
    }

    /// <summary>method из options вызова: литерал — он, выражение — *, нет — null (по умолчанию GET).</summary>
    private static string? MethodOption(JsText js, int open)
    {
        var close = js.MatchingClose(open);
        return close < 0 ? null : MethodIn(js.Text, open, close);
    }

    private static string? MethodIn(string text, int from, int to)
    {
        var m = MethodKey().Match(text, from, to - from);
        if (!m.Success) return null;
        return m.Groups["m"].Success ? m.Groups["m"].Value.ToUpperInvariant() : "*";
    }

    /// <summary>
    /// Аргумент с позиции: литерал (с «+ литерал» и «+ выражение» → ${x}), «база + 'литерал'» → ${base}литерал,
    /// ссылка «endpoints.createPayment» / «endpoints.payment(id)» → ключ каталога.
    /// </summary>
    private static (string? Raw, string? Key) Argument(JsText js, int position)
    {
        var text = js.Text;
        var i = js.SkipSpaces(position);
        if (js.LiteralAt(i) is { } literal)
        {
            var raw = literal.Content;
            var j = js.SkipSpaces(literal.End);
            while (j < text.Length && text[j] == '+')
            {
                var k = js.SkipSpaces(j + 1);
                if (js.LiteralAt(k) is { } next)
                {
                    raw += next.Content;
                    j = js.SkipSpaces(next.End);
                }
                else
                {
                    raw += "${x}";
                    break;
                }
            }
            return (raw, null);
        }

        var concat = Concat().Match(text, i);
        if (concat.Success && js.LiteralAt(js.SkipSpaces(concat.Index + concat.Length)) is { } tail)
            return ("${base}" + tail.Content, null);

        var reference = Reference().Match(text, i);
        return reference.Success ? (null, reference.Groups["key"].Value) : (null, null);
    }

    // клиент.метод<Тип>(  — receiver может быть цепочкой (this.http, api.client)
    [GeneratedRegex(@"(?<![\w$.])(?<recv>[A-Za-z_$][\w$]*(?:\s*\.\s*[A-Za-z_$][\w$]*)*)\s*\.\s*(?<method>get|post|put|patch|delete|head|options|request)\s*(?:<(?:[^<>()]|<[^<>()]*>)*>)?\s*\(")]
    private static partial Regex MethodCall();

    [GeneratedRegex(@"(?<![\w$.])(?:(?:window|globalThis)\s*\.\s*)?(?<fn>fetch|\$fetch|ofetch|useFetch|useLazyFetch|ky|axios|got)\s*(?:<(?:[^<>()]|<[^<>()]*>)*>)?\s*\(")]
    private static partial Regex FetchCall();

    [GeneratedRegex(@"\bmethod\s*:\s*(?:(?<q>['""`])(?<m>[A-Za-z]+)\k<q>)?")]
    private static partial Regex MethodKey();

    [GeneratedRegex(@"\burl\s*:\s*")]
    private static partial Regex UrlKey();

    [GeneratedRegex(@"\G(?<base>[A-Za-z_$][\w$]*(?:\s*\.\s*[A-Za-z_$][\w$]*)*(?:\s*\(\s*\))?)\s*\+\s*")]
    private static partial Regex Concat();

    [GeneratedRegex(@"\G(?:[A-Za-z_$][\w$]*\s*\.\s*)*(?<key>[A-Za-z_$][\w$]*)\s*(?=[(),])")]
    private static partial Regex Reference();

    [GeneratedRegex(@"(?:(?<key>[A-Za-z_$][\w$]*)['""]?\s*[:=]\s*(?:async\s*)?(?:\([^()]*\)\s*(?::\s*[^=]+)?=>\s*)?)$")]
    private static partial Regex PropertyKey();
}
