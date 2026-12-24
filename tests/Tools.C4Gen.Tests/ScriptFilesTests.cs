using System.Text;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Tests;

/// <summary>Операции с файлами скриптов (v81): шаблон из двух файлов, отмена, конфликты.</summary>
public class ScriptFilesTests
{
    private const string Handler = "script { type = \"template\" }\ntemplate { text = file \"handler.cs.tpl\" }\n";

    private static string[] Tree(TempDir dir) => Directory.EnumerateFiles(dir.Path, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(dir.Path, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    private static string Full(TempDir dir, string path) => Path.GetFullPath(Path.Combine(dir.Path, path));

    [Fact]
    public void Move_takes_the_structure_and_can_be_undone()
    {
        using var dir = new TempDir();
        var handler = dir.Write("handler.lua", Handler);
        dir.Write("handler.cs.tpl", "class {{name}}");
        var grpc = dir.Write("grpc.lua", "show(1)");

        var move = ScriptFiles.Move(new[] { handler, grpc }, Full(dir, "messaging/new"));
        Assert.Equal(new[] { "grpc.lua", "handler.cs.tpl", "handler.lua" }, Tree(dir)); // подготовка ничего не пишет
        ScriptFiles.Apply(move);
        Assert.Equal(new[] { "messaging/new/grpc.lua", "messaging/new/handler.cs.tpl", "messaging/new/handler.lua" }, Tree(dir));
        Assert.Equal(new (string, string?)[] { (handler, Full(dir, "messaging/new/handler.lua")), (grpc, Full(dir, "messaging/new/grpc.lua")) }, move.Scripts);

        ScriptFiles.Apply(move.Inverse());
        Assert.Equal(new[] { "grpc.lua", "handler.cs.tpl", "handler.lua" }, Tree(dir));
        Assert.Equal(Handler, File.ReadAllText(handler));
        Assert.Empty(ScriptFiles.Move(new[] { grpc }, dir.Path).Changes); // уже в этой папке
    }

    [Fact]
    public void Rename_and_copy_update_the_reference_to_the_structure()
    {
        using var dir = new TempDir();
        var handler = dir.Write("handler.lua", Handler + "-- handler.cs.tpl\n");
        dir.Write("handler.cs.tpl", "class {{name}}");

        ScriptFiles.Apply(ScriptFiles.Duplicate(handler, "copy"));
        Assert.Equal(new[] { "copy.cs.tpl", "copy.lua", "handler.cs.tpl", "handler.lua" }, Tree(dir));
        Assert.Contains("file \"copy.cs.tpl\"", File.ReadAllText(Full(dir, "copy.lua")), StringComparison.Ordinal);

        ScriptFiles.Apply(ScriptFiles.Rename(handler, "event"));
        Assert.Equal(new[] { "copy.cs.tpl", "copy.lua", "event.cs.tpl", "event.lua" }, Tree(dir));
        // комментарий не ссылка
        Assert.Equal(Handler.Replace("handler", "event", StringComparison.Ordinal) + "-- handler.cs.tpl\n", File.ReadAllText(Full(dir, "event.lua")));
    }

    [Fact]
    public void Delete_removes_both_files_and_undo_restores_the_bytes()
    {
        using var dir = new TempDir();
        var handler = dir.Write("handler.lua", Handler);
        var structure = dir.Write("handler.cs.tpl", "");
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF, 0xD0, 0x0D, 0x0A, 0xFF };
        File.WriteAllBytes(structure, bytes);

        var delete = ScriptFiles.Delete(new[] { handler });
        ScriptFiles.Apply(delete);
        Assert.Empty(Tree(dir));
        ScriptFiles.Apply(delete.Inverse());
        Assert.Equal(bytes, File.ReadAllBytes(structure));
    }

    [Fact]
    public void Structure_belongs_to_the_closest_name_or_to_the_reference()
    {
        using var dir = new TempDir();
        var a = dir.Write("a.lua", "x()");
        var ab = dir.Write("a.b.lua", "x()");
        var other = dir.Write("other.lua", "template { text = file('common.ts.tpl') }");
        var ax = dir.Write("a.cs.tpl", "");
        var abx = dir.Write("a.b.cs.tpl", "");
        var common = dir.Write("common.ts.tpl", "");
        Assert.Equal(new[] { ax }, ScriptFiles.Structures(a));
        Assert.Equal(new[] { abx }, ScriptFiles.Structures(ab));
        Assert.Equal(new[] { common }, ScriptFiles.Structures(other));
    }

    [Fact]
    public void Shared_structure_stays_for_the_other_script()
    {
        using var dir = new TempDir();
        var one = dir.Write("one.lua", "template { text = file \"common.cs.tpl\" }");
        var two = dir.Write("two.lua", "template { text = file \"common.cs.tpl\" }");
        dir.Write("common.cs.tpl", "");

        ScriptFiles.Apply(ScriptFiles.Move(new[] { one }, Full(dir, "x")));
        Assert.Equal(new[] { "common.cs.tpl", "two.lua", "x/common.cs.tpl", "x/one.lua" }, Tree(dir));
        ScriptFiles.Apply(ScriptFiles.Delete(new[] { two }));
        Assert.Equal(new[] { "x/common.cs.tpl", "x/one.lua" }, Tree(dir));
    }

    [Fact]
    public void Two_scripts_with_a_shared_structure_move_together()
    {
        using var dir = new TempDir();
        var one = dir.Write("one.lua", "template { text = file \"common.cs.tpl\" }");
        var two = dir.Write("two.lua", "template { text = file \"common.cs.tpl\" }");
        dir.Write("common.cs.tpl", "");
        ScriptFiles.Apply(ScriptFiles.Move(new[] { one, two }, Full(dir, "x")));
        Assert.Equal(new[] { "x/common.cs.tpl", "x/one.lua", "x/two.lua" }, Tree(dir));
    }

    [Fact]
    public void Conflicts_write_nothing()
    {
        using var dir = new TempDir();
        var one = dir.Write("a/rule.lua", "1");
        var two = dir.Write("b/rule.lua", "2");
        Assert.Contains("одно имя", Assert.Throws<C4GenException>(() => ScriptFiles.Move(new[] { one, two }, dir.Path)).Message, StringComparison.Ordinal);
        Assert.Contains("уже существует", Assert.Throws<C4GenException>(() => ScriptFiles.Move(new[] { one }, Full(dir, "b"))).Message, StringComparison.Ordinal);

        var move = ScriptFiles.Move(new[] { one }, Full(dir, "c"));
        dir.Write("c/rule.lua", "чужой");
        Assert.Throws<C4GenException>(() => ScriptFiles.Apply(move));
        Assert.Equal("чужой", File.ReadAllText(Full(dir, "c/rule.lua")));
        Assert.True(File.Exists(one));

        // отмена не затирает правку, сделанную после операции
        var delete = ScriptFiles.Delete(new[] { two });
        ScriptFiles.Apply(delete);
        dir.Write("b/rule.lua", "новый");
        Assert.Throws<C4GenException>(() => ScriptFiles.Apply(delete.Inverse()));
        Assert.Equal("новый", File.ReadAllText(two));
    }

    [Fact]
    public void Group_switch_skips_broken_files_and_keeps_the_mark()
    {
        using var dir = new TempDir();
        var plain = dir.Write("a.lua", "x()\r\n");
        var broken = dir.Write("b.lua", "script { title = ");
        var marked = dir.Write("c.lua", "");
        File.WriteAllText(marked, "script { enabled = true }", new UTF8Encoding(true));
        var off = dir.Write("d.lua", "script { enabled = false }");

        var edit = ScriptFiles.Edit("выключение", new[] { plain, broken, marked, off }, code => ScriptHeaderWriter.SetEnabled(code, false));
        Assert.Equal(new[] { plain, marked }, edit.Scripts.Select(s => s.From).ToArray());
        ScriptFiles.Apply(edit);
        Assert.Equal("script { enabled = false }\r\nx()\r\n", File.ReadAllText(plain));
        Assert.Equal(0xEF, File.ReadAllBytes(marked)[0]);
        Assert.False(ScriptHeaderReader.Read("c", File.ReadAllText(marked)).Header.Enabled);
        ScriptFiles.Apply(edit.Inverse());
        Assert.Equal("x()\r\n", File.ReadAllText(plain));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("messaging/events", null)]
    [InlineData("a/..", "Недопустимое")]
    [InlineData("a/con", "зарезервировано")]
    [InlineData("lib/obj", "не просматривает")]
    public void Folder_name_is_checked(string folder, string? problem)
    {
        if (problem is null) Assert.Null(RuleNames.FolderProblem(folder));
        else Assert.Contains(problem, RuleNames.FolderProblem(folder), StringComparison.Ordinal);
        Assert.Equal("a/b", RuleNames.NormalizeFolder(" /a\\b/ "));
    }

    [Fact]
    public void Structure_for_the_editor_follows_the_draft()
    {
        using var dir = new TempDir();
        var handler = dir.Write("handler.lua", Handler);
        var own = dir.Write("handler.cs.tpl", "class {{name}}");
        dir.Write("handler.v2.lua", "-- другой скрипт");
        dir.Write("handler.v2.cs.tpl", "class");

        Assert.Equal(own, ScriptFiles.StructureOf(handler, Handler));
        // файла ещё нет: его создаст сохранение
        Assert.Equal(Full(dir, "new.ts.tpl"), ScriptFiles.StructureOf(handler, "template { text = file \"new.ts.tpl\" }"));
        // недописанная ссылка и её отсутствие — файл с именем скрипта, но не чужой
        Assert.Equal(own, ScriptFiles.StructureOf(handler, "template { text = file \"new"));
        Assert.Null(ScriptFiles.StructureOf(handler, "template { text = file \"a:b.tpl\" }"));
        Assert.Null(ScriptFiles.StructureOf(dir.Write("grpc.lua", "show(1)"), "show(1)"));
    }
}
