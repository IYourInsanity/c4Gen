using Tools.C4Gen.Config;

namespace Tools.C4Gen.Tests;

/// <summary>Карта «ключ c4gen.json → место в окне» (0.7.19): навигация Desktop, точки несохранённого (0.7.17), ошибки на поле (0.7.7).</summary>
public class ConfigPlacesTests
{
    [Fact]
    public void Settings_have_no_sections_edited_elsewhere()
    {
        Assert.Equal(new[] { "Общее", "Источники", "Системы", "Элементы", "Акторы", "Схемы" }, ConfigPlaces.SettingsSections().ToArray());
    }

    [Theory]
    [InlineData("quality", "quality")]
    [InlineData("quality.rules.ARCH001", "quality")]
    [InlineData("Quality.Ignore[0]", "quality")]
    [InlineData("rules.disabled[2]", "rules")]
    [InlineData("detectAnalyzers", "analyzers")]
    [InlineData("analyzers", "analyzers")]
    [InlineData("analyzers.dotnet.settings.openApi", "analyzers/dotnet")]
    [InlineData("analyzers.node", "analyzers/node")]
    [InlineData("analyzers.dotnet.settings.codeAnalyzers", "quality")]
    [InlineData("analyzers.dotnet.settings.codeAnalysisTimeout", "quality")]
    [InlineData("analyzers.dotnet.settings.codeAnalyzers[1]", "quality")]
    [InlineData("analyzers.node.settings.codeAnalyzers", "analyzers/node")]
    [InlineData("analyzers.dotnet.settings", "analyzers/dotnet")]
    [InlineData("elements[3].find[0].value", "settings/Элементы")]
    [InlineData("actors", "settings/Акторы")]
    [InlineData("views.custom[0].tags", "settings/Схемы")]
    [InlineData("sources[0].system", "settings/Источники")]
    [InlineData("systems", "settings/Системы")]
    [InlineData("name", "settings/Общее")]
    [InlineData("naming.stripPrefixes", "settings/Общее")]
    [InlineData("output", "settings/Общее")]
    public void Every_key_has_its_place(string path, string place)
    {
        Assert.Equal(place, ConfigPlaces.For(path)?.ToString());
    }

    [Theory]
    [InlineData("$schema")]
    [InlineData("resources")]
    [InlineData("")]
    public void Unknown_keys_and_schema_have_no_place(string path)
    {
        Assert.Null(ConfigPlaces.For(path));
    }

    [Fact]
    public void Every_editable_key_has_a_known_page()
    {
        var pages = new[] { ConfigPlace.Settings, ConfigPlace.Quality, ConfigPlace.Rules, ConfigPlace.Analyzers };
        foreach (var property in ConfigPlaces.Editable())
            Assert.Contains(ConfigPlaces.Of(property).Page, pages);
    }
}
