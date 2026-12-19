namespace Tools.C4Gen.Desktop.ViewModels;

internal static class RuleSave
{
    /// <summary>null — запись не удалась. Проверка запускается только после успешной записи.</summary>
    internal static Task? Run(Func<bool> write, bool testOnSave, Func<Task> check)
    {
        if (!write()) return null;
        return testOnSave ? check() : Task.CompletedTask;
    }
}
