using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;

static class Native {
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32")] public static extern bool GetCursorPos(out Point pt);
    [DllImport("user32")] public static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32")] public static extern bool ClientToScreen(IntPtr hwnd, ref Point pt);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder buf, int count);
    [DllImport("user32")] public static extern short GetAsyncKeyState(int key);
    [StructLayout(LayoutKind.Sequential)] struct LastInput {public uint Size, Time;}
    [DllImport("user32")] static extern bool GetLastInputInfo(ref LastInput info);
    public static bool RecentlyActive() {
        var info = new LastInput { Size = (uint)Marshal.SizeOf(typeof(LastInput)) };
        return GetLastInputInfo(ref info) && unchecked((uint)Environment.TickCount-info.Time) < 30000;
    }
    delegate bool WindowCallback(IntPtr hwnd, IntPtr unused);
    [DllImport("user32", SetLastError=true)] static extern bool EnumWindows(WindowCallback callback, IntPtr unused);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32")] public static extern bool ShowWindow(IntPtr hwnd, int command);
    public static List<IntPtr> Terminals() {
        var windows = new List<IntPtr>();
        if (!EnumWindows((hwnd, unused) => {
            if (IsWindowVisible(hwnd) && IsTerminal(hwnd)) windows.Add(hwnd);
            return true;
        }, IntPtr.Zero)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return windows;
    }
    public static bool IsTerminal(IntPtr hwnd) {
        var buf = new StringBuilder(128);
        return GetClassName(hwnd, buf, buf.Capacity) > 0 && buf.ToString() == "CASCADIA_HOSTING_WINDOW_CLASS";
    }
}

static class Tabs {
    static readonly PropertyCondition Item = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);
    static readonly PropertyCondition Progress = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ProgressBar);
    static string Id(AutomationElement el) { return String.Join(".", el.GetRuntimeId()); }
    static SelectionItemPattern Selection(AutomationElement el) {
        return (SelectionItemPattern)el.GetCurrentPattern(SelectionItemPattern.Pattern);
    }
    static readonly PropertyCondition InputSite = new PropertyCondition(
        AutomationElement.ClassNameProperty, "Windows.UI.Input.InputSite.WindowClass");
    static List<AutomationElement> Elements(IntPtr hwnd) {
        if (!Native.IsTerminal(hwnd)) throw new InvalidOperationException("Окно Terminal недоступно.");
        // A XAML popup hides the tab strip from a search rooted at the top-level window.
        var input = AutomationElement.FromHandle(hwnd).FindFirst(TreeScope.Children, InputSite);
        var site = input == null ? IntPtr.Zero : new IntPtr(input.Current.NativeWindowHandle);
        if (site == IntPtr.Zero) throw new InvalidOperationException("Не найдена область ввода Terminal.");
        return AutomationElement.FromHandle(site).FindAll(TreeScope.Descendants, Item).Cast<AutomationElement>().ToList();
    }
    static List<Tab> Snapshot(IntPtr hwnd) {
        var elements = Elements(hwnd);
        if (elements.Count == 0) throw new InvalidOperationException("Windows не вернула ни одной вкладки.");
        var result = elements.Select(el => new Tab {
            Host = hwnd, Id = Id(el), Raw = el.Current.Name,
            Progress = el.FindFirst(TreeScope.Descendants, Progress) != null
        }).ToList();
        // Query the actual list once. The outer TabView reports a different RuntimeId,
        // and polling individual IsSelected flags can span two different selections.
        var list = TreeWalker.RawViewWalker.GetParent(elements[0]);
        if (list == null) throw new InvalidOperationException("Список вкладок Terminal недоступен.");
        var selection = (SelectionPattern)list.GetCurrentPattern(SelectionPattern.Pattern);
        var selected = selection.Current.GetSelection().Select(Id).ToArray();
        MarkSelection(result, selected);
        return result;
    }
    static void MarkSelection(List<Tab> tabs, string[] selected) {
        int unique = tabs.Select(t => t.Id).Distinct().Count();
        int matches = tabs.Count(t => selected.Contains(t.Id));
        if (tabs.Count == 0 || unique != tabs.Count || selected.Length != 1 || matches != 1)
            throw new InvalidOperationException(String.Format(
                "Вкладок: {0}, уникальных: {1}, выбрано: {2}, совпало: {3}. Ожидалась одна активная вкладка.",
                tabs.Count, unique, selected.Length, matches));
        foreach (var tab in tabs) tab.Selected = tab.Id == selected[0];
    }
    public static List<Tab> Read(IntPtr hwnd) {
        var result = Snapshot(hwnd);
        Bindings.Load(hwnd, result);
        return result;
    }
    public static List<Tab> ReadAll() {
        // A window or tab may disappear between enumeration and selection. Never
        // combine a partial snapshot with a new one, or retry a user action.
        for (int attempt = 0; ; attempt++) {
            var tabs = new List<Tab>();
            IntPtr current = IntPtr.Zero;
            try {
                foreach (var hwnd in Native.Terminals()) {
                    current = hwnd;
                    tabs.AddRange(Read(hwnd));
                }
                return tabs;
            } catch (Exception ex) {
                if (!(ex is InvalidOperationException || ex is ElementNotAvailableException)) throw;
                if (attempt != 0) throw new InvalidOperationException(
                    "Не удалось прочитать вкладки Terminal (окно " + current + ") после повтора. " + ex.Message, ex);
                Thread.Sleep(80);
            }
        }
    }
    public static void CheckSelection() {
        var tabs = new List<Tab> {new Tab {Id="A"}, new Tab {Id="B"}};
        MarkSelection(tabs, new[]{"B"});
        if (tabs[0].Selected || !tabs[1].Selected) throw new Exception("Wrong active tab");
        foreach (var ids in new[]{new string[0], new[]{"A","B"}, new[]{"unknown"}}) {
            try { MarkSelection(tabs, ids); }
            catch (InvalidOperationException) { continue; }
            throw new Exception("Inconsistent selection accepted");
        }
        tabs.Add(new Tab {Id="B"});
        try { MarkSelection(tabs, new[]{"A"}); }
        catch (InvalidOperationException) {
            Console.WriteLine("OK: active tab, no selection, multiple selection, stale and duplicate IDs");
            return;
        }
        throw new Exception("Duplicate tab ID accepted");
    }
    public static void Select(IntPtr hwnd, Tab tab) {
        var el = Elements(hwnd).SingleOrDefault(e => Id(e) == tab.Id);
        if (el == null || !(tab.Aliases ?? new[]{tab.Raw}).Contains(el.Current.Name))
            throw new InvalidOperationException("Вкладка изменилась. Выберите её заново.");
        if (Native.GetForegroundWindow() != hwnd)
            throw new InvalidOperationException("Фокус перешёл в другое окно.");
        var selection = Selection(el);
        // Re-selecting the active Terminal tab can focus its header instead of the terminal.
        if (!selection.Current.IsSelected) selection.Select();
        for (int i = 0; i < 15; i++) {
            if (selection.Current.IsSelected) {
                RestoreInput(hwnd, el, selection);
                return;
            }
            Thread.Sleep(40);
        }
        throw new InvalidOperationException("Terminal не подтвердил переключение.");
    }
    static void RestoreInput(IntPtr hwnd, AutomationElement header, SelectionItemPattern selection) {
        // Never steal focus from a search box, popup, or another window.
        if (Native.GetForegroundWindow() != hwnd || !header.Current.HasKeyboardFocus) return;
        var controls = AutomationElement.FromHandle(hwnd).FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl"))
            .Cast<AutomationElement>().Where(c => !c.Current.IsOffscreen && c.Current.IsKeyboardFocusable).ToList();
        if (!selection.Current.IsSelected || !header.Current.HasKeyboardFocus || Native.GetForegroundWindow() != hwnd) return;
        if (controls.Count != 1)
            throw new InvalidOperationException("Не удалось однозначно выбрать поле ввода Terminal.");
        controls[0].SetFocus();
        if (!controls[0].Current.HasKeyboardFocus && header.Current.HasKeyboardFocus)
            throw new InvalidOperationException("Фокус остался на заголовке вкладки Terminal.");
    }
}

