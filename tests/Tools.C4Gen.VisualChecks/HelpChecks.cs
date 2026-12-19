using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Tools.C4Gen.Desktop;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.VisualChecks;

/// <summary>
/// UI-03: окно «Справка c4gen» — открытие по F1, поле поиска в шапке, запрос grpc, переход к результату,
/// сообщение «ничего не найдено» и очистка (Esc, ✕) при обычном и минимальном размере окна.
/// </summary>
internal static class HelpChecks
{
    public static async Task Run(MainWindow main, Gallery gallery)
    {
        var mainVm = (MainViewModel)main.DataContext;
        var f1 = main.InputBindings.OfType<KeyBinding>().SingleOrDefault(b => b.Key == Key.F1 && b.Modifiers == ModifierKeys.None)
            ?? throw new InvalidOperationException("У главного окна нет F1");
        if (!ReferenceEquals(f1.Command, mainVm.HelpCommand)) throw new InvalidOperationException("F1 не открывает справку");
        f1.Command.Execute(f1.CommandParameter);
        await Idle();
        var help = HelpWindow.Current ?? throw new InvalidOperationException("Справка не открылась по F1");
        var vm = help.ViewModel;
        if (vm.Topics.Count < 10) throw new InvalidOperationException($"Справка: статей {vm.Topics.Count}, ожидается папка Help");
        var opened = vm.SelectedTopic ?? throw new InvalidOperationException("По F1 не открыта статья");

        // Canvas, как у главного окна: размер не ограничен виртуальным монитором CI.
        var surface = (FrameworkElement)help.Content;
        help.Content = null;
        ((Panel)surface).Background ??= help.Background;
        help.Content = new Canvas { Children = { surface } };
        try
        {
            foreach (var (width, height) in new[] { (1200, 820), ((int)help.MinWidth, (int)help.MinHeight) })
            {
                var size = $"{width}x{height}";
                help.Width = surface.Width = width;
                help.Height = surface.Height = height;
                vm.Search = "";
                vm.Open(opened.Id);
                await Idle();
                help.UpdateLayout();

                CheckHeader(help, surface, gallery, size);
                if (!help.searchHint.IsVisible || help.searchHint.Text != "Поиск по справке" || help.searchHint.ActualWidth < 100 || help.searchClear.IsVisible)
                    gallery.LayoutError($"help-{size} · не видна подсказка «Поиск по справке»");
                gallery.CaptureElement(surface, $"help-{size}");

                // ввод: как с клавиатуры, через привязку поля
                await Type(help, "grpc");
                var results = help.topicList.Items.Cast<HelpTopic>().ToList();
                if (vm.Search != "grpc" || results.Count == 0 || results.Count >= vm.Topics.Count
                    || results.Any(t => !HelpSearch.Matches(t, "grpc")) || vm.NoMatches)
                    throw new InvalidOperationException($"help-{size}: запрос grpc дал {results.Count} из {vm.Topics.Count}");
                if (help.searchHint.IsVisible || !help.searchClear.IsVisible)
                    gallery.LayoutError($"help-{size} · подсказка не скрылась или нет кнопки очистки");
                if (help.searchBox.Template.FindName("PART_ContentHost", help.searchBox) is not ScrollViewer host || host.ActualWidth < 120)
                    gallery.LayoutError($"help-{size} · вводимый текст не помещается в поле");
                CheckHeader(help, surface, gallery, size);

                // переход к результату: последняя найденная статья
                var target = results[^1];
                help.topicList.SelectedItem = target;
                await Idle();
                if (vm.SelectedTopic != target || vm.Document is not { } doc || !help.article.IsVisible
                    || !new TextRange(doc.ContentStart, doc.ContentEnd).Text.Contains("grpc", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"help-{size}: результат «{target.Title}» не открылся");
                gallery.CaptureElement(surface, $"help-grpc-{size}");

                // нет совпадений: сообщение вместо пустой панели
                await Type(help, "нет-такого-слова-xyz");
                if (!vm.NoMatches || help.topicList.Items.Count != 0 || !help.noMatchesPanel.IsVisible || !help.noMatchesList.IsVisible || help.article.IsVisible)
                    throw new InvalidOperationException($"help-{size}: нет сообщения «Ничего не найдено»");
                gallery.CaptureElement(surface, $"help-empty-{size}");

                // Esc в поле возвращает полное оглавление и открытую статью
                help.searchBox.Focus();
                help.searchBox.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(help.searchBox), 0, Key.Escape)
                    { RoutedEvent = Keyboard.KeyDownEvent });
                await Idle();
                if (vm.Search != "" || vm.NoMatches || help.topicList.Items.Count != vm.Topics.Count || vm.SelectedTopic != target || !help.searchHint.IsVisible)
                    throw new InvalidOperationException($"help-{size}: Esc не вернул оглавление");

                // ✕ в поле
                await Type(help, "grpc");
                help.searchClear.Command.Execute(null);
                await Idle();
                if (vm.Search != "" || help.topicList.Items.Count != vm.Topics.Count)
                    throw new InvalidOperationException($"help-{size}: ✕ не очистил поиск");
            }

            // F1 при активном запросе: нужная статья открывается и видна в оглавлении
            await Type(help, "нет-такого-слова-xyz");
            f1.Command.Execute(f1.CommandParameter);
            await Idle();
            if (vm.SelectedTopic != opened || !help.topicList.Items.Contains(opened) || vm.NoMatches)
                throw new InvalidOperationException("F1 при активном запросе не открыл статью");
        }
        finally
        {
            help.Close();
        }
    }

    private static void CheckHeader(HelpWindow help, FrameworkElement surface, Gallery gallery, string size)
    {
        Rect Bounds(FrameworkElement e) => e.TransformToAncestor(surface).TransformBounds(new Rect(e.RenderSize));
        var bar = Bounds(help.titleBar);
        var box = Bounds(help.searchBox);
        var title = Bounds(help.titleText);
        var caption = Bounds(help.captionButtons);
        if (box.Width < 200 || box.Height < 28 || box.Height > bar.Height)
            gallery.LayoutError($"help-{size} · поле поиска {box.Width:F0} × {box.Height:F0}");
        if (box.IntersectsWith(title) || box.IntersectsWith(caption) || box.Right > surface.ActualWidth || !bar.Contains(box))
            gallery.LayoutError($"help-{size} · поле поиска перекрывает заголовок или кнопки окна");
        var titleWidth = TextWidth(help.titleText);
        if (title.Width + 0.5 < titleWidth) gallery.LayoutError($"help-{size} · заголовок обрезан");
    }

    private static async Task Type(HelpWindow help, string text)
    {
        help.searchBox.Focus();
        help.searchBox.Text = text;
        help.searchBox.CaretIndex = text.Length;
        // Delay=200 у привязки: ждём, как пользователь, а не форсируем UpdateSource
        await Task.Delay(400);
        await Idle();
        if (help.ViewModel.Search != text) throw new InvalidOperationException($"Запрос «{text}» не дошёл до справки");
    }

    private static async Task Idle()
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Application.Current.Windows.OfType<Window>().ToList().ForEach(w => w.UpdateLayout());
    }

    /// <summary>Ширина текста без обрезки.</summary>
    private static double TextWidth(TextBlock block) =>
        new System.Windows.Media.FormattedText(block.Text, System.Globalization.CultureInfo.CurrentUICulture, block.FlowDirection,
            new System.Windows.Media.Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch),
            block.FontSize, block.Foreground, System.Windows.Media.VisualTreeHelper.GetDpi(block).PixelsPerDip).WidthIncludingTrailingWhitespace;
}
