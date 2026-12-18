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
            throw new InvalidDataException("WSL: неверный формат статусов.");
        return data;
    }
}

sealed class Bridge : IDisposable {
    readonly CancellationTokenSource stop = new CancellationTokenSource();
    readonly Task monitor;
    readonly string distro;
    volatile Report current = Report.Missing("Получаю статусы из WSL…");
    public Report Current {get {return current;}}
    static readonly string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TerminalDrawer");
    string lastIssue = "";

    public Bridge(string distro, bool check) {
        this.distro = distro;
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
            string path = Path.Combine(logDir, "reader.log");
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
                current = Report.Missing("Статусы WSL недоступны. Перезапускаю сборщик…");
                // Never log the raw subprocess output: it may contain session data.
                string detail = e is TimeoutException || e is EndOfStreamException ? e.Message : e.GetType().Name;
                LogChange("WSL: " + detail + "; retry in " + delay + "s");
                if (stop.Token.WaitHandle.WaitOne(delay*1000)) return;
                delay = Math.Min(delay*2,30);
            }
        }
    }
    void Read(bool check) {
        string distribution = distro == null ? "" : "--distribution " + distro + " ";
        var start = new ProcessStartInfo {
            FileName = Path.Combine(Environment.SystemDirectory, "wsl.exe"),
            Arguments = distribution + "--cd ~ --exec /usr/bin/python3 -B -u -",
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        using (var worker = Process.Start(start)) {
            try {
                var errors = worker.StandardError.ReadToEndAsync();
                using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("sessions.py"))
                using (var input = worker.StandardInput.BaseStream) {
                    if (!source.CopyToAsync(input).Wait(15000,stop.Token)) throw new TimeoutException("Не удалось передать программу в WSL за 15 с.");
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
