using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Tools.C4Gen.Desktop.ViewModels;
using Tools.C4Gen.Desktop.Views;

namespace Tools.C4Gen.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel vm = new();
    private int blankAttempts;
    private int navigationId;
    private string? pendingStaticFolder;

    private void OpenEnvironment(object sender, RoutedEventArgs e)
    {
        vm.Nav.Open(NavPage.Profile);
        Dispatcher.InvokeAsync(() =>
        {
            environmentPicker.BringIntoView();
            environmentPicker.Focus();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    public MainWindow()
    {
        InitializeComponent();
        DataContext = vm;
        ChromeHelper.Attach(this, titleBar, root);
        titleIcon.MouseLeftButtonUp += (_, e) => ShowSystemMenu(e);

        // профиль WebView2 — в %AppData% (папка приложения может быть только для чтения)
        webView.CreationProperties = new Microsoft.Web.WebView2.Wpf.CoreWebView2CreationProperties
        {
            UserDataFolder = System.IO.Path.Combine(Services.ProfileStore.Folder, "webview2"),
        };
        webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x16, 0x15, 0x1A);
        webView.CoreWebView2InitializationCompleted += OnWebViewReady;
        webView.NavigationCompleted += OnNavigationCompleted;
        SetupRuleEditor();
        vm.Editor.RevealLineRequested += RevealRawLine;
        vm.Preview.NavigateRequested += uri =>
        {
            if (webView.CoreWebView2 is { } core) core.Navigate(uri.AbsoluteUri);
            else webView.Source = uri;
        };
        vm.Preview.ReloadRequested += ReloadPage;
        vm.Preview.MapFolder = MapStaticFolderAsync;
        // приветствие — когда главное окно уже нарисовано
        Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(vm.OnStartup), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    // ================================================================== редактор правил

    private bool syncingRule;

    /// <summary>
    /// TextEditor (AvalonEdit) не умеет привязку Text — синхронизация с RulesViewModel.Text в обе стороны,
    /// подсветка Lua, автодополнение API, переход к строке и подсветка ошибки.
    /// </summary>
    private void SetupRuleEditor()
    {
        var rules = vm.Rules;
        ruleEditor.SyntaxHighlighting = LuaHighlighting.Get();
        ruleEditor.Options.ConvertTabsToSpaces = true;
        ruleEditor.Options.IndentationSize = 2;
        ruleEditor.Options.HighlightCurrentLine = true;
        ruleEditor.Options.EnableHyperlinks = false;
        ruleEditor.TextArea.SelectionBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x66, 0x7E, 0x57, 0xC2));
        ruleEditor.TextArea.Caret.CaretBrush = System.Windows.Media.Brushes.White;
        ruleEditor.Text = rules.Text;
        RuleCompletion.Attach(ruleEditor);
        ruleEditor.TextArea.TextView.LineTransformers.Add(new RuleErrorHighlight(() => rules.ErrorLine));

        ruleEditor.TextChanged += (_, _) =>
        {
            if (syncingRule) return;
            syncingRule = true;
            rules.Text = ruleEditor.Text;
            syncingRule = false;
        };
        rules.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RulesViewModel.ErrorLine)) ruleEditor.TextArea.TextView.Redraw();
            if (e.PropertyName != nameof(RulesViewModel.Text) || syncingRule || ruleEditor.Text == rules.Text) return;
            syncingRule = true;
            ruleEditor.Text = rules.Text;
            ruleEditor.ScrollToHome();
            syncingRule = false;
        };
        rules.GoToLineRequested += line =>
        {
            var document = ruleEditor.Document;
            if (document.LineCount == 0) return;
            var target = document.GetLineByNumber(Math.Clamp(line, 1, document.LineCount));
            ruleEditor.ScrollToLine(target.LineNumber);
            ruleEditor.Select(target.Offset, target.Length);
            ruleEditor.Focus();
        };
    }

    private void RuleMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RuleFileRow row, ContextMenu: { } menu } button) return;
        e.Handled = true;
        vm.Rules.SelectedFile = row;
        menu.DataContext = vm.Rules;
        menu.PlacementTarget = button;
        menu.IsOpen = true;
    }

    private void RuleToggle(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RuleFileRow row }) return;
        vm.Rules.SelectedFile = row;
        vm.Rules.ToggleEnabledCommand.Execute(null);
    }

    /// <summary>Место из плашки формата → строка в сыром JSON: выделить и прокрутить (после того как поле стало видимым).</summary>
    private void RevealRawLine(int line) => Dispatcher.BeginInvoke(new Action(() =>
    {
        rawJson.Focus();
        var index = Math.Clamp(line - 1, 0, Math.Max(0, rawJson.LineCount - 1));
        var start = rawJson.GetCharacterIndexFromLineIndex(index);
        if (start < 0) return;
        rawJson.Select(start, Math.Max(0, rawJson.GetLineLength(index)));
        rawJson.ScrollToLine(index);
    }), System.Windows.Threading.DispatcherPriority.Background);

    private void ShowSystemMenu(MouseButtonEventArgs e)
    {
        var point = titleIcon.PointToScreen(new Point(0, titleIcon.ActualHeight));
        // PointToScreen даёт пиксели устройства, ShowSystemMenu ждёт DIP
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is { } target) point = target.TransformFromDevice.Transform(point);
        SystemCommands.ShowSystemMenu(this, point);
        e.Handled = true;
    }

    private void ViewSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is ViewBranch { View: { } view }) vm.Preview.Select(view);
    }

    private void RevealSelection(object sender, RoutedEventArgs e)
    {
        if (sender == e.OriginalSource && sender is FrameworkElement element)
            element.Dispatcher.BeginInvoke(new Action(() => element.BringIntoView()));
    }

    private void ConfigureView(object sender, RoutedEventArgs e)
    {
        if (vm.Preview.SelectedView is not { } view) return;
        var id = Editor.ViewsNode.AutomaticKey(view) ?? view.Id;
        vm.RevealConfig("Схемы", id);
    }

    private void OpenCrumb(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ViewBranch branch }) return;
        var depth = Array.IndexOf(vm.Preview.Crumbs, branch);
        vm.Preview.Search = "";
        if (depth >= 0 && depth < vm.Preview.Crumbs.Length) vm.Preview.Crumbs[depth].Reveal();
    }

    // LikeC4 1.62.0. В /embed нет переходов. Оставляем интерактивный /view и его штатную кнопку.
    private const string DiagramScript = """
        (() => {
            if (window.__c4genTree) return;
            window.__c4genTree = true;
            const style = document.createElement('style');
            style.textContent = '.likec4-navigation-panel__root { display: none !important }';
            document.head.append(style);
            document.addEventListener('dblclick', event => {
                if (event.target.closest('button,a,input')) return;
                const node = event.target.closest('.react-flow__node');
                const nav = node?.querySelector('button[aria-label="Navigate to view"]');
                if (!nav) return;
                event.stopPropagation();
                event.preventDefault();
                nav.click();
            }, true);
        })()
        """;

    private void OnWebViewReady(object? sender, CoreWebView2InitializationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
        {
            vm.Preview.ReportBlankPage(3);
            vm.AddLog("WebView2 не запустился: " + e.InitializationException?.Message);
            return;
        }
        if (pendingStaticFolder is { } folder)
        {
            MapFolder(webView.CoreWebView2, folder);
            pendingStaticFolder = null;
        }
        var browser = webView.CoreWebView2;
        browser.Settings.AreDefaultContextMenusEnabled = false;
        browser.SourceChanged += (_, _) =>
        {
            if (Uri.TryCreate(browser.Source, UriKind.Absolute, out var page)) vm.Preview.AcceptPage(page);
        };
        browser.DOMContentLoaded += async (_, _) =>
        {
            if (!Uri.TryCreate(browser.Source, UriKind.Absolute, out var page) || !vm.Preview.AcceptPage(page)) return;
            try { await browser.ExecuteScriptAsync(DiagramScript); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                vm.AddLog("Навигация LikeC4. " + ex.Message);
            }
        };
        // упал процесс страницы/рендера — просто перезагрузить
        webView.CoreWebView2.ProcessFailed += (_, args) =>
        {
            vm.AddLog("WebView2: процесс упал (" + args.ProcessFailedKind + "), перезагрузка");
            Dispatcher.BeginInvoke(new Action(ReloadPage));
        };
    }

    /// <summary>Статическая сборка LikeC4: папка показывается как https://c4gen.preview/…</summary>
    /// <remarks>
    /// Если WebView2 ещё не создан (вкладку успели сменить), не ждём его — иначе сборка «зависнет»:
    /// папка запоминается и подключается в CoreWebView2InitializationCompleted, до первой навигации.
    /// </remarks>
    private Task MapStaticFolderAsync(string folder)
    {
        if (webView.CoreWebView2 is { } core) MapFolder(core, folder);
        else pendingStaticFolder = folder;
        return Task.CompletedTask;
    }

    private static void MapFolder(CoreWebView2 core, string folder)
    {
        core.ClearVirtualHostNameToFolderMapping(PreviewViewModel.StaticHost);
        core.SetVirtualHostNameToFolderMapping(PreviewViewModel.StaticHost, folder, CoreWebView2HostResourceAccessKind.Allow);
    }

    private void ReloadPage()
    {
        blankAttempts = 0;
        if (webView.CoreWebView2 is { } core && vm.Preview.Address is { } address && address.Scheme != "about") core.Navigate(address.ToString());
    }

    /// <summary>
    /// Страхуемся от белого экрана: через несколько секунд после загрузки проверяем, что LikeC4 что-то нарисовал.
    /// Нет — перезагружаем (до трёх раз), дальше — честное сообщение с кнопкой «Перезапустить».
    /// </summary>
    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        var address = vm.Preview.Address;
        if (address is null || address.Scheme == "about") return;
        var id = ++navigationId;
        await Task.Delay(e.IsSuccess ? 4000 : 1500);
        if (id != navigationId || webView.CoreWebView2 is null) return;

        var rendered = false;
        if (e.IsSuccess)
        {
            try
            {
                const string probe = "(() => !!document.querySelector('.react-flow, .react-flow__renderer, svg, canvas') || (document.body && document.body.innerText.trim().length > 40))()";
                rendered = await webView.CoreWebView2.ExecuteScriptAsync(probe) == "true";
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
            }
        }
        if (id != navigationId) return;
        if (rendered)
        {
            blankAttempts = 0;
            vm.Preview.ReportRendered();
            return;
        }
        blankAttempts++;
        vm.Preview.ReportBlankPage(blankAttempts);
        if (blankAttempts < 3) webView.CoreWebView2.Reload();
    }

    /// <summary>
    /// Запасной путь слежения за c4gen.json (v53): окно стало активным — прочитать файл (сетевые диски, пропущенные события).
    /// Вернулись из VS Code после сохранения — правка видна сразу, без ожидания события.
    /// </summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        vm.Editor.CheckDisk();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // несохранённое: «Отмена» оставляет окно открытым (0.7.17)
        if (!vm.ConfirmDiscard())
        {
            e.Cancel = true;
            return;
        }
        // worker завершится сам, когда закроется его stdin вместе с нашим процессом; node LikeC4 — через Job Object
        _ = vm.DisposeAsync();
        base.OnClosing(e);
    }
}
