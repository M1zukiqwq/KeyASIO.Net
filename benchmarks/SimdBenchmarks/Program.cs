using BenchmarkDotNet.Running;

namespace SimdBenchmarks
{
    internal class Program
    {
        static void Main(string[] args)
        {
            if (args is ["--asio", ..] && System.OperatingSystem.IsWindows())
            {
                AsioLatencyProbe.Run(args);
                return;
            }
            var _ = BenchmarkRunner.Run(typeof(Program).Assembly);
        }
    }
}
