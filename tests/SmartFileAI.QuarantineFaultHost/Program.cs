// Independent fault-injection host, used only by real-machine acceptance runs.
//
// It drives the production quarantine service against the database given on the command line and
// terminates its own process with TerminateProcess at the requested persistence boundary. The normal
// application is then started on the same database to prove that startup recovery finds the file.
// Nothing in the product references this host, and no production registration can select its hook.
//
// Usage: SmartFileAI.QuarantineFaultHost --db <database> --source <file> --point quarantine:after-move

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SmartFileAI.Core.Quarantine;
using SmartFileAI.Database;
using SmartFileAI.FileOperations.Quarantine;

namespace SmartFileAI.QuarantineFaultHost;

internal static class Program
{
    private const uint ExitCode = 81;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    private static async Task<int> Main(string[] args)
    {
        string? database = Argument(args, "--db");
        string? source = Argument(args, "--source");
        string? point = Argument(args, "--point");
        if (database is null || source is null || point is null)
        {
            Console.WriteLine("Usage: SmartFileAI.QuarantineFaultHost --db <database> --source <file> --point <boundary>");
            return 64;
        }

        await using (var context = new SmartFileAIDbContext(database))
            await context.InitializeDatabaseAsync();

        using var files = new FileRepository(database);
        using var quarantine = new QuarantineRepository(database);
        var service = new QuarantineService(
            quarantine,
            files,
            new VolumeQuarantineDirectoryProvider(),
            faultHook: reached =>
            {
                if (!string.Equals(reached, point, StringComparison.OrdinalIgnoreCase)) return;
                // The move is done and the status row is not committed: end the process here.
                Console.WriteLine($"HOST fault boundary reached: {reached}; terminating the process with exit code {ExitCode}");
                Console.Out.Flush();
                TerminateProcess(GetCurrentProcess(), ExitCode);
                Environment.Exit((int)ExitCode);
            });

        Console.WriteLine($"HOST pid={Environment.ProcessId} db={database} source={source} point={point}");
        Console.WriteLine($"HOST before: exists={File.Exists(source)} size={new FileInfo(source).Length} sha256={Hash(source)}");
        var outcome = await service.QuarantineAsync(source);
        Console.WriteLine($"HOST completed without reaching the fault boundary: status={outcome.Status} message={outcome.Message}");
        return 0;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static string? Argument(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
