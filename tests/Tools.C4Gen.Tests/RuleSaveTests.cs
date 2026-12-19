using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Tests;

public class RuleSaveTests
{
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Check_runs_after_successful_save_only_when_enabled(bool enabled, int expected)
    {
        using var dir = new TempDir();
        var file = dir.Write("test.lua", "-- старое");
        const string draft = "print('new')";
        var checks = 0;
        var task = RuleSave.Run(
            () => { File.WriteAllText(file, draft); return true; },
            enabled,
            () =>
            {
                Assert.Equal(draft, File.ReadAllText(file));
                checks++;
                return Task.CompletedTask;
            });
        Assert.NotNull(task);
        await task;
        Assert.Equal(draft, File.ReadAllText(file));
        Assert.Equal(expected, checks);
    }

    [Fact]
    public void Failed_save_never_starts_check()
    {
        Assert.Null(RuleSave.Run(() => false, true, () => throw new InvalidOperationException()));
    }
}
