using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls.Shapes;
using Avalonia.Input.Platform;

namespace DandyPicker
{
    // The Sessions tab: every Claude Code chat on this PC from every profile. Read one, share it into
    // another profile's sidebar, keep shared copies in sync, link a project folder, bring back an
    // archived or deleted chat, or write a handoff note. The work happens in Sessions.cs and Keep.cs.
    class SessionsView : DockPanel
    {
        readonly MainWindow host;

        List<SessionInfo> all = new List<SessionInfo>();
        List<SessionProfile> profiles = new List<SessionProfile>();
        Sessions.Running running = new Sessions.Running();
        List<SyncStatus> outOfSync = new List<SyncStatus>();
        List<DeletedChat> deleted = new List<DeletedChat>();
        string current;           // path of the session on the right, or null for one of the pages below
        string page = "links";    // links, sync, deleted or web, when current is null
        string flash;             // a result to show once at the top of the Sidebars card
        List<WebExport> exports;  // claude.ai data exports, read when their page is first opened
        List<WebChat> webChats = new List<WebChat>();
        WebChat webChat;          // the one shown, or null for their list
        string webQuery = "";
        bool loaded, loading, started, fillingProjects;

        readonly TextBox search;
        readonly ComboBox project, profile;
        readonly CheckBox archived, onlyShared;
        readonly StackPanel list, profileBar, nav;
        readonly ScrollViewer right;
        readonly TextBlock count;
        readonly Button refresh, foldAll;
        List<string> projects = new List<string>();
        readonly HashSet<string> collapsed;                                                             // project folders, kept between starts
        readonly HashSet<string> collapsedNow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // while searching, which starts with everything open

        Window Owner { get { return TopLevel.GetTopLevel(this) as Window; } }
        IClipboard Clipboard_ { get { return TopLevel.GetTopLevel(this)?.Clipboard; } }

        public SessionsView(MainWindow host)
        {
            this.host = host;
            collapsed = new HashSet<string>(host.CollapsedProjects, StringComparer.OrdinalIgnoreCase);

            // ----- left: profiles, pages, filters, the list -----
            var caption = Ui.Text("EVERY CLAUDE CODE CHAT ON THIS PC", 11.5, "Muted");
            caption.LetterSpacing = 1.6;
            var title = Ui.Text("Sessions", 28, "Text", FontWeights.SemiBold);
            refresh = Ui.IconBtn("refresh", "Refresh", async delegate { await Refresh(true); }, "Btn");
            refresh.Tip("Check again which profiles and chats are open, and re-read the sessions");
            refresh.VerticalAlignment = VerticalAlignment.Center;
            var titleRow = new DockPanel();
            DockPanel.SetDock(refresh, Dock.Right);
            titleRow.Children.Add(refresh);
            titleRow.Children.Add(title);
            var head = Ui.Stack(2, caption, titleRow);

            profileBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var profileScroll = new ScrollViewer { Content = profileBar, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
            nav = Ui.Stack(0);

            search = new TextBox { PlaceholderText = "Search titles, first prompts, folders..." };
            search.TextChanged += delegate { collapsedNow.Clear(); RenderList(); };
            project = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "All projects" };
            profile = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "All profiles" };
            project.SelectionChanged += delegate { if (!fillingProjects) RenderList(); };
            profile.SelectionChanged += delegate { RenderList(); };
            archived = new CheckBox { Content = "Show archived", FontSize = 12.5 };
            onlyShared = new CheckBox { Content = "Only shared", FontSize = 12.5 };
            archived.IsCheckedChanged += delegate { RenderList(); };
            onlyShared.IsCheckedChanged += delegate { RenderList(); };
            var combos = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*") };
            Grid.SetColumn(project, 2);
            combos.Children.Add(profile); combos.Children.Add(project);   // the account first: it narrows the projects
            count = Ui.Text("", 12, "Faint");
            count.VerticalAlignment = VerticalAlignment.Center;
            foldAll = Ui.Btn("Collapse all", null, "BtnLink");
            foldAll.FontSize = 12; foldAll.Height = 22; foldAll.Padding = new Thickness(4, 0);
            foldAll.Click += delegate { FoldAll(); };
            var countRow = new DockPanel();
            DockPanel.SetDock(foldAll, Dock.Right);
            countRow.Children.Add(foldAll);
            countRow.Children.Add(count);

            var filters = Ui.Stack(10, head, profileScroll, nav, search, combos, Ui.Row(16, archived, onlyShared), countRow);
            filters.Margin = new Thickness(20, 18, 20, 12);

            list = new StackPanel { Margin = new Thickness(10, 0, 10, 16) };
            list.Children.Add(Pad(Ui.Text("Reading sessions... the first time can take a minute.", 13, "Muted")));
            var listScroll = new ScrollViewer { Content = list, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

            var left = new DockPanel();
            DockPanel.SetDock(filters, Dock.Top);
            left.Children.Add(filters);
            left.Children.Add(listScroll);
            var leftPanel = new Border { Child = left, Width = 380, BorderThickness = new Thickness(0, 0, 1, 0) };
            leftPanel.SetResourceReference(Border.BackgroundProperty, "Panel");
            leftPanel.SetResourceReference(Border.BorderBrushProperty, "Border");

            // ----- right: a session, or one of the pages -----
            right = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

            DockPanel.SetDock(leftPanel, Dock.Left);
            Children.Add(leftPanel);
            Children.Add(right);

            KeyDown += (s, e) =>
            {
                if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control) search.Focus();
                if (e.Key == Key.F5) { e.Handled = true; _ = Refresh(true); }
            };
            RenderNav();
        }

        // The tab was picked: read everything the first time, then just check what's open.
        public void Shown()
        {
            if (!started) { started = true; Load(); ShowPage(page); }
            else _ = Refresh(false);
        }

        public void FilterProfile(string name)
        {
            if (!loaded) { pendingProfile = name; return; }
            int i = profiles.FindIndex(p => p.Name == name);
            if (i >= 0) profile.SelectedIndex = i + 1;
        }
        string pendingProfile;

        public void ShowOutOfSync() { if (!started) { started = true; page = "sync"; Load(); } ShowPage("sync"); }

        // MainWindow's background pass found something: new sync state, an auto-sync, a deletion.
        public void Housekept(List<SyncStatus> sync, bool deletedChanged)
        {
            if (sync != null) outOfSync = sync;
            if (deletedChanged) deleted = Keep.List();
            RenderNav();
            if (current == null && started && (page == "sync" || page == "deleted" && deletedChanged)) ShowPage(page);
        }

        // A profile opened or closed (MainWindow saw it).
        public void RunningChanged()
        {
            if (started) _ = Refresh(false);
        }

        // ---------- loading ----------

        async void Load()
        {
            loading = true;
            await Task.Run(() => { profiles = Sessions.LoadProfiles(); running = Sessions.RunningState(true); });
            RenderProfiles();
            List<SessionInfo> got;
            try { got = await Task.Run(() => Sessions.List()); }
            catch (Exception e) { loading = false; list.Children.Clear(); list.Children.Add(Pad(Ui.Text("Couldn't read the sessions: " + e.Message, 13, "ErrText"))); return; }
            all = got;
            await Task.Run(() => { try { outOfSync = Sessions.OutOfSync(false); } catch { } try { deleted = Keep.List(); } catch { } });
            profile.ItemsSource = new[] { "All profiles" }.Concat(profiles.Select(p => p.Name)).Concat(new[] { "No sidebar record" }).ToList();
            profile.SelectedIndex = 0;
            loaded = true;
            loading = false;
            if (pendingProfile != null) { FilterProfile(pendingProfile); pendingProfile = null; }
            RenderNav();
            RenderList();
            if (current == null) RedrawPage();   // these pages need the sessions
        }

        // 'full' re-reads every session too; otherwise only what's open and the sync state.
        async Task Refresh(bool full)
        {
            if (!loaded || loading) return;
            loading = true;
            refresh.IsEnabled = false;
            try
            {
                await Task.Run(() =>
                {
                    if (full) { Sessions.Invalidate(); try { Keep.Scan(); } catch { } }
                    profiles = Sessions.LoadProfiles();
                    running = Sessions.RunningState(true);
                    if (full) all = Sessions.List();
                    try { outOfSync = Sessions.OutOfSync(full); } catch { }
                    try { deleted = Keep.List(); } catch { }
                });
            }
            catch { }
            loading = false;
            refresh.IsEnabled = true;
            RenderProfiles();
            RenderNav();
            RenderList();
            if (current != null) ShowSession(current);
            else RedrawPage();
        }

        void RenderProfiles()
        {
            profileBar.Children.Clear();
            foreach (var p in profiles)
            {
                bool on = running.Profiles.Contains(p.Name);
                var pill = Ui.Pill(p.Name + (on ? " open" : " closed"), on ? "RunBg" : "Border", on ? "OkText" : "Muted", on ? "DotOk" : null);
                string tip = "Account " + (p.Account.Length > 0 ? p.Account : "not signed in yet") + "\n" + p.Root;
                if (!on) { pill.Tip(tip); profileBar.Children.Add(pill); continue; }
                // An open profile's pill closes it (after asking).
                string name = p.Name;
                var b = new Button { Theme = Ui.Theme("Bare"), Content = pill };
                b.Tip(tip + "\nClick to close Claude in " + name);
                b.Click += async delegate { await CloseProfile(name); };
                profileBar.Children.Add(b);
            }
        }

        async Task CloseProfile(string name)
        {
            if (await host.CloseClaude(name)) await Refresh(false);
        }

