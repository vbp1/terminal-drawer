using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// The WSL reader has no independent lifetime. It writes one JSON snapshot per line.
sealed class Bridge : IDisposable {
    readonly Process worker = new Process();
    readonly Task<string> errors;
    readonly JavaScriptSerializer serializer = new JavaScriptSerializer();
    readonly Stopwatch heartbeat = new Stopwatch();
    Task<string> next;
    public Session[] Current { get; private set; }

    public Bridge(string distro) {
        string distribution = distro == null ? "" : "--distribution " + distro + " ";
        worker.StartInfo = new ProcessStartInfo {
            FileName = Path.Combine(Environment.SystemDirectory, "wsl.exe"),
            Arguments = distribution + "--cd ~ --exec /usr/bin/python3 -B -u -",
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        worker.Start();
        try {
            errors = worker.StandardError.ReadToEndAsync();
            using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("sessions.py"))
            using (var input = worker.StandardInput.BaseStream) source.CopyTo(input);
            next = worker.StandardOutput.ReadLineAsync();
            if (!next.Wait(15000)) throw new TimeoutException("WSL: нет начальных данных за 15 с.");
            Poll();
        } catch { Dispose(); throw; }
    }
    public void Poll() {
        if (next.IsCompleted) {
            string line = next.GetAwaiter().GetResult();
            if (line == null) throw new IOException("WSL: сборщик остановлен. " + errors.GetAwaiter().GetResult());
            Current = serializer.Deserialize<Session[]>(line);
            if (Current == null) throw new InvalidDataException("WSL: нет списка сессий.");
            heartbeat.Restart();
            next = worker.StandardOutput.ReadLineAsync();
        } else if (heartbeat.ElapsedMilliseconds > 12000) {
            throw new TimeoutException("WSL: более 12 с без обновления статусов.");
        }
    }
    public void Dispose() {
        using (worker) {
            if (!worker.HasExited) worker.Kill();
            worker.WaitForExit();
        }
    }
}
