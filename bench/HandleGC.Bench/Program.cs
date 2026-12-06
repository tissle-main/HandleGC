using BenchmarkDotNet.Running;

//Benchmarks of the handle access on the real runtime (stage 8).
//Usage: dotnet run -c Release --project bench/HandleGC.Bench -- --filter *
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
