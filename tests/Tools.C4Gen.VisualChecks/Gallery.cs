using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Tools.C4Gen.Desktop.Editor;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.VisualChecks;

internal sealed class Gallery(string output)
{
    private readonly List<string> pages = [];
    private readonly HashSet<string> warnings = [];

    private int layoutErrors;

    public int Count => pages.Count;

    public void VerifyLayout()
    {
        if (layoutErrors > 0) throw new InvalidOperationException($"Ошибки компоновки: {layoutErrors}. См. index.html");
    }

    public void LayoutError(string message)
    {
        layoutErrors++;
        Warn(message);
    }

    public async Task Capture(Window window, string name, bool summary = false)
    {
        var surface = (Grid)((Canvas)window.Content).Children[0];
        foreach (var (width, height) in new[] { (1280, 720), (1440, 900), (1920, 1080) })
        {
            window.Width = surface.Width = width;
            window.Height = surface.Height = height;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            var id = $"{name}-{width}x{height}";
            Console.WriteLine(id);
            if (Math.Abs(surface.ActualWidth - width) > 1 || Math.Abs(surface.ActualHeight - height) > 1)
                throw new InvalidOperationException($"{id}: {surface.ActualWidth} × {surface.ActualHeight}");
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(surface);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(output, id + ".png"))) encoder.Save(stream);
            pages.Add(id);
            var controls = Descendants(surface).OfType<FrameworkElement>().Where(x => x.IsVisible).ToArray();
            if (name == "profile-environment")
            {
                var vm = (MainViewModel)window.DataContext;
                var chip = controls.OfType<Button>().FirstOrDefault(b => b.Name == "environmentChip");
                var field = controls.OfType<TextBox>().FirstOrDefault(t => t.Text == vm.CustomEnvironment && t.ActualWidth >= 100);
                if (!controls.OfType<ComboBox>().Any(c => c.Name == "environmentPicker" && c.SelectedIndex == 2) ||
                    field is null || chip is null || chip.ActualWidth <= 0 ||
                    chip.TranslatePoint(new Point(chip.ActualWidth, 0), surface).X > width + 1)
                    LayoutError($"{id} · не видны чип или поле окружения");
                if (chip is not null)
                {
                    var labels = Descendants(chip).OfType<TextBlock>().Where(t => t.IsVisible).ToArray();
                    var label = labels.FirstOrDefault(t => t.Text == vm.CustomEnvironment);
                    if (label is null || label.ActualWidth < 100 || label.TextTrimming != TextTrimming.CharacterEllipsis ||
                        label.TranslatePoint(new Point(label.ActualWidth, 0), chip).X > chip.ActualWidth - chip.Padding.Right + 1 ||
                        !labels.Any(t => t.Text == "профиль") ||
                        chip.ToolTip is not string hint || !hint.Contains(vm.CustomEnvironment, StringComparison.Ordinal))
                        LayoutError($"{id} · длинное имя окружения выходит за чип или не читается целиком в подсказке");
                    CheckControlRadius(chip, "bg");
                    CheckControlRadius(chip, "shade");
                }
                if (field is not null) CheckControlRadius(field, "box");

                void CheckControlRadius(Control control, string borderName)
                {
                    if (control.Template?.FindName(borderName, control) is not Border border ||
                        !border.CornerRadius.Equals(new CornerRadius(4)))
                        LayoutError($"{id} · ожидается радиус 4 для {borderName}");
                }
                continue;
            }
            if (name.StartsWith("catalogs-", StringComparison.Ordinal))
            {
                var preview = controls.OfType<Tools.C4Gen.Desktop.Views.CatalogPreview>().Single();
                var catalog = (CatalogsViewModel)preview.DataContext;
                if (preview.ActualWidth < 240 || catalog.SelectedKind is not { HasChanges: true } row ||
                    !controls.OfType<TextBox>().Any(box => box.Text == row.Id && box.ActualWidth >= 100))
                    LayoutError($"{id} · не видна выбранная запись справочника или образец");
                continue;
            }
            if (name.StartsWith("rules", StringComparison.Ordinal))
            {
                var rules = ((MainViewModel)window.DataContext).Rules;
                void Inside(FrameworkElement? element, string what, double minWidth, double minHeight = 12)
                {
                    if (element is null || element.ActualWidth < minWidth || element.ActualHeight < minHeight
                        || element.TranslatePoint(new Point(element.ActualWidth, element.ActualHeight), surface) is var end && (end.X > width || end.Y > height))
                        LayoutError($"{id} · {what}: {element?.ActualWidth:F0} × {element?.ActualHeight:F0} или за краем окна");
                }
                if (name == "rules-empty")
                {
                    Inside(controls.OfType<Button>().FirstOrDefault(b => b.Content is string s && s.Contains("первый скрипт", StringComparison.Ordinal)), "нет кнопки первого скрипта", 120);
                    continue;
                }
                var tree = controls.OfType<ListBox>().Single(l => l.Name == "tree");
                Inside(tree, "дерево", 270, 200);
                Inside(controls.OfType<TextBox>().FirstOrDefault(t => t.Name == "search"), "поле поиска", 150, 26);
                Inside(controls.OfType<TextBox>().FirstOrDefault(t => t.Name == "scriptTitle"), "поле «Название»", 150, 24);
                Inside(controls.OfType<ComboBox>().FirstOrDefault(c => c.Name == "scriptType"), "поле «Тип»", 110, 20);
                Inside(controls.OfType<ICSharpCode.AvalonEdit.TextEditor>().SingleOrDefault(), "редактор", 380, 100);
                foreach (var chip in controls.OfType<ListBoxItem>().Where(c => c.Content is string s && rules.TypeTitles.Contains(s)))
                    if (chip.TranslatePoint(new Point(chip.ActualWidth, 0), tree).X > tree.ActualWidth + 6) LayoutError($"{id} · чип «{chip.Content}» за краем дерева");
                // имя скрипта и переключатель не выходят за дерево
                foreach (var row in tree.Items.Cast<RuleTreeRow>().Where(r => !r.IsFolder))
                {
                    if (tree.ItemContainerGenerator.ContainerFromItem(row) is not ListBoxItem item) continue;
                    var title = Descendants(item).OfType<TextBlock>().FirstOrDefault(t => t.IsVisible && new System.Windows.Documents.TextRange(t.ContentStart, t.ContentEnd).Text == row.Title);
                    if (title is null || title.ActualWidth < 40) LayoutError($"{id} · не видно имени {row.Title}");
                    if (Descendants(item).OfType<System.Windows.Controls.Primitives.ToggleButton>().FirstOrDefault(t => t.IsVisible) is { } toggle
                        && toggle.TranslatePoint(new Point(toggle.ActualWidth, 0), tree).X > tree.ActualWidth) LayoutError($"{id} · переключатель {row.Title} за краем дерева");
                }
                if (name == "rules-search" && !controls.OfType<TextBlock>().Any(t => t.IsVisible && t.DataContext is RuleTreeRow { HasLine: true } hit
                        && new System.Windows.Documents.TextRange(t.ContentStart, t.ContentEnd).Text == hit.LineText))
                    LayoutError($"{id} · не видно найденной строки кода");
                if (name == "rules-picked")
                {
                    var panel = controls.OfType<WrapPanel>().FirstOrDefault(p => p.Name == "picked");
                    Inside(panel, "панель выделенных", 200, 20);
                    if (panel is not null && Descendants(panel).OfType<Button>().Count(b => b.IsVisible && b.ActualWidth > 30) != 4) LayoutError($"{id} · на панели не все действия");
                }
                if (name == "rules-structure")
                {
                    var tabs = controls.OfType<ListBox>().FirstOrDefault(l => l.Name == "editorTabs");
                    Inside(tabs, "вкладки шаблона", 300, 24);
                    if (tabs is not null && Descendants(tabs).OfType<ListBoxItem>().Any(i => i.TranslatePoint(new Point(i.ActualWidth, 0), surface).X > width)) LayoutError($"{id} · вкладка шаблона за краем окна");
                    Inside(controls.OfType<Button>().FirstOrDefault(b => b.Name == "newFile"), "кнопка «Файл из шаблона»", 120, 24);
                }
                if (name == "rules-error" && !controls.OfType<TextBlock>().Any(t => t.Text == rules.HeaderProblem && t.ActualHeight > 0))
                    LayoutError($"{id} · не видно ошибки метаданных");
                continue;
            }
            if (name.StartsWith("quality", StringComparison.Ordinal))
            {
                var main = (MainViewModel)window.DataContext;
                if (name == "quality")
                {
                    // группа видна целиком: правило, название и счётчик в пределах окна
                    var group = main.Quality.Groups[0];
                    var rule = controls.OfType<TextBlock>().FirstOrDefault(t => t.DataContext == group && t.Text == group.RuleId);
                    var count = controls.OfType<TextBlock>().FirstOrDefault(t => t.DataContext == group && t.Text == group.Summary);
                    if (rule is null || count is null || count.TranslatePoint(new Point(count.ActualWidth, 0), surface).X > width)
                        LayoutError($"{id} · группа находок не видна целиком");
                    if (!controls.OfType<TextBlock>().Any(t => t.DataContext is FacetItem))
                        LayoutError($"{id} · не видно фасетов");
                }
                else if (!controls.OfType<TextBlock>().Any(t => t.DataContext is SettingFieldViewModel f && f.Path == "codeAnalyzers" && t.Text == f.Title))
                    LayoutError($"{id} · не видно полей проверки кода");
                continue;
            }
            if (name.StartsWith("analyzers", StringComparison.Ordinal))
            {
                // список узкий, у выбранного — видимые вкладки; в настройках — поля справа от групп без прокрутки вбок
                var list = controls.OfType<ListBox>().FirstOrDefault(l => l.DataContext is MainViewModel && l.ItemsSource is System.Collections.ObjectModel.ObservableCollection<AnalyzerRow>);
                if (list is null || list.ActualWidth > 300) LayoutError($"{id} · список анализаторов не узкий");
                if (name != "analyzers-overview")
                {
                    var fields = controls.OfType<TextBlock>().Where(t => t.DataContext is SettingFieldViewModel && t.Text == ((SettingFieldViewModel)t.DataContext).Title).ToArray();
                    if (fields.Length == 0) LayoutError($"{id} · не видно полей настроек");
                    if (fields.Any(t => t.TranslatePoint(new Point(t.ActualWidth, 0), surface).X > width))
                        LayoutError($"{id} · поле настроек за правым краем");
                }
                continue;
            }
            if (name == "views-focus")
            {
                // UI-02: оба поля с поиском видны и не уже исходных; добавленное исключение — чипом с id
                var node = controls.OfType<ListBox>().Select(l => l.DataContext).OfType<ViewsNode>().FirstOrDefault()
                    ?? throw new InvalidOperationException(id + " · нет формы схем");
                var pickers = controls.OfType<Tools.C4Gen.Desktop.Views.ElementPicker>().ToArray();
                if (pickers.Count(p => !p.AddsToList) != 1 || pickers.Count(p => p.AddsToList) != 1)
                    LayoutError($"{id} · ожидались поля «Элемент» и «Кроме элементов» с поиском");
                foreach (var picker in pickers)
                    if (picker.ActualWidth < 158 || picker.ActualHeight < 30
                        || picker.TranslatePoint(new Point(picker.ActualWidth, 0), surface).X > width)
                        LayoutError($"{id} · поле поиска {picker.ActualWidth:F0} × {picker.ActualHeight:F0} или за правым краем");
                var except = node.Selected?.View?.Except.Elements.SingleOrDefault();
                if (except is null || !controls.OfType<TextBlock>().Any(t => t.Text == except && t.ActualWidth > 0))
                    LayoutError($"{id} · не видно добавленного исключения");
                continue;
            }
            if (name.StartsWith("views", StringComparison.Ordinal))
            {
                var node = controls.OfType<ListBox>().Select(l => l.DataContext).OfType<ViewsNode>().FirstOrDefault();
                if (node is null || node.Id != "domain_gateways" || !node.CanOpen
                    || !controls.OfType<TextBlock>().Any(t => t.Text == node.Summary))
                    throw new InvalidOperationException(id + " · нет схемы или предпросмотра");
                if (node.Empty != (name == "views-empty"))
                    throw new InvalidOperationException(id + " · неверный результат фильтра");
                // Поля этой карточки привязаны к ViewsNode напрямую, без ScalarNode.
                foreach (var value in new[] { node.Title, node.Id })
                    if (!controls.OfType<TextBox>().Any(t => ReferenceEquals(t.DataContext, node)
                        && t.Text == value && t.ActualWidth >= 120 && t.ActualHeight >= 24))
                        LayoutError($"{id} · нет видимого поля схемы «{value}»");
                continue;
            }
            if (name == "elements-auto")
            {
                // UI-01: строки «Авто» в той же таблице, выбранная видна, карточка без полей ввода и без «Удалить»
                var grid = controls.OfType<DataGrid>().Single(g => g.DataContext is ObjectTableNode);
                var table = (ObjectTableNode)grid.DataContext;
                var entry = table.SelectedItem;
                if (entry is not { IsAuto: true } || grid.SelectedItem != entry || grid.Items.Count != table.Rows.Count)
                    throw new InvalidOperationException(id + " · строка «Авто» не выбрана в таблице");
                if (grid.ItemContainerGenerator.ContainerFromItem(entry) is not DataGridRow { IsVisible: true } row
                    || !Descendants(row).OfType<TextBlock>().Any(t => t.IsVisible && t.Text == "Авто")
                    || Descendants(row).OfType<CheckBox>().Any(c => c.IsVisible))
                    LayoutError($"{id} · у строки нет пометки «Авто» или виден флажок");
                var card = controls.OfType<ScrollViewer>().Single(v =>
                    ReferenceEquals(Tools.C4Gen.Desktop.Views.CardDrawer.GetScrollFor(v), entry));
                if (Descendants(card).OfType<FrameworkElement>().Any(c => c.IsVisible && c is TextBox or ComboBox or CheckBox))
                    LayoutError($"{id} · в карточке «Авто» есть поля ввода");
                if (!Descendants(card).OfType<TextBlock>().Any(t => t.IsVisible && t.Text == entry.Auto!.Fqn))
                    LayoutError($"{id} · в карточке нет элемента модели");
                if (controls.OfType<Button>().Any(b => b.Command == table.RemoveCommand))
                    LayoutError($"{id} · у строки «Авто» видна кнопка удаления");
                if (controls.OfType<TextBlock>().Any(t => t.Text == "По соглашениям"))
                    LayoutError($"{id} · остался отдельный блок «По соглашениям»");
                continue;
            }
            if (name.StartsWith("sources", StringComparison.Ordinal))
            {
                var list = controls.OfType<Tools.C4Gen.Desktop.Views.SourceListBox>().Single();
                var sources = (SourceListNode)list.DataContext;
                var entry = sources.SelectedItem ?? throw new InvalidOperationException("Нет выбранного источника");
                var right = list.TranslatePoint(new Point(list.ActualWidth, 0), surface).X;
                if (name == "sources-result")
                {
                    var units = entry.SourceResult?.Units;
                    if (string.IsNullOrWhiteSpace(units) || !controls.OfType<TextBlock>().Any(t =>
                        t.Text == units && t.TranslatePoint(new Point(), surface).X >= right && t.ActualHeight > 0))
                        LayoutError($"{id} · нет результатов справа от списка");
                    continue;
                }
                foreach (var key in new[] { "analyzer", "kind", "path", "system", "id" })
                {
                    var field = controls.FirstOrDefault(c => (c is TextBox or ComboBox) &&
                        c.DataContext is ScalarNode node && node.Name == key);
                    if (field is null || field.TranslatePoint(new Point(), surface).X < right ||
                        field.TranslatePoint(new Point(0, field.ActualHeight), surface).Y > height - 40)
                        LayoutError($"{id} · поле {key} вне видимой части карточки");
                }
            }
            else if (!summary)
            {
                var grid = controls.OfType<DataGrid>().Single(g => g.DataContext is ObjectTableNode);
                var table = (ObjectTableNode)grid.DataContext;
                var entry = table.SelectedItem ?? throw new InvalidOperationException(id + " · запись не выбрана");
                var rowVisual = (DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(entry);
                var origin = rowVisual.TranslatePoint(new Point(), surface);
                var rect = new Int32Rect((int)origin.X + 2, (int)origin.Y + 2,
                    (int)rowVisual.ActualWidth - 4, (int)rowVisual.ActualHeight - 4);
                var pixels = new byte[rect.Width * rect.Height * 4];
                bitmap.CopyPixels(rect, pixels, rect.Width * 4, 0);
                var selectedColor = ((SolidColorBrush)grid.FindResource("C.Selected")).Color;
                var matching = 0;
                for (var offset = 0; offset < pixels.Length; offset += 4)
                    if (pixels[offset] == selectedColor.B && pixels[offset + 1] == selectedColor.G &&
                        pixels[offset + 2] == selectedColor.R) matching++;
                if (matching < rect.Width * rect.Height / 4)
                    LayoutError($"{id} · не виден цвет выделения строки");
                var right = grid.TranslatePoint(new Point(grid.ActualWidth, 0), surface).X;
                var card = controls.OfType<ScrollViewer>().Single(v =>
                    ReferenceEquals(Tools.C4Gen.Desktop.Views.CardDrawer.GetScrollFor(v), entry));
                if (grid.SelectedItem != entry || card.TranslatePoint(new Point(), surface).X < right ||
                    card.ActualHeight < 100 || card.ScrollableWidth > 1 ||
                    grid.Columns.Sum(c => c.ActualWidth) > grid.ActualWidth + 1)
                    LayoutError($"{id} · проверьте ширину таблицы и расположение карточки");
                var fields = Descendants(card).OfType<FrameworkElement>()
                    .Where(c => c.IsVisible && (c is TextBox or ComboBox) && c.DataContext is ScalarNode).ToList();
                void Pair(ObjectNode node, string first, string second)
                {
                    var row = node.Rows.Single(r => r.Left.Name == first);
                    if (row.Right?.Name != second)
                        throw new InvalidOperationException($"{id} · нет пары {first}, {second}");
                    var a = fields.First(c => ReferenceEquals(c.DataContext, row.Left));
                    var b = fields.First(c => ReferenceEquals(c.DataContext, row.Right));
                    var leftPoint = a.TranslatePoint(new Point(), surface);
                    var rightPoint = b.TranslatePoint(new Point(), surface);
                    if (leftPoint.X + a.ActualWidth > rightPoint.X + 1 || Math.Abs(leftPoint.Y - rightPoint.Y) > 8)
                        LayoutError($"{id} · {first} и {second} должны быть рядом");
                }
                if (table.HasTypeFilter)
                {
                    Pair(entry.Node, "type", "id");
                    if (!grid.Columns.Any(c => Equals(c.Header, "id / Тип")))
                        LayoutError($"{id} · отсутствует столбец id / Тип");
                }
                else Pair(entry.Node, "id", "title");
                if (name == "actors")
                {
                    var uses = entry.Node.Children.OfType<ObjectListNode>().Single(n => n.Name == "uses");
                    Pair(uses.Items.Single().Node, "to", "title");
                }
            }
            if (summary)
            {
                var tabs = controls.OfType<ListBox>().Single(b => b.ItemsSource is IReadOnlyList<string> labels
                    && labels.Count == 3 && labels[0] == "Сводка");
                if (name == "summary-empty")
                {
                    if (tabs.IsEnabled || !controls.OfType<TextBlock>().Any(t => t.Text.StartsWith("Сводка появится", StringComparison.Ordinal)))
                        throw new InvalidOperationException(id + " · нет подсказки до запуска или доступны другие вкладки");
                    continue;
                }
                var model = (MainViewModel)window.DataContext;
                if (!tabs.IsEnabled || model.Summary is not { } info
                    || !controls.OfType<TextBlock>().Any(t => t.Text == info.Status)
                    || !controls.OfType<TextBox>().Any(t => t.Text == info.Files && t.ActualHeight > 0))
                    throw new InvalidOperationException(id + " · нет результата или списка файлов");
                var tiles = controls.OfType<Button>().Where(b => b.DataContext is ResultTile).ToList();
                if (tiles.Count != 6) throw new InvalidOperationException($"{id}: плиток {tiles.Count} из 6");
                foreach (var button in tiles)
                {
                    var tile = (ResultTile)button.DataContext;
                    var text = Descendants(button).OfType<TextBlock>().Where(t => t.IsVisible).ToArray();
                    if (button.ActualHeight < 60 || !text.Any(t => t.Text == tile.Value && t.ActualHeight > 0)
                        || !text.Any(t => t.Text == tile.Label && t.ActualHeight > 0))
                        LayoutError($"{id} · {tile.Label} · проверьте содержимое плитки, высота {button.ActualHeight:F0}");
                }
            }
            else
            {
                var fields = controls.OfType<TextBox>().Where(t => t.DataContext is ScalarNode { HasChoices: false }).ToList();
                if (fields.Count == 0) throw new InvalidOperationException($"{id}: форма не открылась");
                foreach (var box in fields)
                {
                    if (box.ActualWidth < 120 || box.ActualHeight < 24)
                        LayoutError($"{id} · {((ScalarNode)box.DataContext).Name} · поле {box.ActualWidth:F0} × {box.ActualHeight:F0}");
                    if (box.DataContext is ScalarNode { HasProblem: true } node &&
                        !controls.OfType<TextBlock>().Any(t => ReferenceEquals(t.DataContext, node)
                            && t.Text == node.ProblemText && t.ActualWidth > 0 && t.ActualHeight > 0))
                        LayoutError($"{id} · {node.Name} · нет сообщения у поля");
                }
            }
        }
    }

    /// <summary>Снимок отдельного окна (справка): поверхность уже размещена в Canvas нужного размера.</summary>
    public void CaptureElement(FrameworkElement surface, string id)
    {
        Console.WriteLine(id);
        var width = (int)Math.Round(surface.ActualWidth);
        var height = (int)Math.Round(surface.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(surface);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(Path.Combine(output, id + ".png"))) encoder.Save(stream);
        pages.Add(id);
    }

    private void Warn(string message)
    {
        if (warnings.Add(message)) Console.WriteLine("::warning::" + message);
    }

    public void Finish()
    {
        if (new FileInfo(Path.Combine(output, "bindings.log")) is { Exists: true, Length: > 0 })
            Warn("Ошибки привязок WPF — см. bindings.log");
        var html = "<!doctype html><meta charset=utf-8><title>c4gen · Acme</title>" +
            "<style>body{background:#1c1b20;color:white;font:16px system-ui;margin:2em}img{max-width:100%}a{color:#cbbaff}</style>" +
            $"<h1>Acme · {pages.Count} из 30 снимков</h1>" +
            string.Join(" · ", pages.Select(id => $"<a href='#{id}'>{id}</a>")) +
            "<ul>" + string.Concat(warnings.Select(w => $"<li>{WebUtility.HtmlEncode(w)}</li>")) + "</ul>" +
            string.Concat(pages.Select(id => $"<h2 id='{id}'>{id}</h2><a href='{id}.png'><img loading='lazy' src='{id}.png' alt='{id}'></a>"));
        File.WriteAllText(Path.Combine(output, "index.html"), html);
    }

    internal static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
