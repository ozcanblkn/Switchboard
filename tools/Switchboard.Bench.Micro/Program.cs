using BenchmarkDotNet.Running;

// Pass BenchmarkDotNet's own options, e.g. --filter '*' --inProcess. Without --inProcess, BenchmarkDotNet builds a
// separate project per job, which failed to copy its app host on the Windows machine in docs/benchmarks.md.
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
