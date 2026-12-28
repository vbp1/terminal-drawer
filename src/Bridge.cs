using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// Publish status data and its availability together; never present an old snapshot as live.
sealed class Report {
    public Session[] Sessions {get;set;}
    public string[] Issues {get;set;}
    public string Offline {get;set;}
    public string Warning { get {
        if (Offline != null) return Offline;
        if (Issues.Length == 0) return "";
        return "Часть статусов недоступна: " + string.Join(", ", Issues.Select(i => i.Split(':')[0]).Distinct());
    }}
    public static Report Missing(string reason) {
        return new Report {Sessions=new Session[0], Issues=new string[0], Offline=reason};
    }
    public static Report Parse(string line) {
        var data = new JavaScriptSerializer().Deserialize<Report>(line);
        if (data == null || data.Offline != null || data.Issues == null || data.Issues.Any(string.IsNullOrEmpty)
            || data.Sessions == null || data.Sessions.Any(s => s == null || s.Titles == null || s.Id == null || s.State == null
                || (s.Agent != "Claude" && s.Agent != "FreeHand" && s.Agent != "Codex")))
            throw new InvalidDataException("Неверный формат статусов.");
        return data;
    }
}

sealed class Bridge : IDisposable {
    readonly Reader wsl, windows;
    public Bridge(string distro, bool check) {
        wsl = new Reader(distro, check, null);
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TerminalDrawer", "venv");
        if (Directory.Exists(root)) windows = new Reader(null, check, Path.Combine(root, "Scripts", "python.exe"));
    }
    public Report Current { get {
        var left = wsl.Current;
        if (windows == null) return left;
        var right = windows.Current;
        if (left.Offline != null && right.Offline != null) return Report.Missing(left.Offline + " " + right.Offline);
        return new Report {
            Sessions = left.Sessions.Concat(right.Sessions).ToArray(),
            Issues = Issues(left, "WSL").Concat(Issues(right, "Windows")).ToArray()
        };
    }}
    static string[] Issues(Report report, string source) {
        return report.Offline == null ? report.Issues.Select(i => source + " · " + i).ToArray() : new[]{source + ": " + report.Offline};
    }
    public void Dispose() {
        try { wsl.Dispose(); }
        finally { if (windows != null) windows.Dispose(); }
    }
}

sealed class Reader : IDisposable {
    readonly CancellationTokenSource stop = new CancellationTokenSource();
    readonly Task monitor;
    readonly string distro;
    readonly string python, host;
    volatile Report current;
    string[] existing;
    public Report Current {get {return current;}}
    static readonly string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TerminalDrawer");
    string lastIssue = "";

    public Reader(string distro, bool check, string python) {
        this.distro = distro;
        this.python = python;
        host = python == null ? "WSL" : "Windows";
        current = Report.Missing("Получаю статусы из " + host + "…");
        // --check is strict: a degraded startup must never count as a successful test.
        if (check) Read(true);
        else monitor = Task.Run((Action)Supervise);
    }
    void LogChange(string issue) {
        if (lastIssue == issue) return;
        lastIssue = issue;
        string line = DateTimeOffset.Now.ToString("O") + " " + (issue == "" ? "Recovered" : issue);
        try {
            Directory.CreateDirectory(logDir);
            string path = Path.Combine(logDir, python == null ? "reader.log" : "windows-reader.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1048576) {
                File.Delete(path+".old");
                File.Move(path,path+".old");
            }
            File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
        } catch (Exception e) {
            Console.Error.WriteLine("{0} (log: {1})", line, e.GetType().Name);
        }
    }
    void Supervise() {
        int delay = 1;
        while (!stop.IsCancellationRequested) {
            try { Read(false); }
            catch (Exception e) {
                if (stop.IsCancellationRequested) return;
                if (current.Offline == null) delay = 1;
                current = Report.Missing("Статусы " + host + " недоступны. Перезапускаю сборщик…");
                // Never log the raw subprocess output: it may contain session data.
                string detail = e is TimeoutException || e is EndOfStreamException ? e.Message : e.GetType().Name;
                LogChange(host + ": " + detail + "; retry in " + delay + "s");
                if (stop.Token.WaitHandle.WaitOne(delay*1000)) return;
                delay = Math.Min(delay*2,30);
            }
        }
    }
    void Read(bool check) {
        string resource = python == null ? "reader" : "sessions.py";
        using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
            ReadEmbedded(check, source);
    }
    void ReadEmbedded(bool check, Stream source) {
        string distribution = distro == null ? "" : "--distribution " + distro + " ";
        // Pass the embedded Linux executable through stdin. Keep only an open
        // descriptor after validating the transfer and before starting the reader.
        string launch = "--cd ~ --exec /bin/sh -ec \"umask 077; d=$(mktemp -d /tmp/terminal-drawer.XXXXXXXX); " +
            "trap 'rm -f $d/reader; rmdir $d' EXIT; cat >$d/reader; test $(wc -c <$d/reader) -eq " +
            source.Length + "; chmod 700 $d/reader; exec 3<$d/reader; rm $d/reader; rmdir $d; trap - EXIT; exec /proc/self/fd/3\"";
        var start = new ProcessStartInfo {
            FileName = python ?? Path.Combine(Environment.SystemDirectory, "wsl.exe"),
            Arguments = python == null ? distribution + launch : "-I -B -u -X utf8 -",
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        using (var worker = Process.Start(start)) {
            try {
                var errors = worker.StandardError.ReadToEndAsync();
                using (var input = worker.StandardInput.BaseStream) {
                    if (!source.CopyToAsync(input).Wait(15000,stop.Token)) throw new TimeoutException("Не удалось передать программу сборщику за 15 с.");
                }
                int timeout = 15000;
                while (!stop.IsCancellationRequested) {
                    var next = worker.StandardOutput.ReadLineAsync();
                    if (!next.Wait(timeout,stop.Token)) throw new TimeoutException("Нет статусов за " + timeout/1000 + " с.");
                    string line = next.GetAwaiter().GetResult();
                    if (line == null) {
                        if (check && errors.Wait(1000)) Console.Error.WriteLine(errors.Result);
                        string code = worker.WaitForExit(500) ? worker.ExitCode.ToString() : "unknown";
                        throw new EndOfStreamException("Сборщик остановлен. Exit: " + code);
                    }
                    var data = Report.Parse(line);
                    if (check && data.Issues.Length != 0) throw new InvalidDataException(string.Join("; ",data.Issues));
                    // The readers may start at different times. Don't announce old replies from the slower one.
                    if (existing == null) existing = data.Sessions.Where(s=>s.State=="done").Select(s=>s.Event).ToArray();
                    foreach (var s in data.Sessions) s.Preexisting = existing.Contains(s.Event);
                    current = data;
                    if (check) return;
                    LogChange(string.Join("; ",data.Issues));
                    timeout = 12000;
                }
            } finally {
                if (!worker.HasExited) worker.Kill();
                worker.WaitForExit();
            }
        }
    }
    public void Dispose() {
        stop.Cancel();
        if (monitor != null) monitor.GetAwaiter().GetResult();
        stop.Dispose();
    }
}
