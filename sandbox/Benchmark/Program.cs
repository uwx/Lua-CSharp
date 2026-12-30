using BenchmarkDotNet.Running;

var config = BenchmarkConfig.Create();
BenchmarkSwitcher.FromAssembly(typeof(InterpreterComparison).Assembly).Run(args, config);
