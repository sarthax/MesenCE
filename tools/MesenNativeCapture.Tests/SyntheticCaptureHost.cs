using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

internal static class SyntheticCaptureHost
{
    private static string Quote(string value)
    {
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";
    }

    private static string Hash(byte[] bytes)
    {
        using (SHA256 sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }

    private static string HashFileOrUnavailable(string path)
    {
        return File.Exists(path) ? Hash(File.ReadAllBytes(path)) : "UNAVAILABLE";
    }

    private static void WriteRunReceipt(string output, string status, int returnCode, string cleanupOutcome, bool injectSentinel = false)
    {
        string captureHash = File.Exists(output) ? Hash(File.ReadAllBytes(output)) : "NOT_PUBLISHED";
        string partialPath = output + ".partial.json";
        string partialHash = File.Exists(partialPath) ? Hash(File.ReadAllBytes(partialPath)) : "NOT_PUBLISHED";
        if (injectSentinel) captureHash = "NOT_PUBLISHED";
        string appHost = Process.GetCurrentProcess().MainModule.FileName;
        string assembly = Path.ChangeExtension(appHost, ".dll");
        string deps = Path.ChangeExtension(assembly, ".deps.json");
        string runtimeConfig = Path.ChangeExtension(assembly, ".runtimeconfig.json");
        string assemblyHash = HashFileOrUnavailable(assembly);
        string errors = cleanupOutcome == "FAILED" ? "[\"synthetic cleanup failure\"]" : "[]";
        string receipt = "{\"capturePath\":" + Quote(Path.GetFullPath(output)) +
            ",\"captureSha256\":" + Quote(captureHash) +
            ",\"partialCaptureSha256\":" + Quote(partialHash) +
            ",\"captureStatus\":" + Quote(status) +
            ",\"captureError\":null" +
            ",\"hostReturnCode\":" + returnCode +
            ",\"cleanupOutcome\":" + Quote(cleanupOutcome) +
            ",\"cleanupErrors\":" + errors +
            ",\"operatingSystem\":" + Quote(Environment.OSVersion.ToString()) +
            ",\"runtime\":\".NETFramework,Version=v4.0\"" +
            ",\"hostAssemblySha256\":" + Quote(assemblyHash) +
            ",\"depsJsonSha256\":" + Quote(HashFileOrUnavailable(deps)) +
            ",\"runtimeConfigSha256\":" + Quote(HashFileOrUnavailable(runtimeConfig)) +
            ",\"appHostSha256\":" + Quote(HashFileOrUnavailable(appHost)) +
            ",\"nativeDependencies\":{\"SYNTHETIC.dll\":{\"loadedPath\":\"C:\\\\synthetic\\\\SYNTHETIC.dll\",\"sha256\":\"" +
            new string('c', 64) + "\"}}}";
        File.WriteAllText(output + ".host-run.json", receipt);
    }

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--synthetic-sleeper")
        {
            System.Threading.Thread.Sleep(30000);
            return 0;
        }
        if (args.Length < 7 || args[0] != "--capture") return 91;
        string output = args[6];
        string mode = Environment.GetEnvironmentVariable("SYNTH_MODE") ?? "success";
        string argsPath = Environment.GetEnvironmentVariable("SYNTH_ARGS_OUT");
        string countPath = Environment.GetEnvironmentVariable("SYNTH_LAUNCH_COUNT");

        if (!String.IsNullOrEmpty(countPath))
        {
            int count = File.Exists(countPath) ? Int32.Parse(File.ReadAllText(countPath)) : 0;
            File.WriteAllText(countPath, (count + 1).ToString());
        }
        if (!String.IsNullOrEmpty(argsPath))
        {
            StringBuilder json = new StringBuilder("[");
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) json.Append(",");
                json.Append(Quote(args[i]));
            }
            File.WriteAllText(argsPath, json.Append("]").ToString());
        }
        if (mode == "timeout")
        {
            Process child = Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--synthetic-sleeper")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            File.WriteAllText(Environment.GetEnvironmentVariable("SYNTH_CHILD_PID"),
                child.Id + "|" + child.MainModule.FileName + "|" + child.StartTime.ToUniversalTime().Ticks);
            System.Threading.Thread.Sleep(30000);
            return 0;
        }
        if (mode == "pipe-holder")
        {
            Process child = Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--synthetic-sleeper")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            File.WriteAllText(Environment.GetEnvironmentVariable("SYNTH_CHILD_PID"),
                child.Id + "|" + child.MainModule.FileName + "|" + child.StartTime.ToUniversalTime().Ticks);
        }
        if (mode == "mutate") File.WriteAllText(args[4], "modified synthetic input");
        if (mode == "watchdog-collision") File.WriteAllText(output + ".watchdog.json", "PRESERVE COMPETING RECEIPT");
        if (mode == "success" || mode == "missing" || mode == "malformed" || mode == "nonzero" ||
            mode == "badbinding" || mode == "cleanupfailed" || mode == "sentinelbinding" ||
            mode == "receiptsentinel" || mode == "pipe-holder")
        {
            byte[] capture = Encoding.UTF8.GetBytes("{\"synthetic\":true}\n");
            File.WriteAllBytes(output, capture);
            string digest = mode == "badbinding" ? new string('0', 64) :
                mode == "sentinelbinding" ? "NOT_PUBLISHED" : Hash(capture);
            File.WriteAllText(output + ".startup-readback.json",
                "{\"schema\":\"mdi-startup-readback-v1\",\"preStepEligibility\":\"ELIGIBLE\"," +
                "\"captureBindingStatus\":\"CAPTURE_SHA256_BOUND\"," +
                "\"captureStepDisposition\":\"CAPTURE_OUTPUT_BOUND_AFTER_STEP\"," +
                "\"readinessDisposition\":\"established-limited\",\"captureSha256\":" + Quote(digest) + "}");
        }
        if (mode == "startup")
        {
            File.WriteAllText(output + ".partial.json", "{\"status\":\"STARTUP_REFUSED\"}\n");
            File.WriteAllText(output + ".startup-readback.json", "{\"readinessDisposition\":\"ambiguous\"}");
        }
        if (mode == "boundary") File.WriteAllText(output + ".partial.json", "{\"status\":\"BOUNDARY_FAILURE\"}");
        if (mode == "positioning") File.WriteAllText(output + ".partial.json", "{\"status\":\"POSITIONING_FAILURE\",\"positioning\":{\"outcome\":\"POSITIONING_FAILURE\"}}");
        if (mode == "malformed") File.WriteAllText(output + ".host-run.json", "{");
        else if (mode == "structurally-invalid") File.WriteAllText(output + ".host-run.json", "{\"captureStatus\":\"CAPTURED_UNQUALIFIED\"}");
        else if (mode == "missingcapture") WriteRunReceipt(output, "CAPTURED_UNQUALIFIED", 0, "PASS");
        else if (mode != "missing" && mode != "timeout")
        {
            string status = mode == "startup" ? "STARTUP_REFUSED" :
                mode == "boundary" ? "BOUNDARY_FAILURE" : mode == "positioning" ? "POSITIONING_FAILURE" : "CAPTURED_UNQUALIFIED";
            WriteRunReceipt(output, status, mode == "nonzero" ? 17 : mode == "startup" || mode == "boundary" || mode == "positioning" ? 3 : 0,
                mode == "cleanupfailed" ? "FAILED" : "PASS", mode == "receiptsentinel");
        }
        return mode == "nonzero" ? 17 : mode == "startup" || mode == "boundary" || mode == "positioning" ? 3 : 0;
    }
}
