using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;

static class BenchmarkConfig
{
    public static IConfig Create() =>
        ManualConfig.Create(DefaultConfig.Instance).AddDiagnoser(MemoryDiagnoser.Default);
}
