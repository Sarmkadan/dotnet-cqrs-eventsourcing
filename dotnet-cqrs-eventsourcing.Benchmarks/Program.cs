using BenchmarkDotNet.Running;

namespace dotnet_cqrs_eventsourcing.Benchmarks;

public static class Program
{
    public static void Main(string[] args)
    {
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}