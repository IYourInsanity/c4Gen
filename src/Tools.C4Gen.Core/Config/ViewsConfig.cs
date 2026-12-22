using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Config;

public sealed class ViewsConfig
{
    [Description("Правила создания автоматических схем.")]
    public AutoViews Auto { get; set; } = new();
    [Description("Домены и фокус. Совпадающий id заменяет автоматическую схему.")]
    public List<CustomView> Custom { get; set; } = [];

    public void Validate()
    {
        static JsonException Error(string path, string message) => new($"$.views.{path}: {message}", "$.views." + path, null, null);
        static void CheckList(List<string> values, string path)
        {
            if (values is null) throw Error(path, "Нужен список.");
            for (var i = 0; i < values.Count; i++)
                if (string.IsNullOrWhiteSpace(values[i])) throw Error($"{path}[{i}]", "Пустое значение.");
        }

        if (Auto is null) throw Error("auto", "Нужен объект.");
        if (Auto.Container is null) throw Error("auto.container", "Нужен объект.");
        CheckList(Auto.Container.Except, "auto.container.except");
        if (Custom is null) throw Error("custom", "Нужен список.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Custom.Count; i++)
        {
            var path = $"custom[{i}]";
            var v = Custom[i] ?? throw Error(path, "Нужен объект.");
            if (string.IsNullOrWhiteSpace(v.Id) || !Regex.IsMatch(v.Id, @"^[a-zA-Z_][a-zA-Z0-9_]*\z"))
                throw Error(path + ".id", "Начните с латинской буквы или _. Допустимы также цифры.");
            if (Util.Ids.IsReserved(v.Id)) throw Error(path + ".id", "Служебное слово LikeC4. Измените id.");
            if (!ids.Add(v.Id)) throw Error(path + ".id", "Повтор id схемы " + v.Id);
            if (string.IsNullOrWhiteSpace(v.Title)) throw Error(path + ".title", "Укажите заголовок.");
            if (v.Focus is not null && string.IsNullOrWhiteSpace(v.Focus)) throw Error(path + ".focus", "Выберите элемент.");
            if (v.Neighbors < 0) throw Error(path + ".neighbors", "Число шагов не может быть отрицательным.");
            CheckList(v.Types, path + ".types");
            CheckList(v.Systems, path + ".systems");
            CheckList(v.Tags, path + ".tags");
            if (v.Except is null) throw Error(path + ".except", "Нужен объект.");
            CheckList(v.Except.Tags, path + ".except.tags");
            CheckList(v.Except.Elements, path + ".except.elements");
        }
    }
}

public sealed class AutoViews
{
    public bool Landscape { get; set; } = true;
    [Description("Системы, контексты и виды контейнеров по солюшенам.")]
    public bool System { get; set; } = true;
    public ContainerViews Container { get; set; } = new();
}

public sealed class ContainerViews
{
    public bool Enabled { get; set; } = true;
    [Description("Контейнеры без схемы компонентов (id или полный путь).")]
    public List<string> Except { get; set; } = [];
}

public sealed class CustomView
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public bool Enabled { get; set; } = true;
    [Description("Центр схемы (id или полный путь). Без поля — домен по фильтру.")]
    public string? Focus { get; set; }
    public List<string> Types { get; set; } = [];
    public List<string> Systems { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public ViewExclusions Except { get; set; } = new();
    [Description("Расстояние по входящим и исходящим связям. Крайние соседи между собой не соединяются.")]
    public int Neighbors { get; set; }
    public bool GroupBySystems { get; set; } = true;
    public bool Technology { get; set; } = true;
    [Description("Общие библиотеки основных элементов со всеми вложенными зависимостями. false — библиотек на схеме нет.")]
    public bool Libraries { get; set; } = true;
}

public sealed class ViewExclusions
{
    public List<string> Tags { get; set; } = [];
    public List<string> Elements { get; set; } = [];
}
