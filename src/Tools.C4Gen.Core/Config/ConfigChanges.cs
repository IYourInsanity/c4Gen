using System.Text.Json.Nodes;

namespace Tools.C4Gen.Config;

/// <summary>
/// Правки конфига из вкладок Desktop «Анализаторы» и «Правила». Меняют модель конфига (её держит редактор — единственный
/// писатель c4gen.json), а не файл: иначе несохранённая копия в редакторе затирает их запись при Ctrl+S.
/// </summary>
public static class ConfigChanges
{
    /// <summary>Включить или выключить файл правил: запись в rules.disabled по имени файла.</summary>
    public static void SetRuleEnabled(C4GenConfig config, string fileName, bool enable)
    {
        config.Rules.Disabled.RemoveAll(d => string.Equals(d, fileName, StringComparison.OrdinalIgnoreCase));
        if (!enable) config.Rules.Disabled.Add(fileName);
    }

    /// <summary>Включить или выключить анализатор в этом конфиге (analyzers.&lt;id&gt;.enabled).</summary>
    public static void SetAnalyzerEnabled(C4GenConfig config, string id, bool enable) => Section(config, id).Enabled = enable;

    /// <summary>
    /// Настройки анализатора из формы: значения формы заменяют свои ключи, ключи, которых в форме нет (массивы, объекты,
    /// чужие), остаются как были.
    /// </summary>
    public static void SetAnalyzerSettings(C4GenConfig config, string id, JsonObject formValues, IReadOnlyCollection<string> formKeys)
    {
        var section = Section(config, id);
        var settings = new JsonObject();
        foreach (var (name, value) in formValues)
            settings[name] = value?.DeepClone();
        if (section.Settings is { } existing)
            foreach (var (name, value) in existing)
                if (!formKeys.Contains(name) && value is not null && !settings.ContainsKey(name))
                    settings[name] = value.DeepClone();
        section.Settings = settings;
    }

    /// <summary>
    /// Одно поле формы настроек анализатора (0.7.24): значение по пути внутри analyzers.&lt;id&gt;.settings («configFiles»,
    /// «events.baseTypes»); null — убрать ключ («↺ по умолчанию»). Остальные ключи settings не трогаются; раздела
    /// analyzers.&lt;id&gt; нет и значение null — конфиг не меняется.
    /// </summary>
    public static void SetAnalyzerSetting(C4GenConfig config, string id, string path, JsonNode? value)
    {
        if (value is null && !config.Analyzers.ContainsKey(id)) return;
        var section = Section(config, id);
        section.Settings = Tools.C4Gen.Orchestration.AnalyzerSettingsForm.Set(section.Settings, path, value);
    }

    private static AnalyzerConfig Section(C4GenConfig config, string id)
    {
        if (!config.Analyzers.TryGetValue(id, out var section)) config.Analyzers[id] = section = new AnalyzerConfig();
        return section;
    }
}
