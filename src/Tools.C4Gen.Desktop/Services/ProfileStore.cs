using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tools.C4Gen.Desktop.Services;

/// <summary>Профиль — один ландшафт: корень репозитория, свой конфиг и папка вывода.</summary>
public sealed class Profile
{
    public string Name { get; set; } = "Новый профиль";
    /// <summary>Папка профиля. Солюшены, моды и прочее в ней находят анализаторы; старые профили с .slnx переводятся при загрузке.</summary>
    public string Root { get; set; } = "";
    /// <summary>Путь к c4gen.json; пусто — &lt;корень&gt;/c4gen.json.</summary>
    public string? ConfigPath { get; set; }
    /// <summary>Папка модели; пусто — из конфига или &lt;корень&gt;/docs/c4.</summary>
    public string? OutputDir { get; set; }

    /// <summary>Не задано — конфиг, пустая строка — без приоритета, иначе имя окружения.</summary>
    public string? Environment { get; set; }

    public string RootDirectory => Directory.Exists(Root) ? Root : Path.GetDirectoryName(Root) ?? Root;

    public string EffectiveConfigPath =>
        string.IsNullOrWhiteSpace(ConfigPath) ? Path.Combine(RootDirectory, "c4gen.json") : ConfigPath!;

    public override string ToString() => Name;
}

public sealed class AppSettings
{
    public List<Profile> Profiles { get; set; } = [];
    public string? LastProfile { get; set; }
    /// <summary>Путь к c4gen.exe/c4gen.dll; пусто — папка worker рядом с приложением, затем c4gen из PATH.</summary>
    public string? WorkerPath { get; set; }
    /// <summary>Команда открытия файла на строке: {file}, {line}.</summary>
    public string EditorCommand { get; set; } = "code -g \"{file}:{line}\"";
    /// <summary>Эксперимент: генерация через анализатор c4gen-dotnet (протокол v1).</summary>
    public bool UseAnalyzers { get; set; }
    /// <summary>
    /// Своя команда сервера LikeC4: {dir} — папка модели, {port} — свободный порт.
    /// Пусто (по умолчанию) — c4gen ставит и запускает свой LikeC4 сам.
    /// </summary>
    public string LikeC4Command { get; set; } = "";
    /// <summary>Версия LikeC4 для установки: latest или точная (1.43.0). Установленная не обновляется сама.</summary>
    public string LikeC4Version { get; set; } = "latest";
    /// <summary>live — сервер с горячим обновлением; static — сборка в папку, без сервера и портов.</summary>
    public string LikeC4Mode { get; set; } = "live";
    /// <summary>Показывать окно приветствия при запуске.</summary>
    public bool ShowWelcome { get; set; } = true;
    public FirstSteps FirstSteps { get; set; } = new();

    /// <summary>Что поменялось при загрузке (перевод профилей со .slnx на папку) — показать пользователю.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> Notices { get; } = [];
}

/// <summary>Отметки списка «Первые шаги» (то, что нельзя вычислить из профилей).</summary>
public sealed class FirstSteps
{
    public bool QuestionsReviewed { get; set; }
    public bool PreviewOpened { get; set; }
    public bool CiCopied { get; set; }
}

/// <summary>%AppData%\c4gen\settings.json.</summary>
public static class ProfileStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string Folder { get; internal set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "c4gen");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings();
                settings.LikeC4Command = settings.LikeC4Command?.Trim() ?? "";
                settings.LikeC4Version = string.IsNullOrWhiteSpace(settings.LikeC4Version) ? "latest" : settings.LikeC4Version;
                settings.LikeC4Mode ??= "live";
                return settings;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            File.Copy(FilePath, FilePath + ".broken", overwrite: true);
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, Json), new UTF8Encoding(false));
    }
}