        void RenderNav()
        {
            nav.Children.Clear();
            nav.Children.Add(NavRow("link", "Linked folders", null, "links"));
            int behind = outOfSync.Count;
            nav.Children.Add(NavRow("sync", "Out of sync", behind > 0 ? behind.ToString() : null, "sync"));
            nav.Children.Add(NavRow("trash", "Recently deleted", deleted.Count > 0 ? deleted.Count.ToString() : null, "deleted"));
            nav.Children.Add(NavRow("chats", "claude.ai chats", null, "web"));
        }

        Control NavRow(string icon, string text, string badge, string target)
        {
            var dock = new DockPanel();
            if (badge != null)
            {
                var pill = Ui.Pill(badge, target == "sync" ? "WarnBg" : "Border", target == "sync" ? "WarnText" : "Muted");
                DockPanel.SetDock(pill, Dock.Right);
                dock.Children.Add(pill);
            }
            dock.Children.Add(Ui.Row(10, Ui.Icon(icon, 16, "Muted"), Ui.Text(text, 13.5, "Text")));
            var b = new Button { Theme = Ui.Theme("Row"), Content = dock };
            if (current == null && page == target) b.SetResourceReference(Button.BackgroundProperty, "SelRow");
            b.Click += delegate { webChat = null; ShowPage(target); };
            return b;
        }

        // Draws the page again after a refresh. The claude.ai chats don't depend on what's refreshed,
        // so they're left alone (with what's been typed there, and a note just made).
        void RedrawPage()
        {
            if (page == "web" && right.Content is StackPanel p && p.Tag as string == "web") return;
            ShowPage(page);
        }

        void ShowPage(string which)
        {
            page = which;
            if (which == "sync") ShowSync();
            else if (which == "deleted") ShowDeleted();
            else if (which == "web") ShowWeb();
            else ShowLinks();
        }

        static string FolderName(string p)
        {
            var parts = (p ?? "").Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[parts.Length - 1] : "(unknown folder)";
        }

        static string Kb(long n) { return n > 1_000_000 ? (n / 1e6).ToString("0.0") + " MB" : Math.Round(n / 1e3) + " KB"; }

        static string ProjectOf(SessionInfo s) { return s.Cwd.Length > 0 ? s.Cwd : s.Project; }

        // ---------- the list ----------

        // The profile filter: null for all, "" for no sidebar record, else a profile's name.
        string ProfileFilter()
        {
            int pi = profile.SelectedIndex;
            if (pi > 0 && pi <= profiles.Count) return profiles[pi - 1].Name;
            return pi == profiles.Count + 1 ? "" : null;
        }

        static bool MatchesProfile(SessionInfo s, string prof)
        {
            return prof == null || (prof.Length == 0 ? s.Profiles.Count == 0 : s.Profiles.Contains(prof));
        }

        // The project list holds only projects with chats in the profile picked (and, unless archived
        // chats are shown, chats that aren't archived). The pick is kept when it's still there.
        void FillProjects(string prof)
        {
            string chosen = project.SelectedIndex > 0 && project.SelectedIndex <= projects.Count ? projects[project.SelectedIndex - 1] : null;
            bool withArchived = archived.IsChecked == true;
            var now = all.Where(s => MatchesProfile(s, prof) && (withArchived || !s.Archived)).Select(ProjectOf)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(FolderName, StringComparer.OrdinalIgnoreCase).ToList();
            if (project.ItemsSource != null && now.SequenceEqual(projects, StringComparer.OrdinalIgnoreCase)) return;
            fillingProjects = true;
            projects = now;
            // Two folders with the same name get their parent folder too, so they can be told apart.
            var clash = new HashSet<string>(now.GroupBy(FolderName, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key), StringComparer.OrdinalIgnoreCase);
            project.ItemsSource = new[] { prof == null ? "All projects" : "All its projects (" + now.Count + ")" }
                .Concat(now.Select(f => clash.Contains(FolderName(f)) ? FolderName(f) + "  (" + FolderName(System.IO.Path.GetDirectoryName(f)) + ")" : FolderName(f))).ToList();
            int keep = chosen == null ? -1 : now.FindIndex(f => string.Equals(f, chosen, StringComparison.OrdinalIgnoreCase));
            project.SelectedIndex = keep + 1;
            fillingProjects = false;
        }

        void RenderList()
        {
            if (!loaded) return;
            string prof = ProfileFilter();
            FillProjects(prof);
            string q = (search.Text ?? "").Trim().ToLowerInvariant();
            string proj = project.SelectedIndex > 0 && project.SelectedIndex <= projects.Count ? projects[project.SelectedIndex - 1] : null;
            var rows = all.Where(s =>
                (proj == null || string.Equals(ProjectOf(s), proj, StringComparison.OrdinalIgnoreCase)) &&
                MatchesProfile(s, prof) &&
                (archived.IsChecked == true || !s.Archived) &&
                (onlyShared.IsChecked != true || s.Shared) &&
                (q.Length == 0 || (s.Title + " " + s.First + " " + s.Cwd).ToLowerInvariant().Contains(q))).ToList();

            list.Children.Clear();
            count.Text = rows.Count == all.Count ? all.Count + " sessions" : rows.Count + " of " + all.Count + " sessions";
            foldAll.IsVisible = rows.Count > 0;
            shownProjects = rows.Select(ProjectOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foldAll.Content = shownProjects.All(Folded.Contains) ? "Expand all" : "Collapse all";
            if (rows.Count == 0) { list.Children.Add(Pad(Ui.Text("No sessions match.", 13, "Muted"))); return; }
            const int max = 300;   // more than this is a search away (collapsed projects don't count)
            int left = max, cut = 0;
            var behind = new HashSet<string>(outOfSync.Select(o => o.AppSessionId));
            foreach (var g in rows.GroupBy(ProjectOf, StringComparer.OrdinalIgnoreCase))
            {
                bool folded = Folded.Contains(g.Key);
                int n = g.Count();
                list.Children.Add(ProjectHead(g.Key, n, folded));
                if (folded) continue;
                foreach (var s in g.Take(left)) list.Children.Add(ListRow(s, s.AppId != null && behind.Contains(s.AppId)));
                cut += Math.Max(0, n - left);
                left = Math.Max(0, left - n);
            }
            if (cut > 0) list.Children.Add(Pad(Ui.Text(cut + " more. Search or pick a project to narrow the list.", 12.5, "Faint")));
        }

        // The projects collapsed right now. A search opens them all, so no match stays hidden.
        HashSet<string> Folded { get { return string.IsNullOrWhiteSpace(search.Text) ? collapsed : collapsedNow; } }
        List<string> shownProjects = new List<string>();

        // A project's name over its chats; clicking it collapses or expands them.
        Control ProjectHead(string folder, int n, bool folded)
        {
            var name = Ui.SectionTitle(FolderName(folder) + " · " + n);
            var row = new DockPanel();
            var arrow = Ui.Icon(folded ? "right" : "down", 13, "Muted", 2.2);
            arrow.Margin = new Thickness(0, 0, 6, 0);
            DockPanel.SetDock(arrow, Dock.Left);
            row.Children.Add(arrow);
            row.Children.Add(name);
            var b = new Button { Theme = Ui.Theme("Row"), Content = row, Margin = new Thickness(0, 10, 0, 0) };
            b.Tip(folder + "\nClick to " + (folded ? "show" : "hide") + " its chats");
            Avalonia.Automation.AutomationProperties.SetName(b, FolderName(folder) + ", " + n + " chats, " + (folded ? "collapsed" : "expanded"));
            b.Click += delegate
            {
                if (!Folded.Remove(folder)) Folded.Add(folder);
                SaveFolded();
                RenderList();
            };
            return b;
        }

        void FoldAll()
        {
            bool open = shownProjects.All(Folded.Contains);
            foreach (var p in shownProjects) { if (open) Folded.Remove(p); else Folded.Add(p); }
            SaveFolded();
            RenderList();
        }

        void SaveFolded() { if (Folded == collapsed) host.CollapsedProjects = collapsed; }

        static Control Pad(Control c) { c.Margin = new Thickness(10, 10, 10, 0); return c; }

        Control ListRow(SessionInfo s, bool behind)
        {
            var meta = new WrapPanel { ItemSpacing = 6, LineSpacing = 4 };
            meta.Children.Add(Ui.Text(s.Modified.ToString("yyyy-MM-dd HH:mm"), 12, "Faint"));
            foreach (var p in s.Profiles) meta.Children.Add(Ui.Pill(p, "WarnBg", "WarnText"));
            if (s.Shared) meta.Children.Add(Ui.Pill(behind ? "out of sync" : "shared", "InfoBg", behind ? "DotWarn" : "Link"));
            if (s.Archived) meta.Children.Add(Ui.Pill("archived", "Border", "Muted"));
            meta.Children.Add(Ui.Text(Kb(s.Size), 12, "Faint"));
            var body = Ui.Stack(4, Ui.Text(s.Title, 13.5, "Text", FontWeights.SemiBold), meta);
            body.Margin = new Thickness(0, 8, 0, 8);
            var b = new Button { Theme = Ui.Theme("Row"), Content = body };
            if (s.Path == current) b.SetResourceReference(Button.BackgroundProperty, "SelRow");
            b.Click += delegate { ShowSession(s.Path); };
            return b;
        }

        // The newest transcript of a sidebar session, if it's on the list.
        SessionInfo SessionOf(string appId)
        {
            return appId == null ? null : all.FirstOrDefault(s => s.AppId == appId);
        }

        // ---------- one session ----------

        async void ShowSession(string path)
        {
            bool same = current == path;
            double keep = same ? right.Offset.Y : 0;
            current = path;
            RenderNav();
            RenderList();
            if (!same) right.Content = Page(Ui.Text("Reading the transcript...", 13, "Muted"));
            SessionDetail d;
            try { d = await Task.Run(() => Sessions.Read(path)); }
            catch (Exception e) { right.Content = Page(Ui.Text("Couldn't read it: " + e.Message, 13, "ErrText")); return; }
            if (current != path) return;
            var m = d.Meta;

            var origin = d.Records.Count > 0
                ? string.Join("; ", d.Records.Select(r => r.Profile + " (account " + r.Account + ")" + (r.Archived ? ", archived" : "")))
                : DeletedOf(path).Count > 0 ? string.Join("; ", DeletedOf(path).Select(x => "Deleted from " + x.Profile + " " + x.DeletedAt.ToString("yyyy-MM-dd HH:mm")))
                : "No sidebar record in any profile (a terminal session, or its record was removed)";
            var originGrid = Facts(
                "Account / profile", origin, "Project folder", m.Cwd.Length > 0 ? m.Cwd : "?", "Git branch", m.Branch.Length > 0 ? m.Branch : "—",
                "Started from", m.Entry.Length > 0 ? m.Entry : "?", "Active (UTC)", d.First.Replace("T", " ") + "  →  " + d.Last.Replace("T", " "),
                "Model", d.Models.Count > 0 ? string.Join(", ", d.Models.Keys) : "?", "Session id", m.Id, "Transcript", m.Path);

            var stats = new WrapPanel { ItemSpacing = 28, LineSpacing = 8 };
            stats.Children.Add(Stat(d.Prompts.ToString(), "your prompts"));
            stats.Children.Add(Stat(d.Replies.ToString(), "replies"));
            stats.Children.Add(Stat(d.Tools.ToString(), "tool calls"));
            stats.Children.Add(Stat(d.Files.Count.ToString(), "files changed"));
            stats.Children.Add(Stat(Kb(m.Size), "transcript"));
            var summary = Ui.Stack(12, stats);
            if (m.First.Length > 0) summary.Children.Add(Ui.Text("Started with: " + m.First, 13, "Sub"));
            if (d.Files.Count > 0)
            {
                var files = Ui.Stack(2, d.Files.Keys.Select(f => { var t = Ui.Text(f, 12, "Sub"); t.FontFamily = Ui.Mono; return (Control)t; }).ToArray());
                summary.Children.Add(new Expander { Header = Ui.Text("Files changed", 13, "Muted"), Content = files, HorizontalAlignment = HorizontalAlignment.Stretch });
            }

            var pageContent = Page(
                Ui.Text(m.Title, 24, "Text", FontWeights.SemiBold),
                Card("Origin", originGrid),
                Card("Summary", summary),
                SidebarsCard(d, path),
                CarryCard(path),
                Conversation(d));
            right.Content = pageContent;
            if (same) Dispatcher.UIThread.Post(() => right.Offset = new Vector(0, keep), DispatcherPriority.Loaded);
            else right.Offset = new Vector(0, 0);
        }

        static Control Facts(params string[] pairs)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("160,*") };
            for (int i = 0; i < pairs.Length; i += 2)
            {
                g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var k = Ui.Text(pairs[i], 13, "Muted");
                var v = new SelectableTextBlock { Text = pairs[i + 1], FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
                v.SetResourceReference(SelectableTextBlock.ForegroundProperty, "Text");
                Grid.SetRow(k, i / 2); Grid.SetRow(v, i / 2); Grid.SetColumn(v, 1);
                g.Children.Add(k); g.Children.Add(v);
            }
            return g;
        }

