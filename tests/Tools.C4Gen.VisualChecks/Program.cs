using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Tools.C4Gen.Desktop;
using Tools.C4Gen.Desktop.Editor;
using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.VisualChecks;

internal static class Program
{
    [STAThread]
    public static int Main()
    {
        var output = Path.GetFullPath("artifacts/desktop");
        Directory.CreateDirectory(output);
        var temp = Directory.CreateTempSubdirectory("c4gen-visual-");
        try
        {
            var root = Path.Combine(temp.FullName, "Acme");
            CopyFixture("tests/fixtures/Acme", root);
            var worker = Path.GetFullPath("src/Tools.C4Gen.Desktop/bin/Debug/net10.0-windows/worker/c4gen.dll");
            if (!File.Exists(worker)) throw new FileNotFoundException("Сначала соберите решение в Debug", worker);
            ProfileStore.Folder = Path.Combine(temp.FullName, "profile");
            ProfileStore.Save(new AppSettings
            {
                ShowWelcome = false, WorkerPath = worker,
                Profiles = [new Profile { Name = "Acme", Root = root }]
            });

            var app = new App(interactive: false);
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            using var log = File.CreateText(Path.Combine(output, "bindings.log"));
            using var bindings = new TextWriterTraceListener(log);
            PresentationTraceSources.Refresh();
            var source = PresentationTraceSources.DataBindingSource;
            source.Switch.Level = SourceLevels.Error;
            source.Listeners.Add(bindings);
            var gallery = new Gallery(output);
            try
            {
                app.Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        var window = new MainWindow { ShowInTaskbar = false };
                        // Canvas не ограничивает дочернюю сетку размерами виртуального монитора CI.
                        var surface = (Grid)window.Content;
                        window.Content = null;
                        surface.Background = window.Background;
                        window.Content = new Canvas { Children = { surface } };
                        window.Show();
                        await Run(window, root, gallery);
                        await HelpChecks.Run(window, gallery);
                        gallery.VerifyLayout();
                        Console.WriteLine($"Acme: {gallery.Count} PNG");
                        app.Shutdown(0);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine(ex);
                        app.Shutdown(1);
                    }
                }, DispatcherPriority.ApplicationIdle);
                return app.Run();
            }
            finally
            {
                source.Listeners.Remove(bindings);
                bindings.Flush();
                gallery.Finish();
                // журнал привязок — и в вывод CI: его видно без скачивания артефакта
                log.Flush();
                using (var reader = new StreamReader(new FileStream(Path.Combine(output, "bindings.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                    for (var (line, count) = (reader.ReadLine(), 0); line is not null && count < 40; line = reader.ReadLine(), count++)
                        Console.WriteLine("binding: " + line);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            try { temp.Delete(true); }
            catch (IOException ex) { Console.Error.WriteLine(ex.Message); }
        }
    }

    private static async Task Run(MainWindow window, string root, Gallery gallery)
    {
        var vm = (MainViewModel)window.DataContext;
        if (vm.HasResult || !vm.Nav.Item(NavPage.Model).IsEnabled || vm.Nav.ModelView != ModelView.Summary)
            throw new InvalidOperationException("Сводка недоступна до запуска");
        vm.Nav.Open(NavPage.Profile);
        vm.EnvironmentMode = 2;
        vm.CustomEnvironment = "Staging-West-Europe-Long-Name";
        await gallery.Capture(window, "profile-environment");
        if (ProfileStore.Load().Profiles.Single().Environment != vm.CustomEnvironment)
            throw new InvalidOperationException("Окружение не сохранено в профиле");
        vm.EnvironmentMode = 1;
        if (vm.SelectedProfile?.Environment != "" || vm.EnvironmentSource != "профиль")
            throw new InvalidOperationException("Не снят приоритет окружения");
        vm.EnvironmentMode = 0;
        if (vm.SelectedProfile?.Environment is not null || vm.EnvironmentSource != "по умолчанию")
            throw new InvalidOperationException("Не восстановлено наследование из конфига Acme");
        vm.Nav.Open(NavPage.Model);
        await gallery.Capture(window, "summary-empty", summary: true);
        await vm.GenerateCommand.ExecuteAsync(null);
        if (!vm.HasResult || vm.Tiles.Count != 6) throw new InvalidOperationException(vm.Status);
        vm.Nav.OpenModel(ModelView.Summary);
        await gallery.Capture(window, "summary", summary: true);
        var generated = vm.Summary;
        await vm.CheckCommand.ExecuteAsync(null);
        if (vm.Summary is null || ReferenceEquals(generated, vm.Summary) || vm.Summary.FilesTitle != "Что изменится")
            throw new InvalidOperationException("После проверки сводка не обновилась");
        vm.Nav.OpenModel(ModelView.Summary);
        await gallery.Capture(window, "summary-check", summary: true);
        vm.Nav.Open(NavPage.Catalogs);
        var catalogs = vm.Catalogs;
        catalogs.AddCommand.Execute(null);
        var resource = catalogs.SelectedKind ?? throw new InvalidOperationException("Нет нового вида ресурса");
        resource.Id = "audit_store";
        resource.Title = "Архив аудита";
        resource.BaseKind = "database";
        resource.Shape = "cylinder";
        resource.Color = "green";
        await gallery.Capture(window, "catalogs-resources");
        catalogs.Reveal("relation-kinds.json", "grpc");
        if (catalogs.SelectedKind is not { BuiltIn: true, EffectiveHead: "diamond" })
            throw new InvalidOperationException("Потерян исходный стиль grpc");
        catalogs.RemoveCommand.Execute(null);
        var grpc = catalogs.SelectedKind ?? throw new InvalidOperationException("Нет переопределения");
        grpc.Line = "dashed";
        grpc.Color = "sky";
        await gallery.Capture(window, "catalogs-relations");
        catalogs.Reveal("tags.json", "gateway");
        if (catalogs.SelectedKind is not { BuiltIn: true, Used: > 0 })
            throw new InvalidOperationException("Нет тега gateway из модели");
        catalogs.RemoveCommand.Execute(null);
        catalogs.SelectedKind!.Color = "indigo";
        catalogs.SelectedKind.Description = "Шлюзы API";
        await gallery.Capture(window, "catalogs-tags");
        if (catalogs.Changes.Count != 3 || catalogs.Problems.Count != 0)
            throw new InvalidOperationException("Ожидались правки трёх справочников");
        catalogs.Reveal("relation-kinds.json", "grpc");
        catalogs.RemoveCommand.Execute(null);
        if (catalogs.Changes.Count != 2 || catalogs.SelectedKind is not { BuiltIn: true, EffectiveLine: "solid" })
            throw new InvalidOperationException("Сброс grpc не восстановил исходный стиль");
        catalogs.Refresh();
        if (catalogs.IsDirty) throw new InvalidOperationException("Остались правки справочников");

        vm.RevealConfig("Схемы", "domain_gateways");
        await gallery.Capture(window, "views");
        var views = vm.Editor.SelectedSection!.Nodes.OfType<ViewsNode>().Single();
        var excluded = views.Terms.Single(t => t.Label == "Кроме тегов");
        excluded.Add("gateway");
        vm.Editor.Refresh();
        if (views.Selected?.Dirty != true) throw new InvalidOperationException("Правка схемы не отмечена");
        await gallery.Capture(window, "views-empty");
        excluded.Remove("gateway");
        vm.Editor.Refresh();
        if (views.Empty || views.Selected?.Dirty != false) throw new InvalidOperationException("Фильтр не восстановился");
        await CheckFocusSearch(window, vm, views, gallery);

        // 0.7.24: анализаторы — обзор, настройки по группам из схемы, чипы, ↺ без следа в конфиге
        vm.Nav.Open(NavPage.Analyzers);
        await Task.Yield();
        while (vm.Analyzers.RefreshCommand.IsRunning) await Task.Delay(50);
        var analyzers = vm.Analyzers;
        var dotnet = analyzers.Analyzers.Single(a => a.Id == "dotnet");
        analyzers.SelectedAnalyzer = dotnet;
        analyzers.SelectedTab = 0;
        await gallery.Capture(window, "analyzers-overview");
        if (dotnet.Groups.Select(g => g.Title).FirstOrDefault() != "Файлы" || dotnet.Groups.Last().Note is null)
            throw new InvalidOperationException("Группы настроек .NET не из схемы");
        analyzers.SelectedTab = 1;
        dotnet.SelectedGroup = dotnet.Groups[0];
        var files = dotnet.SelectedGroup.Fields.Single(f => f.Path == "configFiles");
        if (files.IsSet || !files.IsList || files.Items.Count != 5) throw new InvalidOperationException("Маски по умолчанию не видны чипами");
        files.NewItem = "routes/*.json";
        files.AddItemCommand.Execute(null);
        vm.Editor.Refresh();
        if (!files.IsSet || !files.IsUnsaved || dotnet.UnsavedCount != 1 || !vm.Editor.IsDirty)
            throw new InvalidOperationException("Правка маски не попала в полосу состояния");
        await gallery.Capture(window, "analyzers-settings");
        dotnet.SelectedGroup = dotnet.Groups.Single(g => g.Title == "События");
        if (dotnet.SelectedGroup.Fields.Single().Children.Count != 4) throw new InvalidOperationException("events не разложен на поля");
        await gallery.Capture(window, "analyzers-events");
        files.ResetCommand.Execute(null);
        vm.Editor.Refresh();
        if (files.IsSet || files.IsUnsaved || vm.Editor.IsDirty) throw new InvalidOperationException("↺ оставил след в конфиге");
        if (dotnet.Groups.Single(g => g.Title == "Проверка кода") is not { IsLink: true, Fields.Count: 0 })
            throw new InvalidOperationException("Sonar не переехал в «Качество»");
        analyzers.SelectedTab = 0;

        // 0.7.26: качество — фасеты, группы по правилу, карточка; Sonar в «Настройках», правка — в полосе «Качество»
        vm.Nav.Open(NavPage.Quality);
        var quality = vm.Quality;
        quality.TabIndex = 0;
        if (quality.Groups.Count == 0 || quality.Facets.Count < 2) throw new InvalidOperationException("Нет групп или фасетов на Acme");
        if (!quality.Groups[0].IsExpanded) quality.ToggleGroupCommand.Execute(quality.Groups[0]);
        quality.SelectFindingCommand.Execute(quality.Groups[0].Items[0]);
        await gallery.Capture(window, "quality");
        quality.TabIndex = 1;
        var sonar = quality.CodeAnalysis ?? throw new InvalidOperationException("Нет формы проверки кода");
        if (sonar.Fields.Count != 5) throw new InvalidOperationException("Ожидались пять полей Sonar");
        var timeout = sonar.Fields.Single(f => f.Path == "codeAnalysisTimeout");
        timeout.Text = "45";
        vm.Editor.Refresh();
        if (!timeout.IsSet || !timeout.IsUnsaved
            || !vm.Unsaved.All.Any(c => c.Page == NavPage.Quality && c.Text.StartsWith("analyzers.dotnet.settings.codeAnalysisTimeout", StringComparison.Ordinal)))
            throw new InvalidOperationException("Правка Sonar не видна в полосе как «Качество»");
        await gallery.Capture(window, "quality-settings");
        timeout.ResetCommand.Execute(null);
        vm.Editor.Refresh();
        if (timeout.IsSet || vm.Editor.IsDirty) throw new InvalidOperationException("↺ у Sonar оставил след в конфиге");
        quality.TabIndex = 0;
        vm.Nav.Open(NavPage.Settings);
        foreach (var (title, name) in new[] { ("Источники", "sources"), ("Системы", "systems"), ("Элементы", "elements"), ("Акторы", "actors") })
        {
            var section = vm.Editor.Sections.Single(s => s.Title == title);
            vm.Editor.SelectedSection = section;
            var list = section.Nodes.OfType<ObjectListNode>().Single();
            if (list is ObjectTableNode table)
            {
                if (!section.HasOwnScroll) throw new InvalidOperationException(title);
                table.Filter = "no-such-acme-entry";
                if (!table.View.IsEmpty) throw new InvalidOperationException("Не работает поиск: " + title);
                table.Filter = "";
            }
            list.SelectedItem = name == "elements" ? list.Items.Single(item => item["Id"] == "scoring") : list.Items.First();
            await gallery.Capture(window, name);
            try
            {
                if (list is SourceListNode sources)
                {
                    if (sources.HasPresets) throw new InvalidOperationException("Заготовки источников включены");
                    sources.SelectedTab = 1;
                    await gallery.Capture(window, "sources-result");
                }
                list.AddCommand.Execute(name == "elements" ? "gateway" : null);
                if (name == "elements" && list.SelectedItem?.TypeText != "gateway")
                    throw new InvalidOperationException("Выбран неверный тип новой записи");
                if (list is SourceListNode { SelectedTab: not 0 })
                    throw new InvalidOperationException("После добавления не открылись параметры источника");
                if (list.SelectedItem != list.Items.Last()) throw new InvalidOperationException(title);
                // Не зависеть от таймера проверки полей при смене размера окна.
                vm.Editor.Refresh();
                await gallery.Capture(window, name + "-new");
                if (list is ObjectTableNode edited)
                {
                    if (name == "actors")
                    {
                        var links = edited.Items.Last().Node.Children.OfType<ObjectListNode>().Single(n => n.Name == "uses");
                        links.AddCommand.Execute(null);
                        links.AddCommand.Execute(null);
                        var second = links.Items[1];
                        links.RemoveLinkCommand.Execute(links.Items[0]);
                        if (links.Items.Single() != second || second.Node.Rows is not [{ Left.Name: "to", Right.Name: "title" }])
                            throw new InvalidOperationException("Неверная строка связи актора");
                        links.RemoveLinkCommand.Execute(second);
                        if (links.Items.Count != 0) throw new InvalidOperationException("Не удалена последняя связь");
                    }
                    if (name == "systems")
                    {
                        // Только несохранённая копия Acme. После проверки профиль перечитывается.
                        for (var remaining = edited.Items.Count; remaining > 0; remaining--)
                        {
                            edited.RemoveCommand.Execute(null);
                            if (edited.Items.Count != remaining - 1 || edited.HasSelection != (remaining > 1))
                                throw new InvalidOperationException("Неверный выбор после удаления системы");
                        }
                        if (!edited.View.IsEmpty || !edited.EmptyText.Contains("Систем нет", StringComparison.Ordinal))
                            throw new InvalidOperationException("Нет подсказки для пустого списка систем");
                        edited.AddCommand.Execute(null);
                    }
                    edited.CloseCardCommand.Execute(null);
                    if (edited.HasSelection) throw new InvalidOperationException("Карточка не закрылась");
                }
            }
            finally
            {
                // Не сохранять черновики и не оставлять запрос подтверждения при закрытии окна.
                vm.Editor.Load(Path.Combine(root, "c4gen.json"), () => root);
            }
        }

        // UI-01: найденное по соглашениям — строками «Авто» в таблице «Элементы», как 50 модов Factorio, без нижнего блока
        {
            var section = vm.Editor.Sections.Single(s => s.Title == "Элементы");
            vm.Editor.SelectedSection = section;
            var table = section.Nodes.OfType<ObjectTableNode>().Single();
            var explicitCount = table.Items.Count;
            var units = Enumerable.Range(1, 50).Select(i => new Tools.C4Gen.Orchestration.SourceUnit(
                $"mod-{i:00}", $"mods/mod-{i:00}/info.json", "container", $"factorio.mod_{i:00}", null)).ToList();
            // явная запись scoring уже в реестре: автострока с тем же id не дублируется
            units.Add(new("scoring", "mods/scoring/info.json", "container", "internal.scoring", null));
            var run = new Tools.C4Gen.Orchestration.RunLog
            {
                Sources = [new(-1, "factorio", "По соглашениям", null, units.Count, units.Count, units.Count, 0, 0, null, units)],
            };
            table.SetAuto(AutoElement.From(run, null));
            if (table.AutoCount != 50 || table.Items.Count != explicitCount || table.Rows.Count != explicitCount + 50
                || table.Rows.Count(r => r.IsAuto && r.Auto!.Id == "scoring") != 0)
                throw new InvalidOperationException("Строки «Авто» не в таблице или дублируют явную запись");
            var auto = table.Rows.First(r => r.IsAuto);
            table.SelectedItem = auto;
            vm.Editor.Refresh();
            if (vm.Editor.IsDirty || !table.HasSelection) throw new InvalidOperationException("Выбор строки «Авто» изменил конфиг");
            await gallery.Capture(window, "elements-auto");
            table.RemoveCommand.Execute(null);
            auto.IsEnabledItem = false;
            vm.Editor.Refresh();
            if (vm.Editor.IsDirty || table.Items.Count != explicitCount || table.AutoCount != 50 || !auto.IsEnabledItem)
                throw new InvalidOperationException("Строку «Авто» удалось изменить или удалить");
            table.Filter = "по соглашениям";
            if (table.View.Cast<ListItemNode>().Count() != 50) throw new InvalidOperationException("Поиск не находит строки «Авто»");
            table.Filter = "";
            vm.Editor.Load(Path.Combine(root, "c4gen.json"), () => root);
        }
        try
        {
            await CheckRules(window, vm, root, gallery);
        }
        finally
        {
            // упавшая проверка не должна оставить черновик: окно спросит о нём при закрытии и прогон зависнет
            ((IUnsavedSource)vm.Rules).Revert();
        }
    }

    /// <summary>v79, макет 31: дерево скриптов, поиск, фильтры и свойства на временной копии Acme.</summary>
    private static async Task CheckRules(MainWindow window, MainViewModel vm, string root, Gallery gallery)
    {
        static void Fail(string message) => throw new InvalidOperationException("Правила: " + message);
        var rules = vm.Rules;
        var dir = Path.Combine(root, ".c4gen", "rules");
        void Write(string path, string code)
        {
            var file = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, code);
        }
        async Task Idle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        RuleTreeRow Row(string path) => rules.Rows.FirstOrDefault(r => r.File?.Label == path) ?? throw new InvalidOperationException("Правила: в дереве нет " + path);

        vm.Nav.Open(NavPage.Rules);
        rules.ShowSettings = false;
        if (rules.HasFiles) Fail("в Acme появились скрипты");
        await gallery.Capture(window, "rules-empty");

        Write("grpc.lua", "script {\n  title = \"Клиенты и серверы gRPC\",\n  tags = { \"grpc\" },\n}\nshow(facts.grpc_client)\n");
        Write("gateways/crm.lua", "script {\n  title = \"Партнёрская CRM\",\n  tags = { \"шлюзы\" },\n}\nelement { id = \"crm\", title = \"CRM партнёра\" }\n");
        Write("messaging/events.lua", "script {\n  title = \"Доменные события — не связи\",\n  enabled = false,\n  tags = { \"события\" },\n}\nclassify_messages { domain = { \"*DomainEvent\" } }\n");
        Write("messaging/event-version.lua", "script {\n  title = \"Версия в имени контракта\",\n  type = \"check\",\n  run = { \"analyze\" },\n  applies = { files = \"src/Shared/**/*.cs\" },\n  tags = { \"контракты\" },\n}\nfor _, m in ipairs(facts.message_publish) do\n  show(m)\nend\n");
        Write("messaging/broken.lua", "script {\n  title = \"Опечатка в типе\",\n  type = \"chek\",\n}\n");
        Write("lib/wolverine.lua", "script {\n  title = \"Общие функции для Wolverine\",\n  type = \"library\",\n}\n");
        rules.RefreshCommand.Execute(null);
        rules.TestOnSave = false;
        async Task Single(string path, string? draft, Func<RuleResultLine, bool> expected)
        {
            rules.SelectedRow = Row(path);
            if (draft != null) rules.Text = draft;
            await Idle();
            var activeEditor = Gallery.Descendants(window).OfType<ICSharpCode.AvalonEdit.TextEditor>().Single(t => t.IsVisible);
            if (!activeEditor.InputBindings.OfType<System.Windows.Input.KeyBinding>().Any(k =>
                k.Key == System.Windows.Input.Key.Enter && k.Modifiers == System.Windows.Input.ModifierKeys.Control
                && k.Command == rules.TestFileCommand)
                || !Gallery.Descendants(window).OfType<Button>().Any(b => b.IsVisible && b.Command == rules.TestFileCommand))
                Fail("нет привязки кнопки или Ctrl+Enter: " + path);
            rules.Expanded = false;
            if (!rules.TestFileCommand.CanExecute(null)) Fail("Проверить недоступна: " + path);
            await rules.TestFileCommand.ExecuteAsync(null);
            await Idle();
            if (!rules.Expanded || !rules.Results.Any(expected))
                Fail(path + ": " + rules.Status + " " + string.Join(" / ", rules.Results.Select(r => r.Text)));
            if (draft != null) ((IUnsavedSource)rules).Revert();
        }

        await Single("grpc.lua", "show('draft-visible')", r => r.Tone == "output" && r.Text.Contains("draft-visible", StringComparison.Ordinal));
        await Single("grpc.lua", "local = 1", r => r.Tone == "error");
        await Single("lib/wolverine.lua", null, r => r.Text.Contains("Синтаксис верен", StringComparison.Ordinal));
        await Single("messaging/event-version.lua", "script { type='check' }\nreport({path='src/a.cs',line=42}, 'manual')",
            r => r.Text.Contains("src/a.cs:42", StringComparison.Ordinal) && r.Text.Contains("manual", StringComparison.Ordinal));
        await Single("messaging/event-version.lua", "script { type='check' }\nshow('check-visible')",
            r => r.Tone == "output" && r.Text.Contains("check-visible", StringComparison.Ordinal));
        await Single("lib/wolverine.lua", "script { type='library' }\nlocal = 1",
            r => r.Tone == "error" && r.At == rules.SelectedFile?.Name + ":2");
        await Single("messaging/event-version.lua", "script { type='check' }\nlocal = 1",
            r => r.Tone == "error" && r.At == rules.SelectedFile?.Name + ":2");
        var configPath = Path.Combine(root, "c4gen.json");
        var originalConfig = File.ReadAllBytes(configPath);
        try
        {
            File.WriteAllText(configPath, """{"rules":{"enabled":false}}""");
            await Single("grpc.lua", null, r => r.Tone == "error" && r.Text.Contains("rules.enabled", StringComparison.Ordinal));
        }
        finally { File.WriteAllBytes(configPath, originalConfig); }

        await rules.TestAllCommand.ExecuteAsync(null);
        await Idle();
        if (Row("gateways/crm.lua").File is not { Tone: "on" } || Row("messaging/broken.lua").File is not { Tone: "error" }
            || Row("messaging/events.lua").File is not { Tone: "off" } || !rules.Rows.Any(r => r is { IsFolder: true, Title: "messaging", HasError: true }))
            Fail("итоги проверки не видны в дереве: " + rules.Status);

        // свойства меняют текст, Ctrl+Z их отменяет, файл на диске ждёт сохранения
        rules.SelectedRow = Row("messaging/event-version.lua");
        await gallery.Capture(window, "rules");
        var before = rules.Text;
        // набираемое поле не нормализуется под руками
        rules.ScriptTags = "контракты, события, ";
        if (rules.ScriptTags != "контракты, события, ") Fail("поле «Метки» изменилось при наборе");
        rules.ScriptTitle = "Событие без версии ";
        if (rules.ScriptTitle != "Событие без версии ") Fail("поле «Название» изменилось при наборе");
        rules.ToggleRunCommand.Execute(Tools.C4Gen.Rules.ScriptRun.Generate);
        if (!rules.IsDirty || !rules.RunsGenerate
            || !rules.Text.Contains("title = \"Событие без версии\"", StringComparison.Ordinal)
            || !rules.Text.Contains("tags = { \"контракты\", \"события\" }", StringComparison.Ordinal)
            || !rules.Text.Contains("run = { \"generate\", \"analyze\" }", StringComparison.Ordinal))
            Fail("свойства не попали в текст:\n" + rules.Text);
        var editor = Gallery.Descendants(window).OfType<ICSharpCode.AvalonEdit.TextEditor>().Single(t => t.IsVisible);
        if (editor.Text != rules.Text) Fail("редактор разошёлся с текстом скрипта");
        while (editor.CanUndo) editor.Undo();
        if (rules.Text != before || rules.IsDirty || rules.ScriptTitle != "Версия в имени контракта") Fail("Ctrl+Z не отменил правку свойств");
        rules.ScriptTypeIndex = 0;
        if (rules.ShowFiles || rules.CanAnalyze || rules.Text.Contains("applies", StringComparison.Ordinal)) Fail("смена типа оставила applies");
        while (editor.CanUndo) editor.Undo();

        // папка сворачивается, открытый скрипт остаётся открытым
        var folder = rules.Rows.Single(r => r.Title == "messaging");
        rules.ToggleFolderCommand.Execute(folder);
        await Idle();
        if (rules.Rows.Any(r => r.File?.Label == "messaging/events.lua") || rules.SelectedFile?.Label != "messaging/event-version.lua") Fail("папка не свернулась");

        // поиск раскрывает папки и показывает строку кода
        rules.Search = "PUBLISH";
        await Idle();
        if (rules.Rows.Where(r => !r.IsFolder).ToArray() is not [{ Line: 8 } hit] || hit.File?.Label != "messaging/event-version.lua")
            throw new InvalidOperationException("Правила: поиск не нашёл строку");
        rules.SelectedRow = hit;
        await gallery.Capture(window, "rules-search");
        rules.Search = "сага";
        if (!rules.NothingFound) Fail("нет «Ничего не найдено»");
        await gallery.Capture(window, "rules-nothing");
        rules.ClearFiltersCommand.Execute(null);
        rules.ToggleFolderCommand.Execute(rules.Rows.Single(r => r.Title == "messaging"));
        await Idle();

        rules.SelectedRow = Row("messaging/broken.lua");
        if (rules.ScriptTypeIndex != -1 || rules.ErrorLine != 3 || !rules.HasHeaderProblem) Fail("ошибка метаданных не видна в свойствах");
        await gallery.Capture(window, "rules-error");

        await CheckRuleOperations(window, rules, dir, gallery);
        await CheckTemplates(window, vm, root, dir, gallery);

        for (var i = 0; i < 38; i++)
            Write($"{new[] { "billing", "contracts", "frontend", "identity", "quality", "search" }[i % 6]}/script-{i:00}.lua",
                $"script {{\n  title = \"Скрипт с длинным названием для проверки обрезки строки {i}\",\n  enabled = {(i % 8 == 7 ? "false" : "true")},\n}}\n");
        rules.RefreshCommand.Execute(null);
        await Idle();
        if (rules.Files.Count != 44 || rules.SelectedFile?.Label != "messaging/broken.lua") Fail("после обновления потерян открытый скрипт");
        await gallery.Capture(window, "rules-large");
        rules.GroupIndex = 1;
        rules.StateIndex = 1;
        await Idle();
        if (rules.Rows.Count(r => !r.IsFolder) != 5 || rules.Rows.Any(r => r.File is { Enabled: true })) Fail("фильтр «Выключенные»");
        // включённый прямо сейчас скрипт остаётся на виду
        rules.SelectedRow = Row("messaging/events.lua");
        await Idle();
        rules.ToggleEnabledCommand.Execute(null);
        await Idle();
        if (!Row("messaging/events.lua").File!.Enabled) Fail("скрипт не включился");
        ((IUnsavedSource)rules).Revert();
        rules.GroupIndex = 0;
        rules.ClearFiltersCommand.Execute(null);
        if (rules.IsDirty) Fail("остались правки");
    }

    /// <summary>v81: выделение нескольких, перенос, выключение, удаление и отмена; шаблон из двух файлов.</summary>
    private static async Task CheckRuleOperations(MainWindow window, RulesViewModel rules, string dir, Gallery gallery)
    {
        static void Fail(string message) => throw new InvalidOperationException("Операции со скриптами: " + message);
        string Disk() => string.Join(" ", Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'))
            .Where(f => !f.EndsWith(".d.lua", StringComparison.Ordinal) && f.EndsWith(".lua", StringComparison.Ordinal) || f.EndsWith(".tpl", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        async Task Idle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        RuleTreeRow Row(string path) => rules.Rows.FirstOrDefault(r => r.File?.Label == path) ?? throw new InvalidOperationException("Операции со скриптами: нет " + path);

        File.WriteAllText(Path.Combine(dir, "messaging", "handler.lua"), "script {\n  title = \"Обработчик события\",\n  type = \"template\",\n}\ntemplate { text = file \"handler.cs.tpl\" }\n");
        File.WriteAllText(Path.Combine(dir, "messaging", "handler.cs.tpl"), "public sealed class {{event}}Handler;\n");
        rules.RefreshCommand.Execute(null);
        await Idle();
        var before = Disk();
        var tree = Gallery.Descendants(window).OfType<ListBox>().Single(l => l.Name == "tree");
        rules.SelectedRow = Row("messaging/handler.lua");
        await Idle();
        foreach (var path in new[] { "messaging/event-version.lua", "gateways/crm.lua" }) tree.SelectedItems.Add(Row(path));
        await Idle();
        if (rules.Picked.Count != 3 || rules.SelectedFile?.Label != "messaging/handler.lua") Fail($"выделено {rules.Picked.Count}, открыт {rules.SelectedFile?.Label}");
        await gallery.Capture(window, "rules-picked");

        // правка черновика перерисовывает дерево, выделение группы остаётся
        rules.Search = "e";
        rules.Search = "";
        await Idle();
        if (tree.SelectedItems.Count != 3) Fail("после перерисовки дерева потеряно выделение");

        rules.SwitchPickedCommand.Execute("off");
        await Idle();
        if (rules.Picked.Count != 3 || rules.Picked.Any(f => f.Enabled) || !rules.CanUndo) Fail("группа не выключилась");
        rules.UndoCommand.Execute(null);
        await Idle();
        if (rules.Picked.Any(f => !f.Enabled)) Fail("выключение не отменилось");

        if (!rules.MoveFiles(rules.Picked, "новая/папка")) Fail("не перенесено: " + rules.Status);
        await Idle();
        if (rules.SelectedFile?.Label != "новая/папка/handler.lua" || rules.Picked.Count != 3 || !File.Exists(Path.Combine(dir, "новая", "папка", "handler.cs.tpl")))
            Fail("после переноса: " + Disk());
        await gallery.Capture(window, "rules-moved");
        rules.UndoCommand.Execute(null);
        await Idle();
        if (Disk() != before) Fail("перенос не отменился: " + Disk());

        rules.ClearPickedCommand.Execute(null);
        await Idle();
        if (rules.HasPicked || tree.SelectedItems.Count != 1) Fail($"выделение не снялось: в списке {tree.SelectedItems.Count}, в модели {rules.Picked.Count}");
        // щелчок по другой строке группы открывает её и снимает группу
        tree.SelectedItems.Add(Row("grpc.lua"));
        rules.SelectedRow = Row("grpc.lua");
        await Idle();
        if (rules.HasPicked || tree.SelectedItems.Count != 1 || rules.SelectedFile?.Label != "grpc.lua") Fail("выбор одной строки не снял группу");
        rules.SelectedRow = Row("messaging/handler.lua");
        await Idle();
        if (!rules.RenameFile(rules.SelectedFile!, "event-handler", copy: false) || rules.SelectedFile?.Label != "messaging/event-handler.lua"
            || !rules.Text.Contains("file \"event-handler.cs.tpl\"", StringComparison.Ordinal)) Fail("переименование: " + rules.Text);
        await Idle();
        if (!rules.DeleteFiles(new[] { rules.SelectedFile! }) || Disk().Contains("handler", StringComparison.Ordinal)) Fail("удаление: " + Disk());
        await Idle();
        rules.UndoCommand.Execute(null);
        rules.UndoCommand.Execute(null);
        await Idle();
        if (Disk() != before || rules.CanUndo) Fail("отмена двух операций: " + Disk());
        File.Delete(Path.Combine(dir, "messaging", "handler.lua"));
        File.Delete(Path.Combine(dir, "messaging", "handler.cs.tpl"));
        rules.RefreshCommand.Execute(null);
        rules.SelectedRow = Row("messaging/broken.lua");
        await Idle();
    }

    /// <summary>v84: структура шаблона на второй вкладке редактора и создание файла через форму.</summary>
    private static async Task CheckTemplates(MainWindow window, MainViewModel vm, string root, string dir, Gallery gallery)
    {
        static void Fail(string message) => throw new InvalidOperationException("Шаблоны: " + message);
        async Task Idle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var rules = vm.Rules;
        var script = Path.Combine(dir, "messaging", "integration-handler.lua");
        var structure = Path.Combine(dir, "messaging", "integration-handler.cs.tpl");
        File.WriteAllText(script, """
            script {
              title = "Обработчик интеграционного события",
              type = "template",
              applies = { files = "src/Services/**/*Handler.cs" },
              tags = { "wolverine", "события" },
            }
            template {
              path = "{{project_dir}}/{{event}}Handler.cs",
              text = file "integration-handler.cs.tpl",
              parts = { usings = "using System.Threading.Tasks;", namespace = "Acme.History.Api", body = "// TODO" },
            }
            """);
        const string body = "{{...usings}}\n\nnamespace {{...namespace}};\n\npublic sealed class {{event}}Handler\n{\n    public async Task Handle({{event}} message{{...deps}})\n    {\n        {{...body}}\n    }\n}\n";
        void Open()
        {
            rules.RefreshCommand.Execute(null);
            rules.SelectedRow = rules.Rows.FirstOrDefault(r => r.File?.Label == "messaging/integration-handler.lua") ?? throw new InvalidOperationException("Шаблоны: скрипта нет в дереве");
        }
        ICSharpCode.AvalonEdit.TextEditor Editor() => Gallery.Descendants(window).OfType<ICSharpCode.AvalonEdit.TextEditor>().Single(t => t.IsVisible);

        // файла структуры ещё нет: вкладка есть, файл создаёт сохранение
        Open();
        await Idle();
        if (!rules.HasStructure || rules.EditorTab != 0 || !rules.IsTemplate || rules.IsDirty) Fail("нет вкладки структуры");
        rules.EditorTab = 1;
        await Idle();
        Editor().Text = body;
        if (rules.StructureText != body || !rules.IsDirty || File.Exists(structure) || rules.Changes.Single().Key != "integration-handler.cs.tpl") Fail("черновик структуры");
        rules.Expanded = false;
        await rules.TestFileCommand.ExecuteAsync(null);
        await Idle();
        if (!rules.Expanded || !rules.Results.Any(r => r.Text.StartsWith("Находок:", StringComparison.Ordinal))
            || File.Exists(structure) || !rules.IsDirty) Fail("проверка структуры: " + string.Join(" / ", rules.Results.Select(r => r.Text)));
        rules.SaveCommand.Execute(null);
        await Idle();
        if (rules.IsDirty || !File.Exists(structure) || File.ReadAllText(structure) != body || rules.EditorTab != 1) Fail("структура не сохранилась: " + rules.Status);
        await gallery.Capture(window, "rules-structure");

        // у файлов один черновик, но пишутся и отменяются они отдельно
        rules.ScriptTitle = "Обработчик события";
        Editor().Document.Insert(0, "// шапка\n");
        if (rules.Changes.Count != 2) Fail($"изменено файлов {rules.Changes.Count}, а не 2");
        ((IUnsavedSource)rules).Revert();
        await Idle();
        if (rules.IsDirty || rules.StructureText != body || Editor().Text != body) Fail("правки не отменились");

        // поиск находит строку структуры и открывает её вкладку
        rules.EditorTab = 0;
        rules.Search = "sealed";
        await Idle();
        if (rules.Rows.SingleOrDefault(r => !r.IsFolder) is not { InStructure: true, Line: 5 } hit) throw new InvalidOperationException("Шаблоны: поиск не нашёл строку структуры");
        rules.SelectedRow = hit;
        await Idle();
        if (rules.EditorTab != 1 || !Editor().SelectedText.Contains("sealed", StringComparison.Ordinal)) Fail("поиск не открыл строку структуры");
        rules.ClearFiltersCommand.Execute(null);
        await Idle();

        using var form = rules.NewForm()!;
        var dialog = new Tools.C4Gen.Desktop.Views.TemplateFileDialog(form, root, "integration-handler", exact: true);
        // Canvas, как у остальных окон: размер не ограничен виртуальным монитором CI
        var surface = (FrameworkElement)dialog.Content;
        dialog.Content = null;
        ((Panel)surface).Background ??= dialog.Background;
        dialog.Content = new Canvas { Children = { surface } };
        dialog.Show();
        try
        {
            for (var i = 0; i < 200 && form.Templates.Count == 0 && form.Tone != "error"; i++) await Task.Delay(50);
            TemplateField Field(string name) => form.Required.Concat(form.Optional).SingleOrDefault(f => f.Name == name) ?? throw new InvalidOperationException($"Шаблоны: в форме нет поля {name}. {form.Message}");
            if (form.CanCreate || form.Tone != "warn" || form.Required.Count != 2 || form.Optional.Count != 4) Fail("пустая форма: " + form.Message);
            Field("project").Value = "Acme.History.Api";
            Field("event").Value = "PaymentCreated";
            await form.Planning;
            if (form.CanCreate || form.Tone != "error") Fail("существующий файл можно создать: " + form.Message);
            Field("event").Value = "PaymentRefunded";
            await form.Planning;
            if (!form.CanCreate || form.FilePath != "src/Services/History/Acme.History.Api/PaymentRefundedHandler.cs") Fail($"{form.FilePath}: {form.Message}");
            var target = Path.Combine(root, form.FilePath);
            if (File.Exists(target)) Fail("файл записан до кнопки");
            foreach (var (width, height) in new[] { (1000, 600), (820, 460) })
            {
                var margin = surface.Margin;
                surface.Width = width - margin.Left - margin.Right;
                surface.Height = height - margin.Top - margin.Bottom;
                dialog.Width = width + 40;
                dialog.Height = height + 60;
                await Idle();
                dialog.UpdateLayout();
                foreach (var (what, element, min) in new (string, FrameworkElement, double)[] { ("кнопка", dialog.accept, 120), ("предпросмотр", dialog.preview, 300), ("поля", dialog.requiredFields, 250), ("путь", dialog.path, 300) })
                    if (element.ActualWidth < min || element.ActualHeight < 18 || element.TranslatePoint(new Point(element.ActualWidth, 0), surface).X > surface.ActualWidth + 1)
                        gallery.LayoutError($"template-form-{width}x{height} · {what}: {element.ActualWidth:F0} × {element.ActualHeight:F0}");
                gallery.CaptureElement(surface, $"template-form-{width}x{height}");
            }
            if (dialog.preview.Text != form.Text || !form.Text.Contains("class PaymentRefundedHandler", StringComparison.Ordinal)) Fail("предпросмотр: " + form.Text);
            if (!await form.CreateAsync() || File.ReadAllText(target) != form.Text) Fail("файл не создан: " + form.Message);
            if (await rules.NewForm()!.CreateAsync()) Fail("незаполненная форма создала файл");
            File.Delete(target);
        }
        finally
        {
            dialog.Close();
        }
        File.Delete(script);
        File.Delete(structure);
        rules.RefreshCommand.Execute(null);
        rules.SelectedRow = rules.Rows.First(r => r.File?.Label == "messaging/broken.lua");
        await Idle();
    }

    /// <summary>UI-02: поиск в «Элемент» и «Кроме элементов» с клавиатуры; в конфиг попадают только выбранные id.</summary>
    private static async Task CheckFocusSearch(MainWindow window, MainViewModel vm, ViewsNode views, Gallery gallery)
    {
        var dirty = vm.Editor.IsDirty;
        views.AddFocus.Execute(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        var focus = views.Selected?.View ?? throw new InvalidOperationException("Не добавлена схема фокуса");
        var pickers = Gallery.Descendants(window).OfType<Tools.C4Gen.Desktop.Views.ElementPicker>().Where(p => p.IsVisible).ToArray();
        var element = pickers.Single(p => !p.AddsToList);
        var except = pickers.Single(p => p.AddsToList);
        if (views.ElementChoices.Length < 3) throw new InvalidOperationException("Мало элементов для поиска");
        var start = focus.Focus;
        var target = views.ElementChoices.Last(c => c.Id != start && c.Id.Contains('.'));
        // часть id без префикса системы, в другом регистре
        var part = target.Id[(target.Id.LastIndexOf('.') + 1)..];
        var queries = new[] { part.ToUpperInvariant(), part.ToLowerInvariant() };

        void Fail(string message) => throw new InvalidOperationException($"Поиск в фокусе: {message}");
        static TextBox Input(Tools.C4Gen.Desktop.Views.ElementPicker picker) => Gallery.Descendants(picker).OfType<TextBox>().First();
        static void TypeText(Tools.C4Gen.Desktop.Views.ElementPicker picker, string text) => Input(picker).Text = text;
        static void Press(Tools.C4Gen.Desktop.Views.ElementPicker picker, System.Windows.Input.Key key)
        {
            var box = Input(picker);
            var source = PresentationSource.FromVisual(box) ?? throw new InvalidOperationException("Поле поиска не в окне");
            box.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, key)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        }
        void Walk(Tools.C4Gen.Desktop.Views.ElementPicker picker)
        {
            for (var i = 0; picker.Highlighted != target; i++)
            {
                if (i > picker.Shown.Count) Fail($"стрелками не дойти до {target.Id}");
                Press(picker, System.Windows.Input.Key.Down);
            }
        }

        // «Элемент»: запрос фильтрует, но не меняет конфиг; выбор — стрелки и Enter
        foreach (var query in queries)
        {
            TypeText(element, query);
            if (!element.IsListOpen || !element.Shown.Contains(target) || element.Shown.Any(c => !c.Matches(query)))
                Fail($"«Элемент» не отфильтрован по {query}");
            if (focus.Focus != start) Fail("текст поиска попал в «Элемент»");
            Walk(element);
            Press(element, System.Windows.Input.Key.Enter);
            if (focus.Focus != target.Id || element.IsListOpen || element.Text != target.Id) Fail("Enter не выбрал элемент");
            element.Value = start;
            if (focus.Focus != start || element.Text != start) Fail("не вернулся исходный элемент");
        }
        TypeText(element, part);
        Walk(element);
        Press(element, System.Windows.Input.Key.Enter);
        TypeText(element, "zz-nothing-matches");
        if (!element.IsListOpen || !element.NothingFound || element.Shown.Count != 0) Fail("нет «Ничего не найдено»");
        Press(element, System.Windows.Input.Key.Enter);
        Press(element, System.Windows.Input.Key.Escape);
        if (element.IsListOpen || element.Text != target.Id || focus.Focus != target.Id) Fail("Esc сбросил «Элемент»");
        TypeText(element, "");
        if (element.Shown.Count != views.ElementChoices.Length || element.Highlighted?.Id != target.Id) Fail("пустой запрос не показал весь список");
        Press(element, System.Windows.Input.Key.Escape);
        if (focus.Focus != target.Id) Fail("очистка поиска сбросила «Элемент»");

        // «Кроме элементов»: Enter подставляет id, Enter или «+» добавляет; текст поиска не добавляется
        var excluded = focus.Except.Elements;
        foreach (var query in queries)
        {
            TypeText(except, query);
            if (!except.Shown.Contains(target) || excluded.Count != 0) Fail($"«Кроме элементов» по {query}");
            Press(except, System.Windows.Input.Key.Escape);
        }
        if (except.Submit() || excluded.Count != 0) Fail("«+» добавил текст поиска");
        Walk(except);
        Press(except, System.Windows.Input.Key.Enter);
        if (except.Text != target.Id || excluded.Count != 0) Fail("выбор не подставил id в поле");
        Press(except, System.Windows.Input.Key.Enter);
        if (excluded.Count != 1 || excluded[0] != target.Id || except.Text != "") Fail("Enter не добавил исключение");
        TypeText(except, "zz-nothing-matches");
        if (!except.NothingFound || except.Submit()) Fail("нет «Ничего не найдено» в «Кроме элементов»");
        Press(except, System.Windows.Input.Key.Escape);
        TypeText(except, "");
        Press(except, System.Windows.Input.Key.Escape);
        if (excluded.Count != 1 || focus.Focus != target.Id) Fail("Esc или очистка сбросили исключения");
        vm.Editor.Refresh();
        await gallery.Capture(window, "views-focus");

        views.Remove.Execute(null);
        vm.Editor.Refresh();
        if (vm.Editor.IsDirty != dirty) Fail("после удаления схемы фокуса остались правки");
        views.Select("domain_gateways");
    }

    private static void CopyFixture(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var dir in new DirectoryInfo(from).GetDirectories())
            if (dir.Name is not ("bin" or "obj" or "node_modules" or ".c4gen" or "docs")
                && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                CopyFixture(dir.FullName, Path.Combine(to, dir.Name));
    }
}
