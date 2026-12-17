using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace Tools.C4Gen.Desktop.Views;

/// <summary>
/// Своя шапка окна поверх WindowChrome:
/// • системная полоса заголовка убрана, перетаскивание и двойной клик — по пустому месту шапки;
/// • тень и скругление углов — от Windows 11 (DWM), тёмная рамка в цвет шапки;
/// • Snap Layouts: над нашей кнопкой «развернуть» Windows видит свою (HTMAXBUTTON) и показывает меню раскладок;
/// • в развёрнутом окне содержимое не вылезает за край экрана.
/// Интерактивные элементы шапки помечаются WindowChrome.IsHitTestVisibleInChrome="True".
/// </summary>
public static class ChromeHelper
{
    private const int WmNcHitTest = 0x0084;
    private const int WmNcMouseMove = 0x00A0;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmNcLButtonUp = 0x00A2;
    private const int WmNcMouseLeave = 0x02A2;
    private const int WmMouseMove = 0x0200;
    private const int HtMaxButton = 9;

    /// <summary>Подсветка кнопки «развернуть», пока над ней курсор (мышь в этот момент «в рамке» окна, IsMouseOver не работает).</summary>
    public static readonly DependencyProperty IsHotProperty =
        DependencyProperty.RegisterAttached("IsHot", typeof(bool), typeof(ChromeHelper), new PropertyMetadata(false));

    public static bool GetIsHot(DependencyObject o) => (bool)o.GetValue(IsHotProperty);
    public static void SetIsHot(DependencyObject o, bool value) => o.SetValue(IsHotProperty, value);

    public static readonly DependencyProperty IsPressedProperty =
        DependencyProperty.RegisterAttached("IsPressed", typeof(bool), typeof(ChromeHelper), new PropertyMetadata(false));

    public static bool GetIsPressed(DependencyObject o) => (bool)o.GetValue(IsPressedProperty);
    public static void SetIsPressed(DependencyObject o, bool value) => o.SetValue(IsPressedProperty, value);

    /// <summary>
    /// Включить шапку. titleBar — элемент шапки (по его высоте считается зона перетаскивания),
    /// root — корневой элемент содержимого (ему ставится отступ в развёрнутом окне).
    /// </summary>
    public static void Attach(Window window, FrameworkElement titleBar, FrameworkElement root)
    {
        var chrome = new WindowChrome
        {
            CaptionHeight = 40,
            ResizeBorderThickness = new Thickness(6),
            // 1px «стекла» снизу сохраняет системную тень и скругление Windows 11
            GlassFrameThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        };
        WindowChrome.SetWindowChrome(window, chrome);
        titleBar.SizeChanged += (_, _) => chrome.CaptionHeight = Math.Max(titleBar.ActualHeight - chrome.ResizeBorderThickness.Top, 24);

        // кнопку «развернуть» ищем один раз (WM_NCHITTEST приходит очень часто)
        FrameworkElement? maximize = null;
        window.Loaded += (_, _) => maximize = FindMaximizeButton(window);
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            ApplyDwm(hwnd);
            HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) => Hook(window, maximize, msg, w, l, ref handled));
        };
        window.StateChanged += (_, _) => UpdateMaximizedPadding(window, root);
        window.Loaded += (_, _) => UpdateMaximizedPadding(window, root);
    }

    /// <summary>Тёмный режим рамки, скругление, цвет рамки — молча игнорируется на Windows 10.</summary>
    private static void ApplyDwm(IntPtr hwnd)
    {
        try
        {
            var on = 1;
            DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            var round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE = ROUND
            var border = 0x0049454F; // COLORREF 0x00BBGGRR → #4F4549 (близко к C.Outline)
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int)); // DWMWA_BORDER_COLOR
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    private static void UpdateMaximizedPadding(Window window, FrameworkElement root)
    {
        if (window.WindowState != WindowState.Maximized)
        {
            root.Margin = new Thickness(0);
            return;
        }
        // развёрнутое окно Windows выдвигает за экран на толщину рамки — возвращаем это отступом
        var hwnd = new WindowInteropHelper(window).Handle;
        var dpi = hwnd == IntPtr.Zero ? 96u : GetDpiForWindow(hwnd);
        if (dpi == 0) dpi = 96;
        var px = GetSystemMetricsForDpi(32, dpi) + GetSystemMetricsForDpi(92, dpi); // SM_CXFRAME + SM_CXPADDEDBORDER
        var dip = px * 96.0 / dpi;
        root.Margin = new Thickness(dip, dip, dip, dip);
    }

    private static IntPtr Hook(Window window, FrameworkElement? button, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (button is null || !button.IsVisible) return IntPtr.Zero;
        switch (msg)
        {
            case WmNcHitTest:
                if (IsOver(button, lParam))
                {
                    handled = true;
                    return HtMaxButton;
                }
                SetIsHot(button, false);
                break;
            case WmNcMouseMove:
                SetIsHot(button, wParam.ToInt32() == HtMaxButton);
                if (wParam.ToInt32() != HtMaxButton) SetIsPressed(button, false);
                break;
            case WmNcMouseLeave:
            case WmMouseMove:
                SetIsHot(button, false);
                SetIsPressed(button, false);
                break;
            case WmNcLButtonDown when wParam.ToInt32() == HtMaxButton:
                SetIsPressed(button, true);
                handled = true;
                break;
            case WmNcLButtonUp when wParam.ToInt32() == HtMaxButton:
                if (GetIsPressed(button))
                    window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                SetIsPressed(button, false);
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    private static bool IsOver(FrameworkElement element, IntPtr lParam)
    {
        var x = (short)(lParam.ToInt64() & 0xFFFF);
        var y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        try
        {
            var point = element.PointFromScreen(new Point(x, y));
            return point.X >= 0 && point.Y >= 0 && point.X < element.ActualWidth && point.Y < element.ActualHeight;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static FrameworkElement? FindMaximizeButton(DependencyObject root)
    {
        if (root is FrameworkElement { Name: "PART_Maximize" } fe) return fe;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            if (FindMaximizeButton(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        }
        return null;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);
}

/// <summary>Кнопки окна: свернуть, развернуть/восстановить, закрыть (глифы Segoe Fluent Icons).</summary>
public sealed class CaptionButtons : Control
{
    static CaptionButtons() => DefaultStyleKeyProperty.OverrideMetadata(typeof(CaptionButtons), new FrameworkPropertyMetadata(typeof(CaptionButtons)));

    /// <summary>Показывать «свернуть/развернуть» (у диалогов — только «закрыть» и «свернуть»).</summary>
    public static readonly DependencyProperty CanMaximizeProperty =
        DependencyProperty.Register(nameof(CanMaximize), typeof(bool), typeof(CaptionButtons), new PropertyMetadata(true));

    public bool CanMaximize
    {
        get => (bool)GetValue(CanMaximizeProperty);
        set => SetValue(CanMaximizeProperty, value);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Minimize") is Button min) min.Click += (_, _) => SystemCommands.MinimizeWindow(Window.GetWindow(this));
        if (GetTemplateChild("PART_Close") is Button close) close.Click += (_, _) => SystemCommands.CloseWindow(Window.GetWindow(this));
        // «развернуть» нажимается через ChromeHelper (WM_NCLBUTTONUP), а Click — запасной путь, если хук не сработал
        if (GetTemplateChild("PART_Maximize") is Button max)
        {
            max.Click += (_, _) =>
            {
                var w = Window.GetWindow(this);
                if (w is not null) w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            };
        }
    }
}