        static Control Stat(string value, string label)
        {
            var v = Ui.Text(value, 22, "Accent", FontWeights.SemiBold);
            return Ui.Stack(0, v, Ui.Text(label, 12, "Muted"));
        }

        static StackPanel Page(params Control[] items)
        {
            var sp = Ui.Stack(14, items);
            sp.Margin = new Thickness(36, 28, 36, 48);
            sp.MaxWidth = 1000;
            return sp;
        }

        static Border Card(string heading, params Control[] body)
        {
            var sp = Ui.Stack(10, new Control[] { Heading(heading) }.Concat(body).ToArray());
            return Ui.Panel(sp, 18, "Panel", "Border", 12);
        }

        static TextBlock Heading(string text)
        {
            var t = Ui.Text(text.ToUpperInvariant(), 12, "Accent", FontWeights.SemiBold);
            t.LetterSpacing = 0.8;
            return t;
        }

        // A button that only works while 'profileName' is closed; while it's open it's greyed out
        // and a Close link sits next to it.
        Control NeedsClosed(Button btn, string profileName)
        {
            btn.VerticalAlignment = VerticalAlignment.Center;
            if (!running.Profiles.Contains(profileName)) return btn;
            btn.IsEnabled = false;
            ToolTip.SetShowOnDisabled(btn, true);
            btn.Tip("Close " + profileName + " first: DandyPicker only changes a profile's sidebar while it's closed.");
            var close = Ui.Btn("Close " + profileName, async delegate { await CloseProfile(profileName); }, "BtnLink");
            var row = Ui.Row(6, close, btn);
            row.VerticalAlignment = VerticalAlignment.Center;
            return row;
        }

