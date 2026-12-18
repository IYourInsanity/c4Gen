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
                        gallery.VerifyLayout();
                        Console.WriteLine("Acme: 24 PNG");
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
        await vm.GenerateCommand.ExecuteAsync(null);
        if (!vm.HasResult || vm.Tiles.Count != 6) throw new InvalidOperationException(vm.Status);
        vm.Nav.OpenModel(ModelView.Summary);
        await gallery.Capture(window, "summary", summary: true);
        vm.Nav.Open(NavPage.Settings);
        foreach (var (title, name) in new[] { ("Источники", "sources"), ("Системы", "systems"), ("Акторы", "actors") })
        {
            var section = vm.Editor.Sections.Single(s => s.Title == title);
            vm.Editor.SelectedSection = section;
            var list = section.Nodes.OfType<ObjectListNode>().Single();
            list.SelectedItem = list.Items.First();
            await gallery.Capture(window, name);
            try
            {
                if (list is SourceListNode sources)
                {
                    if (sources.HasPresets) throw new InvalidOperationException("Заготовки источников включены");
                    sources.SelectedTab = 1;
                    await gallery.Capture(window, "sources-result");
                }
                list.AddCommand.Execute(null);
                if (list is SourceListNode { SelectedTab: not 0 })
                    throw new InvalidOperationException("После добавления не открылись параметры источника");
                if (list.SelectedItem != list.Items.Last()) throw new InvalidOperationException(title);
                // Не зависеть от таймера проверки полей при смене размера окна.
                vm.Editor.Refresh();
                await gallery.Capture(window, name + "-new");
            }
            finally
            {
                // Не сохранять черновики и не оставлять запрос подтверждения при закрытии окна.
                vm.Editor.Load(Path.Combine(root, "c4gen.json"), () => root);
            }
        }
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
