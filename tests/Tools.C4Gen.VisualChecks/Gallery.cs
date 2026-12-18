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

    public void VerifyLayout()
    {
        if (layoutErrors > 0) throw new InvalidOperationException($"Ошибки компоновки: {layoutErrors}. См. index.html");
    }

    private void LayoutError(string message)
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
            if (summary)
            {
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
            $"<h1>Acme · {pages.Count} из 21 снимков</h1>" +
            string.Join(" · ", pages.Select(id => $"<a href='#{id}'>{id}</a>")) +
            "<ul>" + string.Concat(warnings.Select(w => $"<li>{WebUtility.HtmlEncode(w)}</li>")) + "</ul>" +
            string.Concat(pages.Select(id => $"<h2 id='{id}'>{id}</h2><a href='{id}.png'><img loading='lazy' src='{id}.png' alt='{id}'></a>"));
        File.WriteAllText(Path.Combine(output, "index.html"), html);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
