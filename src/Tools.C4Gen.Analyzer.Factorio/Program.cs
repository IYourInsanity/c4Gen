try
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
}
catch (IOException)
{
    // без консоли (запуск оркестратором) — протокол сам пишет UTF-8
}

return await Tools.C4Gen.Protocol.AnalyzerHost.RunAsync(new Tools.C4Gen.Analyzer.Factorio.FactorioAnalyzer(), args);