sealed class Drawer {
    readonly Window window;
    readonly ItemsControl cards;
    readonly TextBox search;
    readonly Button pin;
    readonly TextBlock notice;
    readonly ScrollViewer scroll;
    readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
    readonly Stopwatch clock = Stopwatch.StartNew();
    List<Tab> tabs = new List<Tab>();
    List<Tab> allTabs = new List<Tab>();
    Tray tray;
    bool fromTray, refreshFailed;
    IntPtr host, self;
    double scale;
    readonly Border surface;
    readonly TranslateTransform motion;
    bool pinned, reading, selecting, prepared, moving, closing;
    TimeSpan? clearFrameTime;
    long started;
    double startX;
    long edgeSince, leftSince, nextPoll;
    int generation;
    Attention attention;
    readonly Bridge bridge;
    enum View { Attention, Work, All }
    View view = View.All;
    bool chooseDefault;
    long nextWatch;
    T Part<T>(string name) where T:class { return (T)window.FindName(name); }

    Drawer(Bridge bridge) {
        this.bridge = bridge;
        attention = new Attention(new Session[0]);
        using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Drawer.xaml"))
            window = (Window)XamlReader.Load(xaml);
        cards = Part<ItemsControl>("Cards"); search = Part<TextBox>("Search");
        notice = Part<TextBlock>("Notice"); pin = Part<Button>("Pin"); scroll = Part<ScrollViewer>("Scroll");
        surface = Part<Border>("Surface");
        motion = (TranslateTransform)surface.RenderTransform;
        search.TextChanged += delegate { Filter(); scroll.ScrollToTop(); };
        pin.Click += delegate {
            pinned = !pinned;
            pin.Content = pinned ? "Открепить" : "Закрепить";
        };
        Part<Button>("Quit").Click += delegate { window.Close(); };
        foreach (View value in Enum.GetValues(typeof(View))) {
            var choice = value;
            Part<Button>(value.ToString()).Click += delegate {
                view = choice; Filter(); scroll.ScrollToTop();
            };
        }
        cards.AddHandler(Button.ClickEvent, new RoutedEventHandler((s,e) => {
            var button = (Button)e.OriginalSource;
            var tab = (Tab)button.DataContext;
            if ((string)button.Tag == "ack") { attention.Acknowledge(tab); tray.Update(allTabs, bridge.Current); Filter(); }
            else Choose(tab);
        }));
        window.PreviewKeyDown += (s,e) => {
            if (e.Key == Key.Escape) { e.Handled = true; Hide(); }
            if (e.Key == Key.Enter && search.IsKeyboardFocused && cards.Items.Count > 0) {
                e.Handled = true; Choose((Tab)cards.Items[0]);
            }
        };
        window.Closed += delegate {
            timer.Stop();
            CompositionTarget.Rendering -= Animate;
            CompositionTarget.Rendering -= FinishHide;
        };
        timer.Tick += Tick;
    }
    void Filter() {
        string query = search.Text.Trim();
        int count = tabs.Count(t => t.Attention);
        if (chooseDefault && tabs.Count > 0) {
            view = count > 0 ? View.Attention : View.All;
            chooseDefault = false;
        }
        FilterButton(View.Attention, "Внимание", count);
        FilterButton(View.Work, "В работе", tabs.Count(t => t.Group == 2));
        FilterButton(View.All, "Все", tabs.Count);
        var found = tabs.Where(t => (view == View.All || (view == View.Work ? t.Group == 2 : t.Attention))
            && (t.Title.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0
                || (t.Project ?? "").IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0)).OrderBy(t=>t.Group).ToArray();
        int last = -1;
        string[] names = {"Ждут ответа", "Работа завершилась", "В работе", "Остальные"};
        foreach (var tab in found) {
            tab.Section = last != tab.Group && view != View.Work ? names[tab.Group] : null;
            last = tab.Group;
        }
        cards.ItemsSource = found;
        Part<Run>("Count").Text = "  " + tabs.Count;
        Part<TextBlock>("Hint").Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        notice.Text = found.Length != 0 ? "" : tabs.Count == 0 ? "Читаю вкладки…" : query.Length != 0 ? "Ничего не найдено"
            : view == View.Attention ? "Ничего не требует внимания" : "Нет активных задач";
        notice.Visibility = notice.Text == "" ? Visibility.Collapsed : Visibility.Visible;
    }
    void FilterButton(View value, string name, int count) {
        var button = Part<Button>(value.ToString());
        button.Content = name + "  " + count;
        button.Background = value == view ? (Brush)window.Resources["ActiveFilter"] : Brushes.Transparent;
        button.Foreground = value == view ? Brushes.White : Brushes.LightSteelBlue;
    }
    void Error(Exception e) {
        notice.Text = e.Message;
        notice.Visibility = Visibility.Visible;
        Console.Error.WriteLine("{0:O} {1}", DateTimeOffset.Now, e);
    }
    void ApplyReport(List<Tab> current, bool focused, IntPtr foreground) {
        var report = bridge.Current;
        var health = Part<TextBlock>("Health");
        health.Text = report.Warning;
        health.Visibility = health.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        attention.Apply(current, report.Sessions, clock.ElapsedMilliseconds, focused, foreground);
        if (tray != null) tray.Update(current, report);
    }
    async void Refresh() {
        reading = true;
        int request = generation;
        var target = host;
        try {
            var snapshot = await Task.Run(() => Tabs.ReadAll());
            if (request != generation || target != host || selecting) return;
            var foreground = Native.GetForegroundWindow();
            ApplyReport(snapshot, Native.RecentlyActive(), foreground);
            refreshFailed = false;
            var updated = snapshot.Where(t=>t.Host == target).ToList();
            // Keep the displayed objects for acknowledgement clicks until the list changes.
            if (updated.Count == tabs.Count && updated.Zip(tabs, (a,b) => a.Same(b)).All(v => v)) {
                allTabs = snapshot.Where(t=>t.Host != target).Concat(tabs).ToList();
                return;
            }
            allTabs = snapshot;
            tabs = updated;
            Filter();
        } catch (Exception e) {
            attention.ResetView();
            if (request == generation) {
                tabs.Clear(); Filter();
                if (!refreshFailed) { Error(e); tray.Error(e.Message); }
                else notice.Text = e.Message;
                refreshFailed = true;
            }
        } finally {
            reading = false;
            if (request == generation && edgeSince != 0) prepared = true;
        }
    }
    async void Choose(Tab tab) {
        if (selecting || closing || !tabs.Contains(tab)) return;
        attention.ResetView();
        var target = host;
        selecting = true;
        try {
            if (Native.GetForegroundWindow() != target && (Native.GetForegroundWindow() != self || !Native.SetForegroundWindow(target)))
                throw new InvalidOperationException("Не удалось вернуть фокус Terminal.");
            await Task.Run(() => Tabs.Select(target, tab));
            if (!pinned) Hide();
        } catch (Exception e) { Error(e); }
        finally { selecting = false; nextPoll = 0; }
    }
    void Reset() {
        generation++;
        edgeSince = leftSince = 0;
        prepared = fromTray = false;
        if (!window.IsVisible || clearFrameTime.HasValue) return;
        CompositionTarget.Rendering -= Animate;
        moving = closing = true;
        surface.CacheMode = null;
        motion.X = -window.Width;
        // Rendering runs before composition. Keep the window visible for one
        // fully transparent frame so Show cannot replay the previous bitmap.
        clearFrameTime = TimeSpan.MinValue;
        CompositionTarget.Rendering += FinishHide;
    }
    void FinishHide(object sender, EventArgs args) {
        var frame = ((RenderingEventArgs)args).RenderingTime;
        if (clearFrameTime == TimeSpan.MinValue) clearFrameTime = frame;
        if (clearFrameTime == frame) return;
        CompositionTarget.Rendering -= FinishHide;
        clearFrameTime = null;
        window.Hide();
        moving = closing = false;
    }
    void Slide(bool outward) {
        moving = true;
        closing = !outward;
        surface.CacheMode = new BitmapCache();
        startX = motion.X;
        started = -1;
        CompositionTarget.Rendering -= Animate;
        CompositionTarget.Rendering += Animate;
    }
    void Animate(object sender, EventArgs args) {
        // Base position on monotonic time, not on WPF's predicted presentation time.
        long now = clock.ElapsedMilliseconds;
        if (started < 0) started = now;
        double t = Math.Min(1, (now - started) / (closing ? 195.0 : 250.0));
        double end = closing ? -window.Width : 0;
        motion.X = startX + (end - startX) * t * t * (3 - 2 * t);
        if (t < 1) return;
        if (closing) { Reset(); return; }
        CompositionTarget.Rendering -= Animate;
        surface.CacheMode = null;
        moving = false;
    }
    void Hide() {
        if (closing) return;
        if (Native.GetForegroundWindow() == self && Native.IsTerminal(host)) Native.SetForegroundWindow(host);
        generation++;
        Slide(false);
    }
    void Open() {
        leftSince = 0;
        scroll.ScrollToTop();
        motion.X = -window.Width;
        window.Show();
        window.UpdateLayout();
        Slide(true);
    }
    async void OpenFromTray(bool allowDirect) {
        if (selecting) return;
        selecting = true;
        try {
            Reset();
            if (allowDirect) {
                // The request may have been answered or moved since the last tray poll.
                var current = await Task.Run(() => Tabs.ReadAll());
                ApplyReport(current, false, IntPtr.Zero);
            }
            var direct = allowDirect ? tray.DirectTab : null;
            var windows = Native.Terminals();
            var target = tray.Target;
            if (!windows.Contains(target)) {
                if (direct != null) throw new InvalidOperationException("Окно с запросом уже закрыто.");
                target = windows.FirstOrDefault();
            }
            if (target == IntPtr.Zero) throw new InvalidOperationException("Нет открытых окон Windows Terminal.");
            if (Native.IsIconic(target)) Native.ShowWindow(target, 9); // SW_RESTORE
            if (Native.GetForegroundWindow() != target && !Native.SetForegroundWindow(target))
                throw new InvalidOperationException("Windows не разрешила перевести фокус в Terminal.");
            host = target;
            if (direct == null) fromTray = true;
            else await Task.Run(() => Tabs.Select(target, direct));
        } catch (Exception e) {
            Error(e);
            tray.Error(e.Message);
        } finally { selecting = false; nextWatch = 0; }
    }
    void Tick(object sender, EventArgs args) {
        if (selecting) return;
        var fg = Native.GetForegroundWindow();
        if (fg != self && (!Native.IsTerminal(fg) || fg != host)) {
            if (window.IsVisible || edgeSince != 0) Reset();
            host = Native.IsTerminal(fg) ? fg : IntPtr.Zero;
            edgeSince = 0;
        }
        if (fg != host || host == IntPtr.Zero || !Native.RecentlyActive()) attention.ResetView();
        if (host == IntPtr.Zero) {
            if (!reading && clock.ElapsedMilliseconds >= nextWatch) {
                nextWatch = clock.ElapsedMilliseconds+1000; Refresh();
            }
            return;
        }
        Native.Rect rect; Native.Point mouse, origin = new Native.Point();
        if (!Native.GetClientRect(host, out rect) || !Native.ClientToScreen(host, ref origin) || !Native.GetCursorPos(out mouse)) {
            Reset(); return;
        }
        double x = (mouse.X-origin.X)/scale, y = (mouse.Y-origin.Y)/scale;
        double width = Math.Min(362,rect.Right/scale), height = rect.Bottom/scale;
        long now = clock.ElapsedMilliseconds;
        if (width < 240 || height < 220) { if (window.IsVisible || edgeSince != 0) Reset(); return; }
        if (moving) return;
        if (!window.IsVisible) {
            if (!fromTray && (x < 0 || x >= 9 || y < 42 || y >= height || Native.GetAsyncKeyState(1) < 0)) {
                if (edgeSince != 0) Reset();
                if (!reading && now >= nextWatch) { nextWatch = now+500; Refresh(); }
                return;
            }
            // Use the hover delay to read and build the list, not to animate an empty window.
            if (edgeSince == 0) {
                generation++;
                edgeSince = now;
                search.Clear();
                tabs.Clear();
                chooseDefault = true;
            }
            if (!prepared && !reading) Refresh();
            if ((!fromTray && now-edgeSince < 175) || !prepared) return;
        }
        window.Left = origin.X/scale; window.Top = origin.Y/scale;
        window.Width = width; window.Height = height;
        if (!window.IsVisible) { nextPoll = now + 1000; Open(); return; }
        bool inside = x >= 0 && x < width && y >= 0 && y < height;
        if (fromTray && (inside || Native.GetAsyncKeyState(1) < 0 || Native.GetAsyncKeyState(27) < 0)) fromTray = false;
        if (inside || pinned || fromTray || (search.IsKeyboardFocused && fg == self)) leftSince = 0;
        else if (leftSince == 0) leftSince = now;
        else if (now-leftSince > 340) { Hide(); return; }
        if (!reading && now >= nextPoll) { nextPoll = now + 1000; Refresh(); }
    }
    void Run(Application app) {
        self = new WindowInteropHelper(window).EnsureHandle();
        scale = HwndSource.FromHwnd(self).CompositionTarget.TransformToDevice.M11;
        using (tray = new Tray(OpenFromTray, window.Close)) {
            timer.Start(); app.Run(); timer.Stop();
        }
    }
    void CheckAttention() {
        var s = new Session { Id="s", Agent="Codex", Titles=new[]{"sample"}, Turn="1", State="done" };
        var sessions = new[]{s};
        var track = new Attention(sessions);
        Func<long,bool,Tab> observe = (now,focused) => {
            var row = new Tab { Id="tab", Selected=true, Raw="sample" };
            track.Apply(new List<Tab>{row}, sessions, now, focused);
            return row;
        };
        if (observe(0,true).Pending) throw new InvalidOperationException("Old reply counted");
        track = new Attention(new Session[0]);
        s.Preexisting = true;
        s.Topic = "sample | project"; s.Project = "project";
        var attached = observe(0,true);
        if (attached.Pending || attached.Project!="project" || attached.Title!="sample")
            throw new InvalidOperationException("Late reader startup or project title failed");
        s.Preexisting = false;
        s.Turn = "2";
        if (!observe(10,true).Pending || !observe(1900,true).Pending || !observe(2200,false).Pending
            || !observe(8000,true).Pending || !observe(9999,true).Pending || observe(10000,true).Pending)
            throw new InvalidOperationException("Focus interval failed");
        s.State = "question";
        if (!observe(11000,true).Attention || !observe(14000,true).Attention)
            throw new InvalidOperationException("Question expired");
        s.State = "error";
        var error = observe(15000,true);
        if (!observe(20000,true).Pending) throw new InvalidOperationException("Error expired");
        track.Acknowledge(error);
        if (observe(21000,true).Attention) throw new InvalidOperationException("Error not acknowledged");
        s.Agent = "Claude";
        s.State = "limit";
        track = new Attention(sessions);
        var alerts = new Alerts();
        var limit = observe(22000,false);
        alerts.Update(new[]{limit});
        if (!limit.Attention || alerts.Badge != 2 || alerts.DirectTab != limit || limit.ShowAck != Visibility.Collapsed)
            throw new InvalidOperationException("Claude limit did not request attention");
        if (!observe(25000,true).Pending || !observe(26999,true).Pending || !observe(27000,false).Pending
            || !observe(28000,true).Pending || !observe(29999,true).Pending)
            throw new InvalidOperationException("Limit dismissed without continuous focus");
        var viewed = observe(30000,true);
        alerts.Update(new[]{viewed});
        if (viewed.Attention || viewed.Status != "Лимит исчерпан" || alerts.Badge != 0 || observe(32000,false).Pending)
            throw new InvalidOperationException("Viewed limit still pending or status lost");
        s.Turn = "3";
        if (!alerts.Update(new[]{observe(33000,false)}) || alerts.Badge != 2)
            throw new InvalidOperationException("New limit not reported");
        Console.WriteLine("OK: Claude usage limit, uninterrupted focus, cleared badge, new limit");
        var duplicates = new List<Tab> { new Tab{Raw="sample"}, new Tab{Raw="sample"} };
        track.Apply(duplicates,sessions,0,false);
        if (duplicates.Any(t=>t.Agent!=null)) throw new InvalidOperationException("Duplicate tab matched");
        track.Apply(duplicates.Take(1).ToList(),new[]{s,s},0,false);
        if (duplicates[0].Agent!=null) throw new InvalidOperationException("Duplicate session matched");
        tabs = new List<Tab> {new Tab {Raw="Done", State="done", Pending=true}, new Tab {Raw="Busy", State="work"},
                              new Tab {Raw="Approval", State="approval"}, new Tab {Raw="Idle"}};
        chooseDefault = true; Filter();
        if (view != View.Attention || cards.Items.Count != 2 || cards.Items[0] != tabs[2])
            throw new InvalidOperationException("Wrong default or priority");
        Part<Button>("Work").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (cards.Items.Count != 1 || cards.Items[0] != tabs[1]) throw new InvalidOperationException("Work filter failed");
        tabs.RemoveAll(t=>t.Attention); chooseDefault = true; Filter();
        if (view != View.All || cards.Items.Count != 2) throw new InvalidOperationException("Wrong empty default");
        Console.WriteLine("OK: focus, questions, acknowledgement, duplicate titles, filters");
    }
    void Check() {
        Tabs.CheckSelection();
        Match.Check();
        Alerts.Check();
        CheckAttention();
        var windows = Native.Terminals();
        var target = windows.First();
        allTabs = Task.Run(() => windows.SelectMany(Tabs.Read).ToList()).GetAwaiter().GetResult();
        ApplyReport(allTabs, false, IntPtr.Zero);
        Console.WriteLine("Linked tabs: {0}, projects: {1}", allTabs.Count(t=>t.Agent!=null), allTabs.Count(t=>t.Project!=null));
        foreach (var group in allTabs.Where(t=>t.Agent!=null).GroupBy(t=>t.Agent))
            Console.WriteLine("Linked {0}: {1}",group.Key,group.Count());
        Console.WriteLine("Registered tabs: {0}, agent questions: {1}",allTabs.Count(t=>t.Pane!=null),allTabs.Count(t=>t.State=="question"));
        Console.WriteLine("Monitored windows: {0}, minimized: {1}, alerts: {2}", windows.Count,windows.Count(Native.IsIconic),allTabs.Count(t=>t.Attention));
        tabs = allTabs.Where(t=>t.Host==target).ToList();
        Filter();
        foreach (var group in tabs.Where(t => t.Agent != null).GroupBy(t=>t.Agent)) {
            if (group.Any(t=>t.Icon==null)) throw new InvalidOperationException("Missing logo");
            Console.WriteLine("{0}: {1}",group.Key,group.Count());
        }
        if (cards.Items.Count != tabs.Count) throw new InvalidOperationException("Missing cards");
        foreach (var card in tabs.Where(t=>t.Project!=null)) {
            search.Text = card.Project;
            if (!cards.Items.Contains(card)) throw new InvalidOperationException("Project search failed");
        }
        search.Text = tabs[0].Title;
        if (!cards.Items.Contains(tabs[0])) throw new InvalidOperationException("Search failed");
        search.Clear();
        Console.WriteLine("Tabs: {0}, selected: {1}, progress: {2}", tabs.Count, tabs.Count(t=>t.Selected), tabs.Count(t=>t.Progress));
        // Exercise the real templates and animations off-screen, without taking focus.
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 64;
        window.Top = SystemParameters.VirtualScreenTop;
        window.Height = 440;
        Open();
        CheckSlide(true);
        if (cards.ItemContainerGenerator.ContainerFromIndex(0) == null)
            throw new InvalidOperationException("First card missing after opening");
        var bar = (System.Windows.Controls.Primitives.ScrollBar)scroll.Template.FindName("PART_VerticalScrollBar", scroll);
        if (scroll.ScrollableHeight > 0) {
            if (!bar.IsVisible || bar.ActualWidth > 13 || bar.Track == null || bar.Track.Thumb.ActualHeight <= 0)
                throw new InvalidOperationException("Slim scrollbar not rendered");
            scroll.ScrollToEnd();
            window.UpdateLayout();
            if (scroll.VerticalOffset < 1 || Math.Abs(bar.Value - scroll.ScrollableHeight) > 0.1)
                throw new InvalidOperationException("Scrollbar offset mismatch");
            Console.WriteLine("Scrollbar: {0} DIP, scrolled to {1:0}", bar.ActualWidth, bar.Value);
        }
        scroll.ScrollToTop();
        window.Height = scroll.ExtentHeight + 330;
        window.UpdateLayout();
        if (bar.IsVisible) throw new InvalidOperationException("Scrollbar visible without overflow");
        Hide();
        CheckSlide(false);
        if (window.IsVisible) throw new InvalidOperationException("Drawer did not close");
        Open();
        CheckSlide(true);
        CheckSlide(false, true); // Losing focus skips the slide-out.
        if (window.IsVisible) throw new InvalidOperationException("Drawer did not reset");
    }
    void CheckSlide(bool opening, bool immediate = false) {
        var frame = new DispatcherFrame();
        int steps = 0;
        double previous = motion.X;
        bool reversed = false, clearFrame = false;
        EventHandler observe = delegate {
            if (window.IsVisible && motion.X <= -window.Width) clearFrame = true;
            double delta = motion.X - previous;
            if (moving && Math.Abs(delta) > 0.01) {
                if ((delta > 0) != opening) reversed = true;
                previous = motion.X;
                steps++;
            }
        };
        var pump = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(12) };
        var watch = Stopwatch.StartNew();
        pump.Tick += delegate { if (!moving || watch.ElapsedMilliseconds > 2500) frame.Continue = false; };
        CompositionTarget.Rendering += observe;
        if (immediate) Reset();
        pump.Start();
        Dispatcher.PushFrame(frame);
        pump.Stop();
        CompositionTarget.Rendering -= observe;
        Console.WriteLine("{0}: {1} steps, {2} ms", opening ? "Open" : "Close", steps, watch.ElapsedMilliseconds);
        if (!opening && !clearFrame) throw new InvalidOperationException("Window hidden before the clear frame");
        if (moving || reversed || steps == 0) throw new InvalidOperationException("Slide check failed");
    }
    [STAThread] static int Main(string[] args) {
        if (args.Length == 3 && args[0] == "--register") {
            try { Bindings.Register(args[1],args[2]); return 0; }
            catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
        }
        bool check = args.Length > 0 && args[0] == "--check";
        int i = check ? 1 : 0;
        try {
            string distro = null;
            if (args.Length != i) {
                if (args.Length != i+2 || args[i] != "--distro" ||
                    !System.Text.RegularExpressions.Regex.IsMatch(args[i+1], @"\A[\w][\w.-]*\z"))
                    throw new ArgumentException("TerminalDrawer.exe [--check] [--distro NAME]");
                distro = args[i+1];
            }
            bool owner;
            using (var mutex = new Mutex(true, check ? null : @"Local\TerminalDrawer.WSL", out owner)) {
                if (!owner) return 0;
                var app = new Application();
                using (var bridge = new Bridge(distro, check)) {
                    var drawer = new Drawer(bridge);
                    if (check) drawer.Check(); else drawer.Run(app);
                }
            }
            return 0;
        } catch (Exception e) {
            Console.Error.WriteLine(e);
            if (!check) MessageBox.Show(e.GetBaseException().Message, "Terminal Drawer", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }
}
