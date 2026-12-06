using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class SyntheticManagedCapture
{
    private static string HashFile(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static void WriteRepeated(Stream stream, long bytes, byte value)
    {
        byte[] block = Enumerable.Repeat(value, 8192).ToArray();
        while (bytes > 0)
        {
            int count = (int)Math.Min(bytes, block.Length);
            stream.Write(block, 0, count);
            bytes -= count;
        }
        stream.Flush();
    }

    private static void WriteRunReceipt(string output, int exitCode)
    {
        string assembly = Assembly.GetExecutingAssembly().Location;
        string appHost = Path.ChangeExtension(assembly, ".exe");
        string deps = Path.ChangeExtension(assembly, ".deps.json");
        string runtimeConfig = Path.ChangeExtension(assembly, ".runtimeconfig.json");
        string captureHash = File.Exists(output) ? HashFile(output) : "NOT_PUBLISHED";
        string partialPath = output + ".partial.json";
        string partialHash = File.Exists(partialPath) ? HashFile(partialPath) : "NOT_PUBLISHED";
        var receipt = new
        {
            capturePath = Path.GetFullPath(output),
            captureSha256 = captureHash,
            partialCaptureSha256 = partialHash,
            captureStatus = "CAPTURED_UNQUALIFIED",
            captureError = (string?)null,
            hostReturnCode = exitCode,
            cleanupOutcome = "PASS",
            cleanupErrors = Array.Empty<string>(),
            operatingSystem = RuntimeInformation.OSDescription,
            runtime = RuntimeInformation.FrameworkDescription,
            hostAssemblySha256 = HashFile(assembly),
            depsJsonSha256 = HashFile(deps),
            runtimeConfigSha256 = HashFile(runtimeConfig),
            appHostSha256 = HashFile(appHost),
            nativeDependencies = new
            {
                SYNTHETIC_TEST_DEPENDENCY = new
                {
                    loadedPath = Path.GetFullPath(appHost),
                    sha256 = HashFile(appHost)
                }
            }
        };
        File.WriteAllText(output + ".host-run.json", JsonSerializer.Serialize(receipt));
    }

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--synthetic-sleeper")
        {
            Thread.Sleep(TimeSpan.FromSeconds(30));
            return 0;
        }
        if (args.Length < 7 || args[0] != "--capture") return 91;

        string output = args[6];
        string mode = Environment.GetEnvironmentVariable("SYNTH_MODE") ?? "success";
        string argvPath = Environment.GetEnvironmentVariable("SYNTH_ARGV_OUT") ?? "";
        if (argvPath.Length > 0) File.WriteAllText(argvPath, JsonSerializer.Serialize(args));

        if (mode == "timeout")
        {
            string assembly = Assembly.GetExecutingAssembly().Location;
            string dotnet = Environment.ProcessPath ?? throw new InvalidOperationException("dotnet host path unavailable");
            var childInfo = new ProcessStartInfo(dotnet) { UseShellExecute = false, CreateNoWindow = true };
            childInfo.ArgumentList.Add(assembly);
            childInfo.ArgumentList.Add("--synthetic-sleeper");
            using Process child = Process.Start(childInfo) ?? throw new InvalidOperationException("child start failed");
            File.WriteAllText(Environment.GetEnvironmentVariable("SYNTH_CHILD_PID")!,
                child.Id.ToString() + "|" + Path.GetFullPath(dotnet) + "|" +
                child.StartTime.ToUniversalTime().Ticks.ToString());
            File.WriteAllText(output + ".partial.json", "{\"status\":\"SYNTHETIC_PARTIAL\"}\n");
            Thread.Sleep(TimeSpan.FromSeconds(30));
            return 0;
        }

        byte[] capture = Encoding.UTF8.GetBytes("{\"synthetic\":true}\n");
        File.WriteAllBytes(output, capture);
        File.WriteAllText(output + ".startup-readback.json",
            "{\"schema\":\"mdi-startup-readback-v1\",\"preStepEligibility\":\"ELIGIBLE\"," +
            "\"captureBindingStatus\":\"CAPTURE_SHA256_BOUND\"," +
            "\"captureStepDisposition\":\"CAPTURE_OUTPUT_BOUND_AFTER_STEP\"," +
            "\"readinessDisposition\":\"established-limited\"," +
            "\"captureSha256\":\"" + HashFile(output) + "\"}");
        if (mode == "partial") File.WriteAllText(output + ".partial.json", "{\"status\":\"SYNTHETIC_PARTIAL\"}\n");

        long stdoutBytes = long.TryParse(Environment.GetEnvironmentVariable("SYNTH_STDOUT_BYTES"), out long so) ? so : 0;
        long stderrBytes = long.TryParse(Environment.GetEnvironmentVariable("SYNTH_STDERR_BYTES"), out long se) ? se : 0;
        if (Environment.GetEnvironmentVariable("SYNTH_PARALLEL_STREAMS") == "1")
        {
            Task stdout = Task.Run(() => WriteRepeated(Console.OpenStandardOutput(), stdoutBytes, (byte)'O'));
            Task stderr = Task.Run(() => WriteRepeated(Console.OpenStandardError(), stderrBytes, (byte)'E'));
            Task.WaitAll(stdout, stderr);
        }
        else
        {
            WriteRepeated(Console.OpenStandardOutput(), stdoutBytes, (byte)'O');
            WriteRepeated(Console.OpenStandardError(), stderrBytes, (byte)'E');
        }

        int exitCode = mode == "nonzero" ? 17 : 0;
        WriteRunReceipt(output, exitCode);
        return exitCode;
    }
}
