using System.Text.Json.Nodes;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Tests;

/// <summary>Кэш фрагментов по отпечатку и доверие к анализаторам не из поставки.</summary>
public class AnalyzerHostingTests
{
    private static AnalyzerManifest WriteManifest(TempDir temp, string folder, string id = "fake", string exe = "fake-analyzer.dll")
    {
        temp.Write($"{folder}/{exe}", "бинарь");
        var path = temp.Write($"{folder}/{AnalyzerManifest.FileName}", $$"""
            { "id": "{{id}}", "name": "Fake", "version": "1.0.0", "protocol": "1", "command": ["{{exe}}", "--stdio"] }
            """);
        return ProtocolJson.ReadManifestFile(path);
    }

    [Fact]
    public void Cached_fragment_is_used_only_with_the_same_fingerprint()
    {
        using var temp = new TempDir();
        var manifest = WriteManifest(temp, "a");
        var path = Path.Combine(temp.Path, "fake.fragment.json");
        ProtocolJson.WriteFile(path, new Fragment { Analyzer = new AnalyzerRef { Id = "fake", Version = "1.0.0" }, Root = ".", Fingerprint = "sha256:1" });

        Assert.NotNull(Orchestrator.CachedFragment(path, "sha256:1", manifest));
        Assert.Null(Orchestrator.CachedFragment(path, "sha256:2", manifest));
        Assert.Null(Orchestrator.CachedFragment(path, null, manifest));
        Assert.Null(Orchestrator.CachedFragment(Path.Combine(temp.Path, "нет.json"), "sha256:1", manifest));
    }

    [Fact]
    public void Trust_is_bound_to_content_and_bundled_needs_none()
    {
        using var temp = new TempDir();
        var store = AnalyzerTrust.StorePath;
        var bundled = AnalyzerTrust.BundledRoot;
        try
        {
            AnalyzerTrust.StorePath = Path.Combine(temp.Path, "trusted.json");
            AnalyzerTrust.BundledRoot = Path.Combine(temp.Path, "bundled");

            Assert.True(AnalyzerTrust.IsTrusted(WriteManifest(temp, "bundled/x", "x")));

            var manifest = WriteManifest(temp, "user/fake");
            Assert.False(AnalyzerTrust.IsTrusted(manifest));
            AnalyzerTrust.Trust(manifest);
            Assert.True(AnalyzerTrust.IsTrusted(manifest));

            // подменили исполняемый файл — доверие не действует
            temp.Write("user/fake/fake-analyzer.dll", "другой бинарь");
            Assert.False(AnalyzerTrust.IsTrusted(manifest));

            AnalyzerTrust.Trust(manifest);
            Assert.True(AnalyzerTrust.Revoke("fake"));
            Assert.False(AnalyzerTrust.IsTrusted(manifest));
        }
        finally
        {
            AnalyzerTrust.StorePath = store;
            AnalyzerTrust.BundledRoot = bundled;
        }
    }

    [Fact]
    public void Untrusted_analyzer_is_skipped_with_a_warning()
    {
        using var copy = Fixture.Copy("Acme");
        var store = AnalyzerTrust.StorePath;
        try
        {
            AnalyzerTrust.StorePath = Path.Combine(copy.Path, "trusted.json");
            WriteManifest(copy, "tools/fake");
            var configPath = Path.Combine(copy.Path, "c4gen.json");
            var config = Fixture.Json(configPath)!.AsObject();
            config["analyzers"] = new JsonObject { ["fake"] = new JsonObject { ["manifest"] = "tools/fake/c4gen-analyzer.json" } };
            File.WriteAllText(configPath, config.ToJsonString());

            // анализатор не запускается (его бинарь — заглушка), генерация идёт дальше без него
            var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true });
            Assert.Contains(result.Diagnostics.Warnings, w => w.Contains("не запускался", StringComparison.Ordinal) && w.Contains("fake"));
            Assert.Contains(result.Model.AllElements(), e => e.Kind == "container");
        }
        finally
        {
            AnalyzerTrust.StorePath = store;
        }
    }
}