        Control SidebarsCard(SessionDetail d, string path)
        {
            var body = new List<Control>();
            var gone = DeletedOf(path);
            if (d.AppSessionId == null && gone.Count > 0)
            {
                body.Add(Ui.Text("This chat was deleted in Claude. DandyPicker kept a copy, so it can go back in the sidebar it was deleted from.", 13, "Muted"));
                foreach (var x in gone)
                {
                    int left = (int)Math.Ceiling((x.Expires - DateTime.Now).TotalDays);
                    var who = Ui.Stack(1, Ui.Text(x.Profile, 14, "Text", FontWeights.SemiBold),
                        Ui.Text("Deleted " + x.DeletedAt.ToString("yyyy-MM-dd HH:mm") + " · " + (left <= 1 ? "goes today" : left + " days left"), 12, "Muted"));
                    var restore = NeedsClosed(RestoreBtn(x, x.RestoredPath), x.Profile);
                    var dock = new DockPanel();
                    DockPanel.SetDock(restore, Dock.Right);
                    dock.Children.Add(restore);
                    dock.Children.Add(who);
                    body.Add(dock);
                }
                return Card("Recently deleted", body.ToArray());
            }
            if (d.AppSessionId == null)
            {
                body.Add(Ui.Text("This session isn't in any profile's sidebar (it was started from a terminal, or its record was removed), so there's nothing to share. Make a handoff below instead.", 13, "Muted"));
                return Card("Sidebars", body.ToArray());
            }
            body.Add(Ui.Text("Every profile reads the same transcript, so sharing puts this exact chat in another profile's sidebar. Either account can then read it and carry on in it.", 13, "Muted"));
            if (flash != null) { body.Add(Ui.Banner("Info", Ui.Text(flash, 13, "OkText"))); flash = null; }
            if (d.OpenIn.Count > 0)
                body.Add(Ui.Banner("Warn", Ui.Text("Open right now in " + string.Join(" and ", d.OpenIn) + ". Don't open it in a second account at the same time: two accounts writing to one chat at once can corrupt it. Use one at a time, and sync after switching.", 13, "WarnText")));

            var status = outOfSync.FirstOrDefault(o => o.AppSessionId == d.AppSessionId);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("180,*,Auto") };
            int row = 0;
            foreach (var p in profiles)
            {
                bool on = running.Profiles.Contains(p.Name);
                var rec = d.Records.FirstOrDefault(r => r.Profile == p.Name);
                bool added = d.Added.Contains(p.Name);
                string state; Button btn = null;
                string pn = p.Name;
                var buttons = new List<Control>();
                if (rec != null)
                {
                    state = added ? "In sidebar (shared here by DandyPicker)" : "In sidebar (original)";
                    if (rec.Archived) state += ", archived";
                    if (status != null && status.Behind.Contains(pn)) state += " · behind " + status.From;
                    if (rec.Archived)
                    {
                        btn = Ui.Btn("Unarchive in " + pn, delegate
                        {
                            Act(() => Sessions.Unarchive(d.AppSessionId, pn), "Unarchived in " + pn + ". It's back in the sidebar next time " + pn + " opens.", path);
                        }, "BtnPrimary");
                        btn.Tip("Puts it back in " + pn + "'s sidebar. A backup of the record is kept.");
                        buttons.Add(NeedsClosed(btn, pn));
                    }
                    if (added)
                    {
                        var remove = Ui.Btn("Remove from " + pn, delegate
                        {
                            if (!Dialogs.Ask(Owner, "Remove from " + pn + "?", "The chat itself stays, and so does every other sidebar that has it. A backup of " + pn + "'s record is kept.", "Remove", "Cancel", false)) return;
                            Act(() => Sessions.Unshare(d.AppSessionId, pn), "Removed from " + pn + ".", path);
                        });
                        buttons.Add(NeedsClosed(remove, pn));
                    }
                }
                else if (gone.Any(x => x.Profile == pn))
                {
                    var x = gone.First(y => y.Profile == pn);
                    state = "Deleted " + x.DeletedAt.ToString("yyyy-MM-dd HH:mm");
                    buttons.Add(NeedsClosed(RestoreBtn(x, path), pn));
                }
                else
                {
                    state = "Not in sidebar";
                    btn = Ui.Btn("Share to " + pn, delegate
                    {
                        Act(() => { var under = Sessions.Share(d.AppSessionId, pn); return under; },
                            r => "Shared to " + pn + ". Open " + pn + " and it's in the sidebar under " + FolderName(d.Meta.Cwd) + ".", path);
                    }, "BtnPrimary");
                    buttons.Add(NeedsClosed(btn, pn));
                }
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var who = Ui.Stack(1, Ui.Text(pn, 14, "Text", FontWeights.SemiBold), Ui.Text("account " + p.Account + " · " + (on ? "open" : "closed"), 12, "Muted"));
                var st = Ui.Text(state, 13, "Sub"); st.VerticalAlignment = VerticalAlignment.Center;
                st.Margin = new Thickness(0, 0, 12, 0);
                who.Margin = new Thickness(0, 8);
                Grid.SetRow(who, row); Grid.SetRow(st, row); Grid.SetColumn(st, 1);
                grid.Children.Add(who); grid.Children.Add(st);
                if (buttons.Count > 0)
                {
                    var cell = Ui.Row(8, buttons.ToArray());
                    cell.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetRow(cell, row); Grid.SetColumn(cell, 2); grid.Children.Add(cell);
                }
                row++;
            }
            body.Add(grid);
            if (d.Records.Select(r => r.Profile).Distinct().Count() > 1)
            {
                var sync = Ui.Btn("Sync now", delegate
                {
                    Act(() => Sessions.Sync(d.AppSessionId), r =>
                    {
                        var t = (Tuple<List<string>, List<string>, string>)r;
                        string s = t.Item1.Count > 0 ? "Updated " + string.Join(", ", t.Item1) + " from " + t.Item3 + "." : "Already in step.";
                        if (t.Item2.Count > 0) s += " Skipped (open): " + string.Join(", ", t.Item2) + ".";
                        return s;
                    }, path);
                });
                body.Add(Ui.Row(10, sync, Ui.Text(status == null ? "In step. Sync brings the other sidebars up to date after you've used it in one account." :
                    "Out of sync: " + string.Join(", ", status.Behind) + (status.Behind.Count > 1 ? " are" : " is") + " behind " + status.From + (status.OneWay ? " (one way)." : "."), 12.5, status == null ? "Muted" : "WarnText")));
                body.Add(DirectionRow(d, path));
                body.Add(AutoBox(d.AppSessionId, () => ShowSession(path)));
            }
            return Card("Sidebars", body.ToArray());
        }

        // Which way one chat syncs: its linked folder's way (if that's one way), both ways, or from one profile.
        Control DirectionRow(SessionDetail d, string path)
        {
            var rule = Sessions.Direction(d.AppSessionId);
            var names = profiles.Select(p => p.Name).Where(n => d.Records.Any(r => r.Profile == n)).ToList();
            var values = new List<string>(); var labels = new List<string>();
            if (rule.Folder != null)
            {
                var link = Sessions.Links().FirstOrDefault(l => l.Folder == rule.Folder);
                values.Add(null); labels.Add("As linked folder " + FolderName(rule.Folder) + (link != null ? " (from " + link.From + ")" : ""));
            }
            values.Add(rule.Folder != null ? "*" : null); labels.Add("Both ways: the copy used last wins");
            foreach (var n in names) { values.Add(n); labels.Add(OneWayText(n, names)); }
            var box = new ComboBox { MinWidth = 260, ItemsSource = labels, SelectedIndex = Math.Max(0, values.IndexOf(rule.Own)) };
            Avalonia.Automation.AutomationProperties.SetName(box, "Sync direction");
            box.SelectionChanged += delegate
            {
                if (box.SelectedIndex < 0) return;
                string want = values[box.SelectedIndex];
                Act(() => Sessions.SetDirection(d.AppSessionId, want), want != null && want != "*" ? "Only " + want + "'s changes go out now." : "Direction changed.", path);
            };
            var row = Ui.Stack(4, Labeled("Direction", box));
            if (rule.Source != null)
                row.Children.Add(Ui.Text("Sync never changes " + rule.Source + "'s sidebar entry, and leaves a copy used more recently than " + rule.Source + "'s alone. Messages aren't held back: every profile reads the same transcript.", 12.5, "Muted"));
            return row;
        }

        // "Keep in sync automatically" for one chat.
        Control AutoBox(string appId, Action after)
        {
            bool on = Sessions.AutoSyncIds().Contains(appId);
            var box = new CheckBox { Content = "Keep in sync automatically", IsChecked = on, FontSize = 13 };
            box.Tip("Whenever its copies drift apart, DandyPicker brings the ones behind up to date as soon as their profiles are closed (it checks every minute, and whenever a profile closes). Open profiles are never written to.");
            box.IsCheckedChanged += async delegate
            {
                bool want = box.IsChecked == true;
                try { await Task.Run(() => Sessions.SetAutoSync(appId, want)); }
                catch (Exception e) { Dialogs.Info(Owner, "That didn't work", e.Message); }
                if (want) host.Housekeep(true);   // catch up now, not in a minute
                var s = outOfSync.FirstOrDefault(o => o.AppSessionId == appId);
                if (s != null) s.Auto = want;
                after?.Invoke();
            };
            return box;
        }

        async void Act(Action work, string ok, string path) { Act(() => { work(); return null; }, r => ok, path); }

        async void Act(Func<object> work, Func<object, string> ok, string path)
        {
            try
            {
                var r = await Task.Run(work);
                flash = ok(r);
                if (path != null) current = path;   // Refresh redraws it (once, with the result)
            }
            catch (Exception e)
            {
                Dialogs.Info(Owner, "That didn't work", e.Message);
            }
            await Refresh(true);
        }

        Control CarryCard(string path)
        {
            var result = Ui.Stack(8);
            Button plain = null, ai = null;
            Func<bool, Task> go = async withAi =>
            {
                plain.IsEnabled = ai.IsEnabled = false;
                result.Children.Clear();
                result.Children.Add(Ui.Text(withAi ? "Writing the handoff and asking Claude for a summary (can take a minute)..." : "Writing the handoff...", 13, "Muted"));
                Handoff h = null; string err = null;
                try { h = await Task.Run(() => Sessions.MakeHandoff(path, withAi)); } catch (Exception e) { err = e.Message; }
                plain.IsEnabled = ai.IsEnabled = true;
                result.Children.Clear();
                if (err != null) { result.Children.Add(Ui.Banner("Err", Ui.Text("Couldn't make the handoff: " + err, 13, "ErrText"))); return; }
                var saved = new SelectableTextBlock { Text = "Handoff saved: " + h.File, FontSize = 13, TextWrapping = TextWrapping.Wrap };
                saved.SetResourceReference(SelectableTextBlock.ForegroundProperty, "OkText");
                var prompt = new TextBox { Text = h.Prompt, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 96, FontFamily = Ui.Mono, FontSize = 12.5 };
                var copied = Ui.Text("", 13, "OkText"); copied.VerticalAlignment = VerticalAlignment.Center;
                var copy = Ui.Btn("Copy prompt", async delegate { try { await Clipboard_.SetTextAsync(h.Prompt); copied.Text = "Copied."; } catch { copied.Text = "Couldn't copy."; } }, "BtnPrimary");
                var show = Ui.Btn("Show handoff file", delegate { Reveal(h.File); });
                result.Children.Add(saved);
                result.Children.Add(prompt);
                result.Children.Add(Ui.Row(8, copy, show, copied));
                result.Children.Add(Ui.Text("1.  In DandyPicker, open the profile you're moving to.\n2.  Start a new session in " + (h.Cwd.Length > 0 ? h.Cwd : "the project folder") + ".\n3.  Paste the prompt and send it. Claude reads the handoff and picks up where you left off.", 13, "Sub"));
            };
            plain = Ui.Btn("Make handoff", async delegate { await go(false); }, "BtnPrimary");
            ai = Ui.Btn("Make handoff + AI summary", async delegate { await go(true); });
            ai.Tip("Runs `claude -p` with your Claude Code CLI sign-in (uses a little of its plan).");
            var transcript = Ui.Btn("Show transcript file", delegate { Reveal(path); });
            return Card("Carry over with a handoff note",
                Ui.Text("Writes a note (what you asked, files changed, where it ended) to " + Sessions.HandoffsDir + ", with a prompt to paste into a new session on another account.", 13, "Muted"),
                Ui.Row(8, plain, ai, transcript), result);
        }

        static void Reveal(string file)
        {
            try { Process.Start("explorer.exe", "/select,\"" + file + "\""); } catch { }
        }

        Control Conversation(SessionDetail d)
        {
            var chat = Ui.Stack(10);
            var tools = new CheckBox { Content = "Show tool calls", FontSize = 12.5 };
            Action draw = delegate
            {
                chat.Children.Clear();
                foreach (var it in d.Items)
                {
                    if (it.Role == "tool")
                    {
                        if (tools.IsChecked != true) continue;
                        var label = Ui.Line("▸ " + it.Text, 12, "Muted"); label.FontFamily = Ui.Mono;
                        if (it.Result.Length > 0)
                        {
                            var res = new SelectableTextBlock { Text = it.Result, FontSize = 12, FontFamily = Ui.Mono, TextWrapping = TextWrapping.Wrap };
                            res.SetResourceReference(SelectableTextBlock.ForegroundProperty, "Faint");
                            chat.Children.Add(new Expander { Header = label, Content = res, Margin = new Thickness(14, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch });
                        }
                        else { label.Margin = new Thickness(14, 0, 0, 0); chat.Children.Add(label); }
                        continue;
                    }
                    bool you = it.Role == "user";
                    var who = Ui.Text((you ? "YOU" : "CLAUDE") + "  ·  " + it.Ts.Replace("T", " "), 11, "Muted");
                    who.LetterSpacing = 0.6;
                    var text = new SelectableTextBlock { Text = it.Text, FontSize = 13.5, TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
                    text.SetResourceReference(SelectableTextBlock.ForegroundProperty, "Text");
                    var bubble = new Border
                    {
                        Child = Ui.Stack(4, who, text), Padding = new Thickness(14, 10), CornerRadius = new CornerRadius(10),
                        BorderThickness = new Thickness(3, 0, 0, 0),
                    };
                    bubble.SetResourceReference(Border.BackgroundProperty, you ? "InfoBg" : "Panel");
                    bubble.SetResourceReference(Border.BorderBrushProperty, you ? "Link" : "Accent");
                    chat.Children.Add(bubble);
                }
                if (chat.Children.Count == 0) chat.Children.Add(Ui.Text("No messages.", 13, "Muted"));
            };
            if (d.Meta == null) tools.Content = "Show files and tool calls";   // a claude.ai chat
            tools.IsCheckedChanged += delegate { draw(); };
            draw();
            var head = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(tools, Dock.Right);
            head.Children.Add(tools);
            head.Children.Add(Heading("Conversation"));
            return Ui.Stack(8, head, chat);
        }

        static Border Separator()
        {
            var sep = new Border { Height = 1, Margin = new Thickness(0, 4) };
            sep.SetResourceReference(Border.BackgroundProperty, "Border");
            return sep;
        }

        void SetPage(StackPanel content, bool keepScroll)
        {
            double y = right.Offset.Y;
            bool same = current == null && right.Content is StackPanel old && old.Tag as string == page;
            current = null;
            content.Tag = page;
            right.Content = content;
            if (keepScroll && same) Dispatcher.UIThread.Post(() => right.Offset = new Vector(0, y), DispatcherPriority.Loaded);
            else right.Offset = new Vector(0, 0);
            RenderNav();
            RenderList();
        }

        void Flash(StackPanel into)
        {
            if (flash == null) return;
            into.Children.Add(Ui.Banner("Info", Ui.Text(flash, 13, "OkText")));
            flash = null;
        }

        // ---------- out of sync ----------

        void ShowSync()
        {
            var p = Page(
                Ui.Text("Out of sync", 24, "Text", FontWeights.SemiBold),
                Ui.Text("Chats in two or more sidebars whose copies have drifted apart: one account used it since the others last caught up. Sync brings the copies behind up to the newest one. Tick Keep in sync automatically and DandyPicker does that itself, as soon as the profiles behind are closed.", 13.5, "Muted"));
            Flash(p);
            if (!loaded) p.Children.Add(Ui.Text("Reading sessions...", 13, "Muted"));
            else if (outOfSync.Count == 0) p.Children.Add(Card("All in step", Ui.Text("Every chat that's in more than one sidebar matches in all of them.", 13, "Sub")));
            else
            {
                var rows = new List<Control>();
                foreach (var s in outOfSync)
                {
                    if (rows.Count > 0) rows.Add(Separator());
                    rows.Add(SyncRow(s));
                }
                p.Children.Add(Card(outOfSync.Count + (outOfSync.Count == 1 ? " chat" : " chats") + " out of sync", rows.ToArray()));
            }
            var log = host.AutoSyncLog;
            if (log.Count > 0)
                p.Children.Add(Card("Kept in sync automatically", Ui.Stack(4, log.Take(12).Select(l => (Control)Ui.Text(l, 13, "Sub")).ToArray())));
            SetPage(p, true);
        }

        Control SyncRow(SyncStatus s)
        {
            var info = SessionOf(s.AppSessionId);
            Control title;
            if (info != null)
            {
                var link = Ui.Btn(s.Title, delegate { ShowSession(info.Path); }, "BtnLink");
                link.FontSize = 15; link.FontWeight = FontWeights.SemiBold; link.Padding = new Thickness(0);
                link.HorizontalAlignment = HorizontalAlignment.Left;
                link.Tip("Open this chat");
                title = link;
            }
            else title = Ui.Text(s.Title, 15, "Text", FontWeights.SemiBold);

            var closed = s.Behind.Except(s.Waiting).ToList();
            string where = (s.OneWay ? "One way from " : "Newest in ") + s.From + " · behind in " + string.Join(", ", s.Behind) + (info != null && info.Cwd.Length > 0 ? " · " + FolderName(info.Cwd) : "");
            var lines = Ui.Stack(3, title, Ui.Text(where, 12.5, "Muted"));
            if (s.Waiting.Count > 0)
            {
                var wait = Ui.Text((s.Auto ? "Waiting for " : "Can't sync while open: ") + string.Join(" and ", s.Waiting) + (s.Auto ? " to close." : "."), 12.5, "WarnText");
                wait.VerticalAlignment = VerticalAlignment.Center;
                var closeRow = Ui.Row(4, wait);
                foreach (var w in s.Waiting)
                {
                    string n = w;
                    var c = Ui.Btn("Close " + n, async delegate { await CloseProfile(n); }, "BtnLink");
                    c.Height = 24; c.VerticalAlignment = VerticalAlignment.Center;
                    closeRow.Children.Add(c);
                }
                lines.Children.Add(closeRow);
            }
            lines.Children.Add(AutoBox(s.AppSessionId, ShowSync));

            var sync = Ui.Btn("Sync now", delegate
            {
                Act(() => Sessions.Sync(s.AppSessionId), r =>
                {
                    var t = (Tuple<List<string>, List<string>, string>)r;
                    return t.Item1.Count > 0 ? "Updated " + string.Join(", ", t.Item1) + "." : "Nothing to update.";
                }, null);
            }, "BtnPrimary");
            if (closed.Count == 0) { sync.IsEnabled = false; ToolTip.SetShowOnDisabled(sync, true); sync.Tip("Every profile behind is open. Close one to sync it."); }
            sync.VerticalAlignment = VerticalAlignment.Top;
            var dock = new DockPanel();
            DockPanel.SetDock(sync, Dock.Right);
            dock.Children.Add(sync);
            dock.Children.Add(lines);
            return dock;
        }

        // ---------- recently deleted ----------

        void ShowDeleted()
        {
            int days = 30;
            try { days = Keep.Days; } catch { }
            var p = Page(
                Ui.Text("Recently deleted", 24, "Text", FontWeights.SemiBold),
                Ui.Text("Chats deleted in Claude, kept so you can put them back. DandyPicker can't stop a delete, so it keeps a copy of every chat's sidebar record and a hard link to its transcript ahead of time (a hard link takes no extra space), and notices the delete afterwards. Restoring puts the chat back in the sidebar it was deleted from; the profile has to be closed.", 13.5, "Muted"));
            Flash(p);

            var keepFor = new ComboBox { MinWidth = 150 };
            keepFor.ItemsSource = Keep.DayChoices.Select(d => d == 0 ? "Off" : d + " days").ToList();
            keepFor.SelectedIndex = Math.Max(0, Array.IndexOf(Keep.DayChoices, days));
            keepFor.SelectionChanged += async delegate
            {
                int want = Keep.DayChoices[Math.Max(0, keepFor.SelectedIndex)];
                if (want == days) return;
                if (want == 0 && deleted.Count > 0 && !Dialogs.Ask(Owner, "Stop keeping deleted chats?", "The " + deleted.Count + " chat(s) in Recently deleted are let go and can't be restored after this.", "Turn off", "Cancel", false))
                {
                    keepFor.SelectedIndex = Array.IndexOf(Keep.DayChoices, days);
                    return;
                }
                await Task.Run(() => { Keep.SetDays(want); Keep.Scan(); });
                deleted = Keep.List();
                ShowDeleted();
            };
            var keepRow = Ui.Row(10, Ui.Text("Keep deleted chats for", 13, "Sub"), keepFor);
            keepRow.Children[0].VerticalAlignment = VerticalAlignment.Center;
            p.Children.Add(keepRow);
            if (days > 0) p.Children.Add(Ui.Text("Their transcripts still take up disk space until then. Chats made and deleted while DandyPicker wasn't running can't be kept.", 12.5, "Faint"));

            if (days == 0) p.Children.Add(Card("Off", Ui.Text("Deleted chats aren't kept. Pick a number of days to start.", 13, "Sub")));
            else if (deleted.Count == 0) p.Children.Add(Card("Nothing deleted", Ui.Text("Chats you delete in Claude from now on show up here for " + days + " days.", 13, "Sub")));
            else
            {
                var rows = new List<Control>();
                foreach (var d in deleted)
                {
                    if (rows.Count > 0) rows.Add(Separator());
                    rows.Add(DeletedRow(d));
                }
                p.Children.Add(Card(deleted.Count + (deleted.Count == 1 ? " chat" : " chats"), rows.ToArray()));
            }
            SetPage(p, true);
        }

        // The Recently deleted entries for the chat whose transcript this is.
        List<DeletedChat> DeletedOf(string path)
        {
            string id = System.IO.Path.GetFileNameWithoutExtension(path);
            return deleted.Where(d => d.Transcripts.Contains(id, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        // Puts a deleted chat back, then shows 'path' (null: stay on the list).
        Button RestoreBtn(DeletedChat d, string path)
        {
            var b = Ui.IconBtn("restore", "Restore", null, "BtnPrimary");
            b.Click += delegate
            {
                Act(() => Keep.Restore(d.Key), "Restored “" + d.Title + "” to " + d.Profile + ". It's back in the sidebar next time " + d.Profile + " opens.", path);
            };
            return b;
        }

        Control DeletedRow(DeletedChat d)
        {
            int left = (int)Math.Ceiling((d.Expires - DateTime.Now).TotalDays);
            string meta = "Deleted from " + d.Profile + " · " + d.DeletedAt.ToString("yyyy-MM-dd HH:mm") + " · " + (left <= 1 ? "goes today" : left + " days left") +
                (d.Cwd.Length > 0 ? " · " + FolderName(d.Cwd) : "");
            var lines = Ui.Stack(3, Ui.Text(d.Title, 15, "Text", FontWeights.SemiBold), Ui.Text(meta, 12.5, "Muted"));
            if (d.TranscriptPath == null) lines.Children.Add(Ui.Text("Its transcript wasn't kept (it was gone before DandyPicker saw it), so only the sidebar entry comes back.", 12.5, "WarnText"));

            var restore = RestoreBtn(d, null);
            string key = d.Key;
            var read = Ui.Btn("Read", delegate { ShowSession(d.TranscriptPath); });
            read.IsEnabled = d.TranscriptPath != null;
            var forget = Ui.Btn("Delete now", delegate
            {
                if (!Dialogs.Ask(Owner, "Delete “" + d.Title + "” for good?", "DandyPicker lets go of its kept copies now. This can't be undone.", "Delete", "Cancel", false)) return;
                Act(() => Keep.Forget(key), "Let go of “" + d.Title + "”.", null);
            });
            var buttons = Ui.Row(8, read, forget, NeedsClosed(restore, d.Profile));
            buttons.VerticalAlignment = VerticalAlignment.Top;
            var dock = new DockPanel();
            DockPanel.SetDock(buttons, Dock.Right);
            dock.Children.Add(buttons);
            dock.Children.Add(lines);
            return dock;
        }

        // ---------- regular claude.ai chats, from a data export ----------

        void ShowWeb()
        {
            if (webChat != null) { ShowWebChat(webChat); return; }
            var p = Page(
                Ui.Text("claude.ai chats", 24, "Text", FontWeights.SemiBold),
                Ui.Text("Regular chats live on claude.ai under the account that made them, not on this PC, so they can't be synced like Claude Code chats. You can carry one over instead: DandyPicker reads the account's data export and writes the conversation as a note to paste into a new chat on another account. It's a one-time copy, and the original isn't touched.", 13.5, "Muted"));
            var msg = Ui.Text("", 13, "ErrText"); msg.IsVisible = false;
            Button add = null;
            add = Ui.IconBtn("folder", "Choose export...", async delegate
            {
                var top = TopLevel.GetTopLevel(this);
                if (top == null) return;
                var got = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
                {
                    Title = "claude.ai data export",
                    FileTypeFilter = new[] { new Avalonia.Platform.Storage.FilePickerFileType("claude.ai export (.zip or conversations.json)") { Patterns = new[] { "*.zip", "*.json" } } },
                });
                string file = got.Count > 0 ? Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(got[0]) : null;
                if (file == null) return;
                add.IsEnabled = false; msg.IsVisible = false;
                try
                {
                    var e = await Task.Run(() => WebChats.Add(file));
                    exports = (exports ?? new List<WebExport>()).Where(x => !string.Equals(x.Path, file, StringComparison.OrdinalIgnoreCase)).Concat(new[] { e }).ToList();
                    webChats = WebChats.Chats(exports);
                    if (current == null && page == "web" && webChat == null) ShowWeb();
                }
                catch (Exception e) { msg.Text = "Couldn't read it: " + e.Message; msg.IsVisible = true; }
                add.IsEnabled = true;
            }, "BtnPrimary");
            add.HorizontalAlignment = HorizontalAlignment.Left;
            p.Children.Add(Card("Add an export",
                Ui.Text("1.  In the account the chat is in, open Settings > Privacy on claude.ai or in Claude's own app and click Export data.\n2.  Claude emails a download link. It expires after about a day, so download the .zip soon.\n3.  Choose the .zip here (or its conversations.json, if it's unzipped).", 13, "Sub"),
                add, msg,
                Ui.Text("It holds all of that account's chats. DandyPicker reads it where it is and only remembers where that is; nothing is uploaded.", 12.5, "Muted")));

            if (exports == null)
            {
                p.Children.Add(Ui.Text("Reading your exports...", 13, "Muted"));
                SetPage(p, false);
                LoadWeb();
                return;
            }
            if (exports.Count > 0)
            {
                var rows = new List<Control>();
                foreach (var e in exports)
                {
                    if (rows.Count > 0) rows.Add(Separator());
                    string file = e.Path;
                    var forget = Ui.Btn("Remove", delegate
                    {
                        WebChats.Remove(file);
                        exports = exports.Where(x => x.Path != file).ToList();
                        webChats = WebChats.Chats(exports);
                        ShowWeb();
                    });
                    forget.Tip("Takes it off this list. The file itself stays.");
                    forget.VerticalAlignment = VerticalAlignment.Top;
                    var dock = new DockPanel();
                    DockPanel.SetDock(forget, Dock.Right);
                    dock.Children.Add(forget);
                    dock.Children.Add(Ui.Stack(2, Ui.Text(System.IO.Path.GetFileName(file), 14, "Text", FontWeights.SemiBold), Ui.Text(file, 12, "Faint"),
                        e.Error != null ? Ui.Text(e.Error, 12.5, "ErrText") : Ui.Text(e.Chats.Count + (e.Chats.Count == 1 ? " chat" : " chats") + " · " + string.Join(", ", e.Chats.Select(WebChats.AccountOf).Distinct()), 12.5, "Muted")));
                    rows.Add(dock);
                }
                p.Children.Add(Card("Exports", rows.ToArray()));
            }
            if (webChats.Count > 0)
            {
                var hits = Ui.Stack(0);
                var found = Ui.Text("", 12, "Faint");
                var box = new TextBox { Text = webQuery, PlaceholderText = "Search titles and messages..." };
                Action draw = () =>
                {
                    string q = webQuery.Trim().ToLowerInvariant();
                    var m = webChats.Where(c => q.Length == 0 || c.Search.Contains(q)).ToList();
                    found.Text = (m.Count == webChats.Count ? "" : m.Count + " of ") + webChats.Count + (webChats.Count == 1 ? " chat" : " chats") + (m.Count > 100 ? ", the newest 100 shown. Search to narrow the list." : "");
                    hits.Children.Clear();
                    foreach (var c in m.Take(100))
                    {
                        var chat = c;
                        var body = Ui.Stack(3, Ui.Text(c.Title, 14, "Text", FontWeights.SemiBold),
                            Ui.Text(c.Updated.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + " · " + WebChats.AccountOf(c) + " · " + (c.Prompts + c.Replies) + " messages", 12, "Muted"));
                        body.Margin = new Thickness(0, 7);
                        var b = new Button { Theme = Ui.Theme("Row"), Content = body };
                        b.Click += delegate { webChat = chat; ShowWeb(); };
                        hits.Children.Add(b);
                    }
                };
                box.TextChanged += delegate { webQuery = box.Text ?? ""; draw(); };
                draw();
                p.Children.Add(Card("Chats", box, found, hits));
            }
            SetPage(p, false);
        }

        async void LoadWeb()
        {
            var got = await Task.Run(() => { try { return WebChats.LoadAll(); } catch { return new List<WebExport>(); } });
            if (exports == null) { exports = got; webChats = WebChats.Chats(got); }
            if (current == null && page == "web" && webChat == null) ShowWeb();
        }

        void ShowWebChat(WebChat c)
        {
            var back = Ui.Btn("‹  All claude.ai chats", delegate { webChat = null; ShowWeb(); }, "BtnLink");
            back.HorizontalAlignment = HorizontalAlignment.Left; back.Padding = new Thickness(0);
            SetPage(Page(back,
                Ui.Text(c.Title, 24, "Text", FontWeights.SemiBold),
                Card("Origin", Facts("Account / profile", WebChats.AccountOf(c), "Active", c.Created.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + "  →  " + c.Updated.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                    "Messages", c.Prompts + " from you, " + c.Replies + " from Claude" + (c.LeftOut > 0 ? " (" + c.LeftOut + " older version" + (c.LeftOut > 1 ? "s" : "") + ", edited or retried, left out)" : ""))),
                WebCarryCard(c),
                Conversation(new SessionDetail { Items = c.Items })), false);
        }

        Control WebCarryCard(WebChat c)
        {
            var result = Ui.Stack(8);
            Button plain = null, ai = null;
            Func<bool, Task> go = async withAi =>
            {
                plain.IsEnabled = ai.IsEnabled = false;
                result.Children.Clear();
                result.Children.Add(Ui.Text(withAi ? "Writing the note and asking Claude for a summary (can take a minute)..." : "Writing the note...", 13, "Muted"));
                Handoff h = null; string err = null;
                try { h = await Task.Run(() => WebChats.MakeNote(c, withAi)); } catch (Exception e) { err = e.Message; }
                plain.IsEnabled = ai.IsEnabled = true;
                result.Children.Clear();
                if (err != null) { result.Children.Add(Ui.Banner("Err", Ui.Text("Couldn't make the note: " + err, 13, "ErrText"))); return; }
                var saved = new SelectableTextBlock { Text = "Note saved: " + h.File, FontSize = 13, TextWrapping = TextWrapping.Wrap };
                saved.SetResourceReference(SelectableTextBlock.ForegroundProperty, "OkText");
                var copied = Ui.Text("", 13, "OkText"); copied.VerticalAlignment = VerticalAlignment.Center;
                var copy = Ui.Btn("Copy note", async delegate { try { await Clipboard_.SetTextAsync(h.Prompt); copied.Text = "Copied."; } catch { copied.Text = "Couldn't copy."; } }, "BtnPrimary");
                result.Children.Add(saved);
                result.Children.Add(Ui.Row(8, copy, Ui.Btn("Show note file", delegate { Reveal(h.File); }), copied));
                result.Children.Add(Ui.Text("1.  In DandyPicker, open the profile you're moving to and start a new chat.\n2.  Paste the note and send it, or drag the note file in if it's long.\n3.  Attach any files or images you uploaded to the old chat again: exports don't include them.", 13, "Sub"));
            };
            plain = Ui.Btn("Make note", async delegate { await go(false); }, "BtnPrimary");
            ai = Ui.Btn("Make note + AI summary", async delegate { await go(true); });
            ai.Tip("Sends the conversation to Claude with `claude -p`, using your Claude Code CLI sign-in (uses a little of its plan).");
            return Card("Carry over to another account",
                Ui.Text("Writes the conversation as a note to " + Sessions.HandoffsDir + ", ready to paste into a new chat. A very long one keeps the start and the most recent messages.", 13, "Muted"),
                Ui.Row(8, plain, ai), result);
        }

        // ---------- linked folders ----------

        void ShowLinks()
        {
            var p = Page(
                Ui.Text("Linked folders", 24, "Text", FontWeights.SemiBold),
                Ui.Text("Link a project folder to two or more profiles. When you click Sync, every chat from that folder shows up in all the linked sidebars, copies that have fallen behind catch up with the most recently used one, nesting comes along and same-named groups are filled in. A one-way link only sends one profile's chats and changes to the others. Nothing happens on its own: it only syncs when you click.", 13.5, "Muted"));
            var links = Sessions.Links();
            var yours = new List<Control>();
            if (links.Count == 0) yours.Add(Ui.Text("No folders linked yet. Add one below.", 13, "Muted"));
            for (int i = 0; i < links.Count; i++)
            {
                if (i > 0) yours.Add(Separator());
                yours.Add(LinkRow(links[i]));
            }
            p.Children.Add(Card("Your links", yours.ToArray()));
            p.Children.Add(AddLinkCard());
            p.Children.Add(Card("Good to know", Ui.Text(
                "•  Profiles that are open are skipped, never written to. Close a profile first (click its pill above, or its ⋯ menu), then sync.\n" +
                "•  Use a chat in one account at a time. Two accounts writing to the same chat at once can corrupt it.\n" +
                "•  Sync after you've worked in one account and before you switch to the other.\n" +
                "•  One way: the source profile's sidebar is never changed, chats that are only in the other profiles stay there, and a copy used more recently than the source's is left alone. It's about sidebar entries: the messages are one file every profile reads.\n" +
                "•  Nesting comes along: each chat sits under its nearest parent that's also in that sidebar. If the parent isn't there yet, it shows at the top level until a later sync brings it.\n" +
                "•  Groups are matched by name. A chat grouped in one profile and ungrouped in another goes into the same-named group there (made if needed). Sync never ungroups or moves a chat that's already in a group.\n" +
                "•  Permission modes, folder trust and connectors aren't copied; each account keeps its own. Pins aren't carried over.\n" +
                "•  Every record or settings file changed is backed up to " + System.IO.Path.Combine(Sessions.ShareDir, "backups") + " first.", 13, "Sub")));
            SetPage(p, false);
        }

        Control LinkRow(LinkInfo l)
        {
            var planBox = Ui.Stack(8);
            var info = Ui.Stack(2,
                Ui.Text(FolderName(l.Folder), 16, "Text", FontWeights.SemiBold),
                Ui.Text(l.Folder, 12, "Faint"),
                Ui.Text("Profiles: " + (l.From == null ? string.Join(" ⇄ ", l.Profiles) : l.From + " → " + string.Join(", ", l.Profiles.Where(x => x != l.From))) + " · last synced " + (l.LastSync ?? "never"), 12.5, "Muted"));
            var preview = Ui.Btn("Preview", delegate { Preview(l, planBox, false); });
            var sync = Ui.Btn("Sync...", delegate { Preview(l, planBox, true); }, "BtnPrimary");
            var unlink = Ui.Btn("Unlink", delegate
            {
                if (!Dialogs.Ask(Owner, "Unlink " + FolderName(l.Folder) + "?", "Chats already shared stay in each sidebar.", "Unlink", "Cancel", false)) return;
                Sessions.RemoveLink(l.Folder);
                ShowLinks();
            });
            var buttons = Ui.Row(8, preview, sync, unlink);
            buttons.VerticalAlignment = VerticalAlignment.Top;
            var top = new DockPanel();
            DockPanel.SetDock(buttons, Dock.Right);
            top.Children.Add(buttons);
            top.Children.Add(info);
            var way = WayBox(l.Profiles, l.From, async from =>
            {
                try { Sessions.SetLinkFrom(l.Folder, from); }
                catch (Exception e) { Dialogs.Info(Owner, "That didn't work", e.Message); }
                ShowLinks();
                await RefreshQuiet();
            });
            return Ui.Stack(10, top, Labeled("Direction", way), planBox);
        }

        async void Preview(LinkInfo l, StackPanel box, bool offerSync)
        {
            box.Children.Clear();
            box.Children.Add(Ui.Text("Working out what would change...", 13, "Muted"));
            LinkPlan p;
            try { p = await Task.Run(() => Sessions.PlanLink(l.Folder)); }
            catch (Exception e) { box.Children.Clear(); box.Children.Add(Ui.Banner("Err", Ui.Text(e.Message, 13, "ErrText"))); return; }
            box.Children.Clear();
            var inner = Ui.Stack(6);
            if (p.Running.Count > 0)
            {
                var closeButtons = p.Running.Select(n => (Control)Ui.Btn("Close " + n, async delegate { await CloseProfile(n); Preview(l, box, offerSync); })).ToArray();
                inner.Children.Add(Ui.Banner("Warn", Ui.Text(string.Join(" and ", p.Running) + (p.Running.Count > 1 ? " are" : " is") + " open, so " +
                    (p.Running.Count > 1 ? "they" : "it") + " will be skipped. Close " + (p.Running.Count > 1 ? "them" : "it") + " to include " + (p.Running.Count > 1 ? "them" : "it") + ".", 13, "WarnText"), closeButtons));
            }
            Section(inner, "Add to sidebar", p.Add, a => a.Title + " → " + a.Profile + " (from " + a.From + ")" + (a.NestTitle != null ? ", nested under “" + a.NestTitle + "”" : ", top level"), "Nothing to add.");
            Section(inner, "Bring up to date", p.Update, a => a.Title + " → " + a.Profile + " (from " + a.From + ")", "Nothing behind.");
            if (p.Group.Count > 0) Section(inner, "Put in groups", p.Group, a => a.Title + " → “" + a.Group + "” in " + a.Profile + (a.Create ? " (new group)" : ""), null);
            if (p.Renest.Count > 0) Section(inner, "Fix nesting", p.Renest, a => a.Title + " → " + a.Profile + (a.NestTitle != null ? ", under “" + a.NestTitle + "”" : ", top level"), null);
            if (p.Skipped.Count > 0) Section(inner, "Skipped", p.Skipped, a => a.Title + " → " + a.Profile + " — " + a.Why, null);
            inner.Children.Add(Ui.Text(p.InStep + " shared chat(s) already in step.", 12.5, "Muted"));
            if (p.Changes > 0)
            {
                var go = Ui.Btn("Sync now (" + p.Changes + " change" + (p.Changes > 1 ? "s" : "") + ")", null, "BtnPrimary");
                go.HorizontalAlignment = HorizontalAlignment.Left;
                go.Click += async delegate
                {
                    go.IsEnabled = false; go.Content = "Syncing...";
                    LinkResult r = null; string err = null;
                    try { r = await Task.Run(() => Sessions.SyncLink(l.Folder)); } catch (Exception e) { err = e.Message; }
                    box.Children.Clear();
                    var done = Ui.Stack(6);
                    if (err != null) done.Children.Add(Ui.Banner("Err", Ui.Text(err, 13, "ErrText")));
                    else
                    {
                        string s = "Done: " + r.Added.Count + " added, " + r.Updated.Count + " brought up to date";
                        if (r.Renested.Count > 0) s += ", " + r.Renested.Count + " re-nested";
                        if (r.Grouped.Count > 0) s += ", " + r.Grouped.Count + " put in groups" + (r.GroupsMade.Count > 0 ? " (new: " + string.Join(", ", r.GroupsMade) + ")" : "");
                        s += "." + (r.Added.Count > 0 ? " Open the other profile and they're in its sidebar." : "");
                        done.Children.Add(Ui.Banner("Info", Ui.Text(s, 13, "OkText")));
                        if (r.Failed.Count > 0) Section(done, "Didn't work", r.Failed, a => a.Title + " — " + a.Why, null);
                        if (r.Skipped.Count > 0) Section(done, "Skipped", r.Skipped, a => a.Title + " → " + a.Profile + " — " + a.Why, null);
                    }
                    box.Children.Add(Ui.Panel(done, 14, "Bg", "Border", 10));
                    await RefreshQuiet();
                };
                inner.Children.Add(go);
                if (offerSync) Dispatcher.UIThread.Post(() => go.BringIntoView(), DispatcherPriority.Loaded);
            }
            box.Children.Add(Ui.Panel(inner, 14, "Bg", "Border", 10));
        }

        // Re-reads the sessions without redrawing the page on the right (so a sync result stays).
        async Task RefreshQuiet()
        {
            try
            {
                await Task.Run(() => { Sessions.Invalidate(); running = Sessions.RunningState(true); all = Sessions.List(); outOfSync = Sessions.OutOfSync(false); });
            }
            catch { }
            RenderProfiles();
            RenderNav();
            RenderList();
        }

        static void Section(StackPanel into, string heading, List<PlanItem> items, Func<PlanItem, string> line, string empty)
        {
            var h = Ui.Text(heading.ToUpperInvariant() + ": " + items.Count, 11.5, "WarnText", FontWeights.SemiBold);
            h.LetterSpacing = 0.6;
            h.Margin = new Thickness(0, 6, 0, 0);
            into.Children.Add(h);
            if (items.Count == 0) { if (empty != null) into.Children.Add(Ui.Text(empty, 13, "Muted")); return; }
            foreach (var it in items) into.Children.Add(Ui.Text("•  " + line(it), 13, "Sub"));
        }

        // The folder box: type or paste a path (it wraps, the box keeps its width), pick from the
        // project folders that match, or browse. 'changed' runs as the text changes.
        TextBox FolderBox(List<string> folders, Action changed, out Control whole)
        {
            var box = new TextBox { PlaceholderText = "Type or paste a folder path, or pick one below", TextWrapping = TextWrapping.Wrap, AcceptsReturn = false, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 38 };
            Avalonia.Automation.AutomationProperties.SetName(box, "Folder to link");
            var matches = new StackPanel();
            var scroll = new ScrollViewer { Content = matches, MaxHeight = 260, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            var card = Ui.Panel(scroll, 4, "Panel", "Line", 10);
            card.SetValue(Avalonia.Controls.Documents.TextElement.FontFamilyProperty, Ui.UiFont);   // a popup doesn't get the window's
            card.BoxShadow = Ui.Shadow();
            var popup = new Popup { PlacementTarget = box, Placement = PlacementMode.BottomEdgeAlignedLeft, VerticalOffset = 4, Child = card };
            bool picking = false;
            Action fill = () =>
            {
                string q = (box.Text ?? "").Trim().Trim('"');
                // The whole list when it's empty or a folder has been picked, else what matches.
                var hits = q.Length == 0 || folders.Contains(q, StringComparer.OrdinalIgnoreCase) ? folders
                    : folders.Where(f => f.Contains(q, StringComparison.OrdinalIgnoreCase)).OrderBy(f => FolderName(f).StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
                matches.Children.Clear();
                foreach (var f in hits.Take(60))
                {
                    string folder = f;
                    var path = Ui.Text(f, 12, "Muted");
                    var row = Ui.Stack(1, Ui.Text(FolderName(f), 13.5, "Text", FontWeights.SemiBold), path);
                    row.Margin = new Thickness(0, 5);
                    var b = new Button { Theme = Ui.Theme("Row"), Content = row };
                    b.Click += delegate { picking = true; box.Text = folder; picking = false; popup.IsOpen = false; box.Focus(); box.CaretIndex = folder.Length; };
                    matches.Children.Add(b);
                }
                if (hits.Count > 60) matches.Children.Add(Pad(Ui.Text((hits.Count - 60) + " more. Keep typing to narrow the list.", 12, "Faint")));
                card.Width = box.Bounds.Width;
                popup.IsOpen = hits.Count > 0 && box.Bounds.Width > 0;
            };
            box.TextChanged += delegate { changed(); if (!picking && box.IsFocused) fill(); };
            box.PointerReleased += delegate { if (!popup.IsOpen) fill(); };
            box.SizeChanged += delegate { card.Width = box.Bounds.Width; };
            // Close once focus is in neither the box nor the list (after the click that moved it).
            EventHandler<Avalonia.Interactivity.RoutedEventArgs> left = delegate { Dispatcher.UIThread.Post(() => { if (!box.IsFocused && !card.IsKeyboardFocusWithin) popup.IsOpen = false; }, DispatcherPriority.Background); };
            box.AddHandler(LostFocusEvent, left);
            card.AddHandler(LostFocusEvent, left);
            box.AddHandler(KeyDownEvent, (s, e) =>
            {
                if (e.Key == Key.Escape && popup.IsOpen) { popup.IsOpen = false; e.Handled = true; }
                if (e.Key == Key.Down)
                {
                    if (!popup.IsOpen) fill();
                    if (popup.IsOpen) { matches.Children.OfType<Button>().FirstOrDefault()?.Focus(NavigationMethod.Directional); e.Handled = true; }
                }
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            card.KeyDown += (s, e) =>
            {
                var rows = matches.Children.OfType<Button>().ToList();
                int at = rows.FindIndex(r => r.IsFocused);
                if (e.Key == Key.Escape) { popup.IsOpen = false; box.Focus(); e.Handled = true; }
                else if (e.Key == Key.Down && at + 1 < rows.Count) { rows[at + 1].Focus(NavigationMethod.Directional); e.Handled = true; }
                else if (e.Key == Key.Up) { if (at > 0) rows[at - 1].Focus(NavigationMethod.Directional); else box.Focus(); e.Handled = true; }
            };
            var browse = Ui.IconBtn("folder", "Browse...", async delegate
            {
                var top = TopLevel.GetTopLevel(this);
                if (top == null) return;
                var got = await top.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = "Folder to link" });
                string p = got.Count > 0 ? Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(got[0]) : null;
                if (p != null) { picking = true; box.Text = p; picking = false; }
            });
            browse.VerticalAlignment = VerticalAlignment.Top;
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto") };
            Grid.SetColumn(browse, 2);
            grid.Children.Add(box); grid.Children.Add(browse); grid.Children.Add(popup);
            whole = grid;
            return box;
        }

        // "Both ways" or one way from one of 'names'. 'from' is null for both ways.
        ComboBox WayBox(List<string> names, string from, Action<string> picked)
        {
            var box = new ComboBox { MinWidth = 260 };
            box.ItemsSource = new[] { "Both ways: the copy used last wins" }.Concat(names.Select(n => OneWayText(n, names))).ToList();
            box.SelectedIndex = from == null ? 0 : names.IndexOf(from) + 1;
            box.SelectionChanged += delegate { if (box.SelectedIndex >= 0) picked(box.SelectedIndex == 0 ? null : names[box.SelectedIndex - 1]); };
            Avalonia.Automation.AutomationProperties.SetName(box, "Sync direction");
            return box;
        }

        static string OneWayText(string from, IEnumerable<string> names)
        {
            return "One way: " + from + " → " + string.Join(", ", names.Where(n => n != from));
        }

        static Control Labeled(string label, Control c)
        {
            var t = Ui.Text(label, 13, "Sub");
            t.VerticalAlignment = VerticalAlignment.Center;
            return Ui.Row(10, t, c);
        }

        Control AddLinkCard()
        {
            var folders = all.Select(s => s.Cwd).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(FolderName, StringComparer.OrdinalIgnoreCase).ToList();
            var hint = Ui.Text("", 12.5, "Muted");
            var msg = Ui.Text("", 13, "ErrText");
            msg.IsVisible = false;
            TextBox box = null;
            Action changed = () =>
            {
                msg.IsVisible = false;
                hint.Text = "Chats in its subfolders and worktrees are included.";
                if (string.IsNullOrWhiteSpace(box?.Text)) return;
                try
                {
                    string f = Sessions.ResolveFolder(box.Text, folders);
                    int n = all.Count(s => Sessions.InFolder(s.Cwd, f));
                    hint.Text = (n == 1 ? "1 chat" : n + " chats") + " there, counting subfolders and worktrees.";
                }
                catch { }   // still typing; Link folder says what's wrong
            };
            Control pick;
            box = FolderBox(folders, changed, out pick);
            box.IsEnabled = loaded;
            string chosen = project.SelectedIndex > 0 && project.SelectedIndex <= projects.Count ? projects[project.SelectedIndex - 1] : null;
            if (chosen != null && folders.Contains(chosen, StringComparer.OrdinalIgnoreCase)) box.Text = chosen;
            changed();

            var boxes = profiles.Select(p => new CheckBox { Content = p.Name + " (account " + p.Account + ")", IsChecked = true, Tag = p.Name }).ToList();
            var checks = new WrapPanel { ItemSpacing = 18 };
            foreach (var b in boxes) checks.Children.Add(b);
            string from = null;
            var way = new ContentControl();
            Action ways = () =>
            {
                var names = boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();
                if (from != null && !names.Contains(from)) from = null;
                way.Content = WayBox(names, from, f => from = f);
            };
            foreach (var b in boxes) b.IsCheckedChanged += delegate { ways(); };
            ways();
            var link = Ui.Btn("Link folder", delegate
            {
                try
                {
                    Sessions.AddLink(Sessions.ResolveFolder(box.Text, folders), boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList(), from);
                    _ = RefreshQuiet();   // a one-way link changes what counts as out of sync
                    ShowLinks();
                }
                catch (Exception e) { msg.Text = e.Message; msg.IsVisible = true; }
            }, "BtnPrimary");
            link.HorizontalAlignment = HorizontalAlignment.Left;
            return Card("Link a folder", pick, hint, checks, Labeled("Direction", way), msg, link);
        }
    }
}
