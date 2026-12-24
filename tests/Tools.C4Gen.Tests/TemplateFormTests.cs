using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Tests;

/// <summary>Форма «Файл из шаблона» (v84): что и когда уходит в worker.</summary>
public class TemplateFormTests
{
    private readonly List<(string Mode, string? Name, IReadOnlyDictionary<string, string>? Values)> calls = [];
    private Func<string, TemplateReply> answer = _ => new TemplateReply { Path = "src/A.cs", Text = "class A;\n" };
    private readonly List<TemplateDto> templates =
    [
        new() { Name = "handler", Parameters = [new() { Name = "project" }, new() { Name = "event" }, new() { Name = "body", Default = "// TODO" }] },
        new() { Name = "endpoint", Title = "Точка входа", Parameters = [new() { Name = "project" }, new() { Name = "route" }] },
        new() { Name = "broken", Problems = ["broken.lua:3: нет файла"] },
    ];

    private TemplateForm Form() => new((mode, name, values, _) =>
    {
        calls.Add((mode, name, values));
        return Task.FromResult(mode == "list" ? new TemplateReply { Templates = templates } : answer(mode));
    }, delay: 0);

    private static async Task Fill(TemplateForm form, params string[] values)
    {
        foreach (var (field, value) in form.Required.Zip(values)) field.Value = value;
        await form.Planning;
    }

    [Fact]
    public async Task Plan_waits_for_required_values_and_write_repeats_them()
    {
        using var form = Form();
        await form.LoadAsync(null);
        Assert.Equal("handler", form.Selected!.Name);
        Assert.Equal(("warn", "Заполните: project, event."), (form.Tone, form.Message));
        Assert.Equal("// TODO", Assert.Single(form.Optional).Value);
        Assert.False(await form.CreateAsync());
        Assert.Equal("list", Assert.Single(calls).Mode); // без обязательных значений worker не вызывается

        await Fill(form, "Api", "Paid");
        Assert.True(form.CanCreate);
        Assert.Equal(("src/A.cs", "class A;\n"), (form.FilePath, form.Text));

        answer = _ => new TemplateReply { Path = "src/A.cs", Text = "class A;\n", Written = true };
        Assert.True(await form.CreateAsync());
        Assert.Equal("write", calls[^1].Mode);
        Assert.Equal(new Dictionary<string, string> { ["project"] = "Api", ["event"] = "Paid", ["body"] = "// TODO" }, calls[^1].Values);
    }

    [Fact]
    public async Task Problems_block_the_button_and_name_the_field()
    {
        using var form = Form();
        await form.LoadAsync("HANDLER", exact: true);
        answer = _ => new TemplateReply { Problems = ["Найдено несколько папок «Api». Укажите относительный путь в --project."] };
        await Fill(form, "Api", "Paid");
        Assert.False(form.CanCreate);
        Assert.Equal("Найдено несколько папок «Api». Укажите относительный путь в «project».", form.Message);

        answer = _ => throw new InvalidOperationException("worker завершился");
        await Fill(form, "Api2");
        Assert.Equal(("error", "worker завершился"), (form.Tone, form.Message));

        form.Selected = templates[2];
        Assert.Equal(("error", "broken.lua:3: нет файла", ""), (form.Tone, form.Message, form.Text));
    }

    [Fact]
    public async Task File_taken_between_plan_and_write_is_not_created()
    {
        using var form = Form();
        await form.LoadAsync(null);
        await Fill(form, "Api", "Paid");
        answer = _ => new TemplateReply { Path = "src/A.cs", Problems = ["Путь уже существует: src/A.cs"] };
        Assert.False(await form.CreateAsync());
        Assert.False(form.CanCreate);
        Assert.Equal("Путь уже существует: src/A.cs", form.Message);
    }

    [Fact]
    public async Task Entered_values_survive_a_change_of_template()
    {
        using var form = Form();
        await form.LoadAsync("endpoint");
        await Fill(form, "Api", "/pay");
        form.Selected = templates[0];
        Assert.Equal(new[] { "Api", "" }, form.Required.Select(f => f.Value).ToArray());
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Line_endings_follow_the_template(string ending)
    {
        using var form = Form();
        await form.LoadAsync(null);
        answer = _ => new TemplateReply { Path = "src/A.cs", Text = $"class A{ending}" };
        form.Optional[0].Value = "one\r\ntwo";
        await Fill(form, "Api", "Paid");
        Assert.Equal($"one{ending}two", calls[^1].Values!["body"]);
    }

    [Fact]
    public async Task Missing_templates_are_explained()
    {
        using var form = Form();
        await form.LoadAsync("off", exact: true);
        Assert.Null(form.Selected);
        Assert.StartsWith("По шаблону off файл не создать", form.Message, StringComparison.Ordinal);

        templates.Clear();
        using var empty = Form();
        await empty.LoadAsync(null);
        Assert.StartsWith("Нет включённых шаблонов", empty.Message, StringComparison.Ordinal);
    }
}
