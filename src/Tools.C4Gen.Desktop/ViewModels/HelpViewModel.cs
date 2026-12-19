using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Documents;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Desktop.Views;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Справка: Help\*.md рядом с приложением; поиск по тексту; ссылки c4gen:… ведут в приложение.</summary>
public sealed partial class HelpViewModel : ObservableObject
{
    /// <summary>Порядок и вложенность разделов (остальные *.md — в конце, верхним уровнем).</summary>
    private static readonly (string Id, int Level)[] Order =
    [
        ("01-start", 0), ("02-c4", 0), ("03-profiles", 0), ("04-config", 0),
        ("05-sources", 1), ("06-systems", 1), ("07-resources", 1), ("08-elements", 1), ("21-views", 1), ("09-templates", 1), ("10-exclude", 1),
        ("20-catalogs", 0), ("11-problems", 0), ("16-quality", 0), ("17-analyzers", 0), ("18-rules", 0), ("19-rules-functions", 0), ("15-changes", 0), ("12-manual", 0), ("13-ci", 0), ("14-faq", 0),
    ];

    /// <summary>Раздел конфига (категория формы) → тема справки.</summary>
    public static string TopicForSection(string? section) => section switch
    {
        "Источники" => "05-sources",
        "Системы" => "06-systems",
        "Схемы" => "21-views",
        "Ресурсы" => "07-resources",
        "Элементы" or "Акторы" => "08-elements",
        "Шаблоны" => "09-templates",
        "Именование" => "10-exclude",
        "Справочники" => "20-catalogs",
        "Качество" => "16-quality",
        "Анализаторы" => "17-analyzers",
        "Правила" => "18-rules",
        _ => "04-config",
    };

    private readonly Action<Uri> navigate;

    public HelpViewModel(Action<Uri> navigate)
    {
        this.navigate = navigate;
        foreach (var topic in LoadTopics()) Topics.Add(topic);
        TopicsView = CollectionViewSource.GetDefaultView(Topics);
        TopicsView.Filter = o => o is HelpTopic t && HelpSearch.Matches(t, Search);
        SelectedTopic = Topics.FirstOrDefault();
    }

    public ObservableCollection<HelpTopic> Topics { get; } = [];
    public ICollectionView TopicsView { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearch))]
    private string search = "";

    /// <summary>Запрос не пуст: прячет подсказку в поле и показывает кнопку очистки.</summary>
    public bool HasSearch => Search.Length > 0;

    /// <summary>Ни одна статья не подошла: вместо пустой панели — сообщение.</summary>
    [ObservableProperty]
    private bool noMatches;

    public string NoMatchesText => HelpSearch.NoMatchesText(Search);

    /// <summary>Последняя открытая статья: после очистки запроса к ней возвращаемся.</summary>
    private HelpTopic? lastTopic;

    [ObservableProperty]
    private HelpTopic? selectedTopic;

    [ObservableProperty]
    private FlowDocument? document;

    public bool IsEmpty => Topics.Count == 0;

    partial void OnSearchChanged(string value)
    {
        // статья до обновления: Refresh может сбросить выбор списка или сдвинуть его на первую строку
        var keep = SelectedTopic ?? lastTopic;
        TopicsView.Refresh();
        var visible = TopicsView.Cast<HelpTopic>().ToList();
        NoMatches = Topics.Count > 0 && visible.Count == 0;
        OnPropertyChanged(nameof(NoMatchesText));
        SelectedTopic = keep is not null && visible.Contains(keep) ? keep : visible.FirstOrDefault();
        if (SelectedTopic is null) lastTopic = keep;
    }

    partial void OnSelectedTopicChanged(HelpTopic? value)
    {
        if (value is not null) lastTopic = value;
        Document = value is null ? null : MarkdownRenderer.Render(value.Text, navigate);
    }

    [RelayCommand]
    private void ClearSearch() => Search = "";

    /// <summary>Открыть статью (F1, ссылка): если её скрывает запрос, запрос сбрасывается.</summary>
    public void Open(string id)
    {
        var topic = Topics.FirstOrDefault(t => t.Id == id);
        if (topic is null) return;
        if (!HelpSearch.Matches(topic, Search)) Search = "";
        SelectedTopic = topic;
    }

    private static IEnumerable<HelpTopic> LoadTopics()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Help");
        if (!Directory.Exists(dir)) yield break;
        var files = Directory.GetFiles(dir, "*.md")
            .ToDictionary(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase);

        var known = Order.Select(o => o.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ordered = Order.Where(o => files.ContainsKey(o.Id))
            .Concat(files.Keys.Where(k => !known.Contains(k)).Order(StringComparer.OrdinalIgnoreCase).Select(k => (Id: k, Level: 0)));
        foreach (var (id, level) in ordered)
        {
            yield return Topic(id, level, File.ReadAllText(files[id]));
            // справка анализаторов — из их манифестов (manifest.help), вложенными разделами «Анализаторов»
            if (id == "17-analyzers")
                foreach (var topic in AnalyzerTopics()) yield return topic;
        }
    }

    private static HelpTopic Topic(string id, int level, string text)
    {
        var title = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal))?[2..] ?? id;
        return new HelpTopic(id, title, level, text);
    }

    /// <summary>Установленные анализаторы: поставка (рядом с worker) и %AppData%\c4gen\analyzers.</summary>
    private static IEnumerable<HelpTopic> AnalyzerTopics()
    {
        var roots = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "worker", "analyzers"),
            Path.Combine(AppContext.BaseDirectory, "analyzers"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "c4gen", "analyzers"),
        };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Where(Directory.Exists))
        foreach (var file in Directory.EnumerateFiles(root, Tools.C4Gen.Protocol.AnalyzerManifest.FileName, SearchOption.AllDirectories))
        {
            Tools.C4Gen.Protocol.AnalyzerManifest manifest;
            try
            {
                manifest = Tools.C4Gen.Protocol.ProtocolJson.ReadManifestFile(file);
            }
            catch (Exception ex) when (ex is Tools.C4Gen.Protocol.ProtocolException or IOException)
            {
                continue;
            }
            if (!seen.Add(manifest.Id)) continue;
            var dir = Path.GetDirectoryName(file)!;
            var pages = manifest.Help.Select(h => Path.Combine(dir, h)).Where(File.Exists).ToList();
            if (pages.Count == 0 && manifest.Description is { Length: > 0 } description)
            {
                yield return Topic($"analyzer-{manifest.Id}", 1, $"# {manifest.Name}\n\n{description}\n");
                continue;
            }
            foreach (var page in pages)
                yield return Topic($"analyzer-{manifest.Id}-{Path.GetFileNameWithoutExtension(page)}", 1, File.ReadAllText(page));
        }
    }
}
