using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Reflection;

sealed class Session {
    public string Id {get;set;}
    public string Agent {get;set;}
    public string State {get;set;}
    public string Turn {get;set;}
    public string[] Titles {get;set;}
    public string Pane {get;set;}
    public string Thread {get;set;}
    public string Topic {get;set;}
    public string Project {get;set;}
    internal bool Preexisting;
    public string Event {get {return Id + ":" + State + ":" + Turn;}}

}

sealed class Tab {
    public IntPtr Host;
    public string Id, Raw, Event, Topic, Pane;
    public bool Split;
    public string[] Aliases;
    public bool Selected, Progress, Pending;
    public string State = "idle", Agent;
    public string Section {get;set;}
    public string Project {get;set;}
    public Visibility ShowProject {get {return string.IsNullOrEmpty(Project) ? Visibility.Collapsed : Visibility.Visible;}}
    public int Group { get { return State == "question" || State == "approval" ? 0 : Pending ? 1 : State == "work" ? 2 : 3; } }
    public bool Attention {get {return Group < 2;}}
    public string Title { get {return Topic ?? Raw;} }
    public string Status {get {
        switch (State) {
            case "starting": return "Регистрация…";
            case "unavailable": return "Статус недоступен";
            case "question": return "Ждёт ответа";
            case "approval": return "Нужно разрешение";
            case "error": return "Ошибка";
            case "limit": return "Лимит исчерпан";
            case "work": return "В работе";
            case "done": return Pending ? "Новый ответ" : "Завершено";
            case "stopped": return "Прервано";
            default: return Agent == null ? "" : "Не занят";
        }
    }}
    public string Current {get {return Selected ? "Текущая" : "";}}
    public string Harness {get {return Agent == "Claude" ? "Claude Code" : Agent;}}
    public Visibility ShowAgent {get {return Agent != null ? Visibility.Visible : Visibility.Collapsed;}}
    public Visibility ShowStatus {get {return Agent != null || Progress ? Visibility.Visible : Visibility.Collapsed;}}
    public Visibility ShowAck {get {return State == "error" && Pending ? Visibility.Visible : Visibility.Collapsed;}}
    public Visibility ShowSection {get {return Section != null ? Visibility.Visible : Visibility.Collapsed;}}
    static readonly Dictionary<string, ImageSource> icons = new Dictionary<string, ImageSource>();
    public ImageSource Icon {get {
        if (Agent == null) return null;
        if (!icons.ContainsKey(Agent)) {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Agent + ".png")) {
                var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                image.Freeze(); icons[Agent] = image;
            }
        }
        return icons[Agent];
    }}
    public string Dot {get {return Group == 0 ? "#FFD078" : (State == "error" || (State == "limit" && Pending)) ? "#FF9491" : Pending ? "#81DFAD" : State == "work" ? "#7BC6FF" : "#A9B2C8";}}
    public string Fill {get {return Selected ? "#21324D" : "#20232D";}}
    public string Outline {get {return Selected ? "#739FED" : "#303646";}}
    public bool Same(Tab other) {
        return Id == other.Id && Raw == other.Raw && Title == other.Title && Selected == other.Selected && Progress == other.Progress
            && Agent == other.Agent && Project == other.Project && Event == other.Event && Pending == other.Pending && State == other.State;
    }
}

sealed class Attention {
    readonly HashSet<string> seen = new HashSet<string>();
    string viewing;
    long since;
    public Attention(Session[] initial) {
        // Existing answers predate this run; unresolved questions and errors still count.
        foreach (var s in initial.Where(s => s.State == "done")) seen.Add(s.Event);
    }
    public void ResetView() {viewing = null;}
    public void Acknowledge(Tab t) {
        if (t.State != "error") return;
        seen.Add(t.Event); t.Pending = false;
    }
    public void Apply(List<Tab> tabs, Session[] sessions, long now, bool focused, IntPtr foreground = default(IntPtr)) {
        string current = null;
        var resolved = Match.Resolve(tabs, sessions);
        foreach (var t in tabs) {
            Session session;
            if (!resolved.TryGetValue(t, out session)) {
                t.State = t.Progress ? "work" : "idle";
                continue;
            }
            t.Agent = session.Agent;
            t.Project = session.Project;
            if (session.Preexisting) seen.Add(session.Event);
            t.Aliases = session.Titles.Contains(t.Raw) ? session.Titles : new[]{t.Raw};
            t.Topic = session.Topic ?? (!session.Titles.Contains(t.Raw) ? t.Raw :
                t.Agent == "FreeHand" ? session.Titles[0].Substring("𝓯 ".Length) : session.Titles[0]);
            if (t.Agent == "Codex" && t.Project != null && t.Topic.EndsWith(" | " + t.Project, StringComparison.Ordinal))
                t.Topic = t.Topic.Substring(0, t.Topic.Length - t.Project.Length - 3);
            t.State = t.Agent == "FreeHand" && t.Raw.StartsWith("𝓯 ? ", StringComparison.Ordinal) ? "question" : session.State;
            t.Event = session.Event;
            bool clearOnView = t.State == "done" || t.State == "limit";
            if (clearOnView && t.Selected && focused && t.Host == foreground && !seen.Contains(t.Event)) {
                current = t.Id + "/" + t.Event;
                if (current != viewing) since = now;
                else if (now-since >= 2000) seen.Add(t.Event);
            }
            t.Pending = (clearOnView || t.State == "error") && !seen.Contains(t.Event);
        }
        viewing = current;
    }
}
