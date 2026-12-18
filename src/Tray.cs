using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

sealed class Alerts {
    HashSet<string> previous;
    public int Working {get; private set;}
    public int IconIndex {get {return Badge != 0 ? Badge : Working > 0 ? 3 : 0;}}
    public int Urgent {get; private set;}
    public int Replies {get; private set;}
    public int Badge {get {return Urgent > 0 ? 2 : Replies > 0 ? 1 : 0;}}
    public IntPtr Target {get; private set;}
    public Tab DirectTab {get; private set;}
    public bool Update(IEnumerable<Tab> tabs, bool complete = true) {
        Working = tabs.Count(t => t.Group == 2);
        var pending = tabs.Where(t => t.Attention).OrderBy(t => t.State == "done").ToList();
        DirectTab = pending.Count == 1 ? pending[0] : null;
        var urgent = new HashSet<string>(pending.Where(t => t.State != "done").Select(t => t.Event + "/" + t.State));
        Urgent = urgent.Count;
        Replies = pending.Count(t => t.State == "done");
        Target = pending.Count == 0 ? IntPtr.Zero : pending[0].Host;
        // The initial scan establishes the baseline; only new events should chime.
        bool signal = previous != null && !urgent.IsSubsetOf(previous);
        // Missing data is not proof that an alert has been resolved.
        if (complete) previous = urgent;
        else if (previous != null) previous.UnionWith(urgent);
        return signal;
    }
    public static void Check() {
        var a = new Alerts();
        var reply = new Tab {Event="r", State="done", Pending=true};
        var question = new Tab {Event="q", State="question"};
        var approval = new Tab {Event="a", State="approval"};
        var error = new Tab {Event="e", State="error", Pending=true};
        if (a.Update(new[]{question}) || a.Badge != 2 || a.Update(new[]{reply}) || a.Badge != 1
            || !a.Update(new[]{reply,question}) || a.Badge != 2 || a.Replies != 1
            || a.Update(new[]{question,reply}) || !a.Update(new[]{approval,question,reply})
            || !a.Update(new[]{approval,error}) || a.Urgent != 2 || a.Update(new[]{error})
            || a.Update(new Tab[0]) || a.Badge != 0 || !a.Update(new[]{question}))
            throw new InvalidOperationException("Tray priority or chime transition failed");
        if (a.Update(new Tab[0],false) || a.DirectTab != null || a.Badge != 0 || a.Update(new[]{question}))
            throw new InvalidOperationException("Reader outage retained a stale alert or repeated its sound");
        var work = new Tab {State="work"};
        var other = new Tab {State="work", Host=new IntPtr(2)};
        foreach (var set in new[] {new Tab[0], new[]{reply}, new[]{question,reply}}) {
            a.Update(set);
            int badge = a.Badge;
            int active = badge == 0 ? 3 : badge;
            if (a.Working != 0 || a.IconIndex != badge ||
                a.Update(set.Concat(new[]{work,other})) || a.Working != 2 || a.IconIndex != active ||
                a.Update(set.Concat(new[]{other})) || a.Working != 1 || a.IconIndex != active ||
                a.Update(set) || a.IconIndex != badge)
                throw new InvalidOperationException("Incorrect dot priority, work count or sound");
        }
        question.Host = error.Host = new IntPtr(1);
        approval.Host = reply.Host = new IntPtr(2);
        foreach (var single in new[]{reply,question,approval,error}) {
            a.Update(new[]{work,other,single});
            if (a.DirectTab != single || a.Target != single.Host)
                throw new InvalidOperationException("Single attention card did not target its tab");
        }
        var secondReply = new Tab {Event="r2", State="done", Pending=true, Host=question.Host};
        foreach (var set in new[]{new Tab[0], new[]{other,work}, new[]{reply,secondReply},
                                  new[]{reply,question}, new[]{reply,approval}, new[]{question,approval}}) {
            a.Update(set);
            if (a.DirectTab != null) throw new InvalidOperationException("Expected the drawer");
        }
        error.Pending = false;
        a.Update(new[]{reply,error});
        if (a.DirectTab != reply) throw new InvalidOperationException("Acknowledged error blocked unread reply");
        reply.Pending = false;
        a.Update(new[]{reply,error});
        if (a.DirectTab != null) throw new InvalidOperationException("Read reply targeted");
        Console.WriteLine("OK: direct tray click only for one attention card, including an unread reply");
        using (var tray = new TrayIcons()) {
            if (tray.Images.Any(i => i.Width < 16)) throw new InvalidOperationException("Missing tray icon");
        }
        Console.WriteLine("OK: four tray states, work counts, priority, no duplicate chimes");
    }
}

sealed class TrayIcons : IDisposable {
    public readonly Icon[] Images = new Icon[4];
    public TrayIcons() {
        int size = SystemInformation.SmallIconSize.Width;
        for (int i=0; i<Images.Length; i++) {
            string name = "tray" + i + ".ico";
            using (var file = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                Images[i] = new Icon(file, size, size);
        }
    }
    public void Dispose() { foreach (var image in Images) image.Dispose(); }
}

sealed class Tray : IDisposable {
    readonly TrayIcons icons = new TrayIcons();
    readonly NotifyIcon icon = new NotifyIcon();
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly ToolStripMenuItem sound = new ToolStripMenuItem("Звук при запросе действия") {Checked=true, CheckOnClick=true};
    readonly Alerts alerts = new Alerts();
    [DllImport("winmm.dll", CharSet=CharSet.Unicode)]
    static extern bool PlaySound(string name, IntPtr module, uint flags);

    public IntPtr Target {get {return alerts.Target;}}
    public Tab DirectTab {get {return alerts.DirectTab;}}
    public Tray(Action<bool> open, Action quit) {
        menu.Items.Add("Открыть панель", null, (s,e) => open(false));
        menu.Items.Add(sound);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выйти из панели", null, (s,e) => quit());
        icon.ContextMenuStrip = menu;
        icon.MouseClick += (s,e) => { if (e.Button == MouseButtons.Left) open(true); };
        icon.Text = "Вкладки Terminal";
        icon.Icon = icons.Images[0];
        icon.Visible = true;
    }
    public void Update(IEnumerable<Tab> tabs, Report report) {
        bool signal = alerts.Update(tabs, report.Offline == null && report.Issues.Length == 0);
        var image = icons.Images[alerts.IconIndex];
        if (icon.Icon != image) icon.Icon = image;
        string text = String.Format("В работе: {0} · Нужны вы: {1} · Ответы: {2}", alerts.Working, alerts.Urgent, alerts.Replies);
        if (report.Offline != null) text = report.Offline;
        else if (report.Issues.Length > 0) text = "Неполные данные · " + text;
        if (text.Length > 63) text = text.Substring(0,62) + "…";
        if (icon.Text != text) icon.Text = text;
        // SND_SYSTEM | SND_ALIAS | SND_NODEFAULT | SND_ASYNC. Respect the Windows sound scheme.
        if (signal && sound.Checked && !PlaySound("Notification.Default", IntPtr.Zero, 0x210003))
            Console.Error.WriteLine("Windows не воспроизвела сигнал Notification.Default.");
    }
    public void Error(string message) {
        icon.Text = "Вкладки Terminal · Не удалось обновить статусы";
        icon.ShowBalloonTip(4000, "Вкладки Terminal", message, ToolTipIcon.Error);
    }
    public void Dispose() {
        icon.Visible = false;
        icon.Dispose(); menu.Dispose(); icons.Dispose();
    }
}
