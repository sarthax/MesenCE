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
            File.WriteAllText(Environment.GetEnvironmentVariable("SYNTH_CHILD_PID"), child.Id.ToString());
            System.Threading.Thread.Sleep(30000);
            return 0;
        }
        if (mode == "mutate") File.WriteAllText(args[4], "modified synthetic input");
        if (mode == "watchdog-collision") File.WriteAllText(output + ".watchdog.json", "PRESERVE COMPETING RECEIPT");
        if (mode == "success" || mode == "missing" || mode == "malformed" || mode == "nonzero" || mode == "badbinding")
        {
            byte[] capture = Encoding.UTF8.GetBytes("{\"synthetic\":true}\n");
            File.WriteAllBytes(output, capture);
            string digest = mode == "badbinding" ? new string('0', 64) : Hash(capture);
            File.WriteAllText(output + ".startup-readback.json", "{\"captureSha256\":" + Quote(digest) + "}");
        }
        if (mode == "startup")
        {
            File.WriteAllText(output + ".partial.json", "{\"status\":\"STARTUP_REFUSED\"}\n");
            File.WriteAllText(output + ".startup-readback.json", "{\"readinessDisposition\":\"ambiguous\"}");
        }
        if (mode == "boundary") File.WriteAllText(output + ".partial.json", "{\"status\":\"BOUNDARY_FAILURE\"}");
        if (mode == "malformed") File.WriteAllText(output + ".host-run.json", "{");
        else if (mode != "missing")
        {
            string status = mode == "startup" ? "STARTUP_REFUSED" :
                mode == "boundary" ? "BOUNDARY_FAILURE" : "CAPTURED_UNQUALIFIED";
            File.WriteAllText(output + ".host-run.json",
                "{\"captureStatus\":" + Quote(status) + ",\"cleanupOutcome\":\"PASS\"}");
        }
        return mode == "nonzero" ? 17 : mode == "startup" || mode == "boundary" ? 3 : 0;
    }
}
