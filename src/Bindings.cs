using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

// A tab RuntimeId is only meaningful within its owning process and window.
static class Bindings {
    static readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TerminalDrawer", "panes");
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    static string Owner(IntPtr host) {
        int pid;
        if (GetWindowThreadProcessId(host, out pid) == 0) throw new InvalidOperationException("Terminal closed");
        using (var process = Process.GetProcessById(pid))
            return pid + "-" + process.StartTime.ToFileTimeUtc() + "-" + host.ToInt64();
    }
    static string Key(string owner, Tab tab) { return owner + "-" + tab.Id; }

    public static void Load(IntPtr host, List<Tab> tabs) {
        if (!Directory.Exists(root)) return;
        var owner = Owner(host);
        var records = Directory.GetFiles(root, owner + "-*.pane").ToLookup(path => Path.GetFileNameWithoutExtension(path).Split('_')[0]);
        foreach (var tab in tabs) {
            var paths = records[Key(owner, tab)].ToList();
            // Two WSL panes can share one tab. No per-pane selection via the tab strip.
            if (paths.Count == 1)
                tab.Pane = Guid.Parse(Path.GetFileNameWithoutExtension(paths[0]).Split('_')[1]).ToString();
            tab.Split = paths.Count > 1;
        }
    }

    public static void Register(string nonce, string paneId) {
        string title = "TD-" + Guid.ParseExact(nonce, "D").ToString();
        string pane = Guid.ParseExact(paneId, "D").ToString();
        var clock = Stopwatch.StartNew();
        do {
            var matches = Tabs.ReadAll().Where(t => t.Raw == title).ToList();
            if (matches.Count == 1) {
                var tab = matches[0];
                var owner = Owner(tab.Host);
                Directory.CreateDirectory(root);
                string record = Path.Combine(root, Key(owner, tab) + "_" + pane + ".pane");
                using (File.Open(record, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)) {}
                // Expire records only when the owning Windows process has gone away.
                foreach (var file in Directory.GetFiles(root, "*.pane")) {
                    var parts = Path.GetFileName(file).Split('-');
                    int pid; long created;
                    if (parts.Length < 3 || !int.TryParse(parts[0], out pid) || !long.TryParse(parts[1], out created)) continue;
                    try {
                        using (var process = Process.GetProcessById(pid))
                            if (process.StartTime.ToFileTimeUtc() == created) continue;
                    } catch (ArgumentException) {} // PID no longer exists.
                    File.Delete(file);
                }
                return;
            }
            Thread.Sleep(40);
        } while (clock.ElapsedMilliseconds < 1400);
        throw new InvalidOperationException("Terminal Drawer: не удалось подтвердить метку вкладки.");
    }
}

static class Match {
    static readonly Regex suffix = new Regex(@"(?:^| \| )(?<id>[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-(?:[0-9a-f]{5}\.\.\.|[0-9a-f]{12}))\z", RegexOptions.CultureInvariant);
    static string ThreadKey(Tab tab) {
        var found = suffix.Match(tab.Raw);
        return found.Success ? found.Groups["id"].Value.TrimEnd('.') : null;
    }
    public static void Check() {
        var fh = new Session {Agent="FreeHand", Id="fh", Pane="p1", State="question", Titles=new[]{"𝓯 topic"}};
        var cc = new Session {Agent="Claude", Id="cc", Pane="p2", State="work", Titles=new[]{"topic"}};
        var a = new Tab {Raw="topic", Pane="p1"};
        var b = new Tab {Raw="topic", Pane="p2"};
        var tabs = new List<Tab>{a,b};
        var agents = new[]{cc,fh};
        var hits = Resolve(tabs,agents);
        if (hits.Count!=2 || hits[a]!=fh || hits[b]!=cc) throw new InvalidOperationException("Pane identity lost");
        a.Raw="renamed"; b.Raw="unrelated";
        new Attention(agents).Apply(tabs,agents,0,false);
        if (!a.Attention || a.Title!="renamed" || b.Agent!="Claude") throw new InvalidOperationException("Rename lost question");
        b.Pane="p1";
        if (Resolve(tabs,agents).Count!=0) throw new InvalidOperationException("Duplicate pane claimed");
        a.Split=true; b.Pane="p2";
        if (Resolve(tabs,agents).ContainsKey(a)) throw new InvalidOperationException("Split tab claimed");
        var native = new Session {Agent="Claude", Id="claude@windows/test", State="question", Titles=cc.Titles};
        var other = new Tab {Raw="topic"};
        if (Resolve(new List<Tab>{other},new[]{cc,native}).Count!=0 ||
            Resolve(new List<Tab>{other,new Tab {Raw="topic"}},new[]{native}).Count!=0)
            throw new InvalidOperationException("Ambiguous Windows Claude title claimed");
        const string id="018effff-0001-7123-8409-123456789012";
        var codex = new Session {Thread=id,Topic="project",Agent="Codex",State="question",Titles=new string[0]};
        var collision = new Session {Thread=id.Substring(0,29)+"1111111", Titles=new string[0]};
        var tab = new Tab {Raw="[ ! ] Action Required | project | "+id.Substring(0,29)+"..."};
        tabs = new List<Tab>{tab};
        if (Resolve(tabs,new[]{codex,collision}).Count!=0) throw new InvalidOperationException("Ambiguous short ID");
        new Attention(new[]{codex}).Apply(tabs,new[]{codex},0,false);
        if (!tab.Attention || tab.Title!="project") throw new InvalidOperationException("Unnamed Codex question lost");
        tab.Raw=id;
        if (Resolve(tabs,new[]{codex,collision})[tab]!=codex) throw new InvalidOperationException("Full ID mismatch");
        Console.WriteLine("OK: renamed tabs, identical topics, split panes, unnamed Codex, ID collisions");
    }
    public static Dictionary<Tab,Session> Resolve(List<Tab> tabs, Session[] sessions) {
        var result = new Dictionary<Tab,Session>();
        var legacy = new List<Tab>();
        var reserved = new HashSet<Session>();
        foreach (var tab in tabs) {
            if (tab.Split) continue;
            var key = ThreadKey(tab);
            var matches = sessions.Where(s => key != null ? s.Thread != null && s.Thread.StartsWith(key, StringComparison.Ordinal)
                : tab.Pane != null && tab.Pane == s.Pane).ToArray();
            if (key == null && matches.Length == 0) { legacy.Add(tab); continue; }
            foreach (var s in matches) reserved.Add(s);
            if (matches.Length == 1) result.Add(tab,matches[0]);
        }
        // Never break an ID collision using a topic or an enumeration order.
        foreach (var pair in result.GroupBy(p=>p.Value).Where(g=>g.Count()>1).ToArray())
            foreach (var item in pair) result.Remove(item.Key);
        foreach (var tab in legacy) {
            var matches = sessions.Where(s => s.Titles.Contains(tab.Raw)).ToArray();
            if (matches.Length != 1 || reserved.Contains(matches[0])) continue;
            if (tab.Pane != null && matches[0].Pane != null && tab.Pane != matches[0].Pane) continue;
            if (tabs.Count(b => matches[0].Titles.Contains(b.Raw)) == 1) result.Add(tab,matches[0]);
        }
        return result;
    }
}
