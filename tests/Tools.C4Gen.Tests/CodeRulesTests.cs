using Tools.C4Gen.Analysis;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Tests;

/// <summary>Правила кода .NET (NET001–NET009): по синтаксису, на маленьких файлах.</summary>
public class CodeRulesTests : IDisposable
{
    private readonly TempDir dir = new();

    public void Dispose() => dir.Dispose();

    private List<CodeIssue> Scan(params (string File, string Code)[] files)
    {
        var project = new ProjectInfo { Name = "Acme.Orders.Api", FullPath = Path.Combine(dir.Path, "Acme.Orders.Api.csproj") };
        foreach (var (file, code) in files) project.SourceFiles.Add(dir.Write(file, code));
        var options = new ScanOptions(
            new HashSet<string>(["Publish", "Send", "Produce"], StringComparer.Ordinal),
            new HashSet<string>(["Handle", "Consume"], StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal));
        new SourceScanner(options).Scan(project);
        return project.CodeIssues;
    }

    [Fact]
    public void Async_blocking_http_catch_and_clock()
    {
        var issues = Scan(("Services/Worker.cs", """
            public class Worker
            {
                public async void Start() { await Task.Delay(1); }
                public async void OnClick(object sender, EventArgs e) { await Task.Delay(1); }
                public int Count() => LoadAsync().Result;
                public void Run() { LoadAsync().Wait(); LoadAsync().GetAwaiter().GetResult(); }
                public void Call() { var client = new HttpClient(); try { } catch (Exception) { } }
                public DateTime When() => DateTime.UtcNow;
                public DateTime Again() => DateTime.Now;
                private Task<int> LoadAsync() => Task.FromResult(1);
            }
            """));

        Assert.Single(issues, i => i.Rule == "NET004");                                   // обработчик события UI — можно
        Assert.Equal(3, issues.Count(i => i.Rule == "NET005"));                           // .Result, .Wait(), GetResult()
        Assert.Single(issues, i => i.Rule == "NET007");
        Assert.Single(issues, i => i.Rule == "NET008");
        Assert.Single(issues, i => i.Rule == "NET009");                                   // одна на файл
        Assert.All(issues, i => Assert.DoesNotMatch(@"\|\d+$", i.Key));                   // ключ без номера строки
    }

    [Fact]
    public void Dual_write_save_in_loop_and_open_aggregate()
    {
        var issues = Scan(("Domain/Order.cs", """
            public class Order : AggregateRoot<Guid>
            {
                public string Status { get; set; }
                public decimal Total { get; private set; }
                public string Number { get; init; }
            }
            public class Handler
            {
                public async Task Handle(PlaceOrder cmd)
                {
                    db.Orders.Add(new Order());
                    await db.SaveChangesAsync();
                    await bus.PublishAsync(new OrderPlaced());
                }
                public async Task HandleSafe(PlaceOrder cmd)
                {
                    await outbox.PublishAsync(new OrderPlaced());
                    await outbox.SaveChangesAndFlushMessagesAsync();
                }
                public async Task Import(List<Order> orders)
                {
                    foreach (var order in orders) { db.Add(order); await db.SaveChangesAsync(); }
                    orders.ForEach(o => db.SaveChanges());
                }
            }
            """));

        var open = Assert.Single(issues, i => i.Rule == "NET003");
        Assert.Contains("Status", open.Message);
        Assert.DoesNotContain("Total", open.Message);
        Assert.Single(issues, i => i.Rule == "NET001" && i.Message.StartsWith("Handle:", StringComparison.Ordinal));
        Assert.Single(issues, i => i.Rule == "NET006");                                   // лямбда — не цикл
    }

    [Fact]
    public void Slices_must_not_use_each_other()
    {
        var issues = Scan(
            ("Features/Orders/PlaceOrder.cs", """
                public record PlaceOrder(Guid Id);
                public class Command { }
                public class PlaceOrderHandler { public void Handle(PlaceOrder c) { var price = new PriceCalculator(); } }
                """),
            ("Features/Pricing/PriceCalculator.cs", """
                public class PriceCalculator { }
                public class Command { }
                """),
            ("Shared/Money.cs", "public record Money(decimal Amount);"));

        var slice = Assert.Single(issues, i => i.Rule == "NET002");
        Assert.Contains("Orders", slice.Message);
        Assert.Contains("PriceCalculator", slice.Message);
        Assert.DoesNotContain("Command", slice.Message);                                  // общее имя в обоих срезах — не считается
    }
}
