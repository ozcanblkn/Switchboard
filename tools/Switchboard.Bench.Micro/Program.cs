using BenchmarkDotNet.Running;

// Pass BenchmarkDotNet's own options, e.g. --filter '*' to run everything or --filter '*Hl7*' for the HL7 codec only.
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
