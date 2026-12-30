using BenchmarkDotNet.Running;
using Meridian.Benchmarks;

if (args.Contains("--fill-attribution"))
    return StrategyFillAttributionWorkload.Run(args);

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
return 0;
