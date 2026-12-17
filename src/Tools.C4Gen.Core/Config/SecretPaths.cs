using Tools.C4Gen.Util;

namespace Tools.C4Gen.Config;

/// <summary>
/// Пути конфига, где обычно лежат секреты (0.7.30, макет 18): <c>ConnectionStrings*</c>, <c>*Password*</c>, <c>*Secret*</c>,
/// <c>*Token*</c>, <c>*Key</c>. Значение такого пути, совпавшее с маской способа section, попадает в кэш фактов, поэтому форма
/// предупреждает, когда у секретного пути задано значение; в отчётах, доказательствах связей и diagnose оно маскируется всегда.
/// </summary>
public static class SecretPaths
{
    /// <summary>Маски путей (без учёта регистра; «*» — любые символы, в том числе «:»).</summary>
    public static readonly IReadOnlyList<string> Patterns = ["ConnectionStrings*", "*Password*", "*Secret*", "*Token*", "*Key"];

    /// <summary>Чем заменяется значение секретного пути.</summary>
    public const string Mask = "***";

    /// <summary>Путь похож на секретный. Маска пути у способа («ConnectionStrings:Keycloak*») тоже проверяется как путь.</summary>
    public static bool IsSecret(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Patterns.Any(p => Glob.IsMatch(path.Trim(), p));

    /// <summary>Значение для показа: у секретного пути — «***», у остальных как есть; пустое остаётся пустым.</summary>
    public static string? Display(string? path, string? value) =>
        string.IsNullOrEmpty(value) ? value : IsSecret(path) ? Mask : value;

    /// <summary>
    /// Предупреждение у способа section: путь похож на секрет и задано значение — оно целиком попадёт в кэш фактов
    /// (<c>.c4gen/cache.json</c>) и в сообщения о совпадении. null — предупреждать не о чем.
    /// </summary>
    public static string? WarningFor(ResourceFind find)
    {
        if (find.By != ResourceFind.Section || string.IsNullOrWhiteSpace(find.Value) || !IsSecret(find.Path)) return null;
        return "Значение целиком попадёт в кэш (.c4gen/cache.json): строка подключения или ключ может содержать пароль. " +
               "Оставьте значение пустым — хватит пути. В отчётах и diagnose оно скрывается.";
    }
}
