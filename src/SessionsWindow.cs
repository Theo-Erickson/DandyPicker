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
    // Sessions: every Claude Code chat on this PC from every profile. Read one, share it into
    // another profile's sidebar, link a project folder so its chats sync by hand, or write a
    // handoff note. The work happens in Sessions.cs; this is the window.
    class SessionsWindow : Window
    {
        static SessionsWindow open;

        // Opens the window, or brings it forward; 'profile' narrows the list to one profile.
        public static void Show(Window owner, string profile = null)
        {
            if (open == null) { open = new SessionsWindow(); open.Closed += delegate { open = null; }; open.Show(); }
            else open.Activate();
            if (profile != null) open.FilterProfile(profile);
        }

        List<SessionInfo> all = new List<SessionInfo>();
        List<SessionProfile> profiles = new List<SessionProfile>();
        Sessions.Running running = new Sessions.Running();
        string current;           // path of the session on the right, or null for Linked folders
        string flash;             // a result to show once at the top of the Sidebars card
        bool loaded;

        readonly TextBox search;
        readonly ComboBox project, profile;
        readonly CheckBox archived, onlyShared;
        readonly StackPanel list, profileBar;
        readonly ScrollViewer right;
        readonly TextBlock count;
        List<string> projects = new List<string>();

        SessionsWindow()
        {
            Title = "Sessions · " + Program.Title;
            Width = 1240; Height = 860; MinWidth = 900; MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = Ui.UiFont;
            FontSize = 14;
            this.SetResourceReference(BackgroundProperty, "Bg");
            this.SetResourceReference(ForegroundProperty, "Text");
            UseLayoutRounding = true;
            try { Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://DandyPicker/dandelion.ico"))); } catch { }

            // ----- left: profiles, filters, the list -----
            var caption = Ui.Text("EVERY CLAUDE CODE CHAT ON THIS PC", 11.5, "Muted");
            caption.LetterSpacing = 1.6;
            var title = Ui.Text("Sessions", 28, "Text", FontWeights.SemiBold);
            profileBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var links = Ui.IconBtn("link", "Linked folders", ShowLinks, "Btn");
            links.HorizontalAlignment = HorizontalAlignment.Stretch;
            links.HorizontalContentAlignment = HorizontalAlignment.Center;

            search = new TextBox { PlaceholderText = "Search titles, first prompts, folders..." };
            search.TextChanged += delegate { RenderList(); };
            project = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "All projects" };
            profile = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "All profiles" };
            project.SelectionChanged += delegate { RenderList(); };
            profile.SelectionChanged += delegate { RenderList(); };
            archived = new CheckBox { Content = "Show archived", FontSize = 12.5 };
            onlyShared = new CheckBox { Content = "Only shared", FontSize = 12.5 };
            archived.IsCheckedChanged += delegate { RenderList(); };
            onlyShared.IsCheckedChanged += delegate { RenderList(); };
            var combos = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*") };
            Grid.SetColumn(profile, 2);
            combos.Children.Add(project); combos.Children.Add(profile);
            count = Ui.Text("", 12, "Faint");

            var filters = Ui.Stack(10, Ui.Stack(2, caption, title), profileBar, links, search, combos, Ui.Row(16, archived, onlyShared), count);
            filters.Margin = new Thickness(20, 22, 20, 12);

            list = new StackPanel { Margin = new Thickness(10, 0, 10, 16) };
            list.Children.Add(Ui.Text("Reading sessions... the first time can take a minute.", 13, "Muted"));
            var listScroll = new ScrollViewer { Content = list, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

            var left = new DockPanel();
            DockPanel.SetDock(filters, Dock.Top);
            left.Children.Add(filters);
            left.Children.Add(listScroll);
            var leftPanel = new Border { Child = left, Width = 380, BorderThickness = new Thickness(0, 0, 1, 0) };
            leftPanel.SetResourceReference(Border.BackgroundProperty, "Panel");
            leftPanel.SetResourceReference(Border.BorderBrushProperty, "Border");

            // ----- right: a session, or Linked folders -----
            right = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

            var root = new DockPanel();
            DockPanel.SetDock(leftPanel, Dock.Left);
            root.Children.Add(leftPanel);
            root.Children.Add(right);
            Content = root;

            KeyDown += (s, e) => { if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control) search.Focus(); };
            Opened += delegate { Load(); ShowLinks(); };
        }

        void FilterProfile(string name)
        {
            if (!loaded) { pendingProfile = name; return; }
            int i = profiles.FindIndex(p => p.Name == name);
            if (i >= 0) profile.SelectedIndex = i + 1;
        }
        string pendingProfile;

        // ---------- loading ----------

        async void Load()
        {
            await Task.Run(() => { profiles = Sessions.LoadProfiles(); running = Sessions.RunningState(true); });
            RenderProfiles();
            List<SessionInfo> got;
            try { got = await Task.Run(() => Sessions.List()); }
            catch (Exception e) { list.Children.Clear(); list.Children.Add(Ui.Text("Couldn't read the sessions: " + e.Message, 13, "ErrText")); return; }
            all = got;
            projects = all.Select(s => s.Cwd.Length > 0 ? s.Cwd : s.Project).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(FolderName, StringComparer.OrdinalIgnoreCase).ToList();
            project.ItemsSource = new[] { "All projects" }.Concat(projects.Select(FolderName)).ToList();
            project.SelectedIndex = 0;
            profile.ItemsSource = new[] { "All profiles" }.Concat(profiles.Select(p => p.Name)).Concat(new[] { "No sidebar record" }).ToList();
            profile.SelectedIndex = 0;
            loaded = true;
            if (pendingProfile != null) { FilterProfile(pendingProfile); pendingProfile = null; }
            RenderList();
            if (current == null) ShowLinks();   // the folder list needs the sessions
        }

        async Task Refresh()
        {
            try
            {
                var got = await Task.Run(() => { Sessions.Invalidate(); profiles = Sessions.LoadProfiles(); running = Sessions.RunningState(true); return Sessions.List(); });
                all = got;
            }
            catch { }
            RenderProfiles();
            RenderList();
        }

        void RenderProfiles()
        {
            profileBar.Children.Clear();
            foreach (var p in profiles)
            {
                bool on = running.Profiles.Contains(p.Name);
                var pill = Ui.Pill(p.Name + (on ? " open" : " closed"), on ? "RunBg" : "Border", on ? "OkText" : "Muted", on ? "DotOk" : null);
                pill.Tip("Account " + (p.Account.Length > 0 ? p.Account : "not signed in yet") + "\n" + p.Root);
                profileBar.Children.Add(pill);
            }
        }

        static string FolderName(string p)
        {
            var parts = (p ?? "").Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[parts.Length - 1] : "(unknown folder)";
        }

        static string Kb(long n) { return n > 1_000_000 ? (n / 1e6).ToString("0.0") + " MB" : Math.Round(n / 1e3) + " KB"; }

        // ---------- the list ----------

        void RenderList()
        {
            if (!loaded) return;
            string q = (search.Text ?? "").Trim().ToLowerInvariant();
            string proj = project.SelectedIndex > 0 ? projects[project.SelectedIndex - 1] : null;
            int pi = profile.SelectedIndex;
            string prof = pi > 0 && pi <= profiles.Count ? profiles[pi - 1].Name : null;
            bool none = pi == profiles.Count + 1;
            var rows = all.Where(s =>
                (proj == null || string.Equals(s.Cwd.Length > 0 ? s.Cwd : s.Project, proj, StringComparison.OrdinalIgnoreCase)) &&
                (prof == null || s.Profiles.Contains(prof)) && (!none || s.Profiles.Count == 0) &&
                (archived.IsChecked == true || !s.Archived) &&
                (onlyShared.IsChecked != true || s.Shared) &&
                (q.Length == 0 || (s.Title + " " + s.First + " " + s.Cwd).ToLowerInvariant().Contains(q))).ToList();

            list.Children.Clear();
            count.Text = rows.Count == all.Count ? all.Count + " sessions" : rows.Count + " of " + all.Count + " sessions";
            if (rows.Count == 0) { list.Children.Add(Pad(Ui.Text("No sessions match.", 13, "Muted"))); return; }
            const int max = 300;   // more than this is a search away
            foreach (var g in rows.Take(max).GroupBy(s => s.Cwd.Length > 0 ? s.Cwd : s.Project, StringComparer.OrdinalIgnoreCase))
            {
                var head = Ui.SectionTitle(FolderName(g.Key) + " · " + g.Count());
                head.Margin = new Thickness(10, 14, 10, 4);
                head.Tip(g.Key);
                list.Children.Add(head);
                foreach (var s in g) list.Children.Add(ListRow(s));
            }
            if (rows.Count > max) list.Children.Add(Pad(Ui.Text((rows.Count - max) + " more. Search or pick a project to narrow the list.", 12.5, "Faint")));
        }

        static Control Pad(Control c) { c.Margin = new Thickness(10, 10, 10, 0); return c; }

        Control ListRow(SessionInfo s)
        {
            var meta = new WrapPanel { ItemSpacing = 6, LineSpacing = 4 };
            meta.Children.Add(Ui.Text(s.Modified.ToString("yyyy-MM-dd HH:mm"), 12, "Faint"));
            foreach (var p in s.Profiles) meta.Children.Add(Ui.Pill(p, "WarnBg", "WarnText"));
            if (s.Shared) meta.Children.Add(Ui.Pill("shared", "InfoBg", "Link"));
            if (s.Archived) meta.Children.Add(Ui.Pill("archived", "Border", "Muted"));
            meta.Children.Add(Ui.Text(Kb(s.Size), 12, "Faint"));
            var body = Ui.Stack(4, Ui.Text(s.Title, 13.5, "Text", FontWeights.SemiBold), meta);
            body.Margin = new Thickness(0, 8, 0, 8);
            var b = new Button { Theme = Ui.Theme("Row"), Content = body };
            if (s.Path == current) b.SetResourceReference(Button.BackgroundProperty, "SelRow");
            b.Click += delegate { ShowSession(s.Path); };
            return b;
        }

        // ---------- one session ----------

        async void ShowSession(string path)
        {
            bool same = current == path;
            double keep = same ? right.Offset.Y : 0;
            current = path;
            RenderList();
            if (!same) right.Content = Page(Ui.Text("Reading the transcript...", 13, "Muted"));
            SessionDetail d;
            try { d = await Task.Run(() => Sessions.Read(path)); }
            catch (Exception e) { right.Content = Page(Ui.Text("Couldn't read it: " + e.Message, 13, "ErrText")); return; }
            if (current != path) return;
            var m = d.Meta;

            var origin = d.Records.Count > 0
                ? string.Join("; ", d.Records.Select(r => r.Profile + " (account " + r.Account + ")" + (r.Archived ? ", archived" : "")))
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

            var page = Page(
                Ui.Text(m.Title, 24, "Text", FontWeights.SemiBold),
                Card("Origin", originGrid),
                Card("Summary", summary),
                SidebarsCard(d, path),
                CarryCard(path),
                Conversation(d));
            right.Content = page;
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

        Control SidebarsCard(SessionDetail d, string path)
        {
            var body = new List<Control>();
            if (d.AppSessionId == null)
            {
                body.Add(Ui.Text("This session isn't in any profile's sidebar (it was started from a terminal, or its record was removed), so there's nothing to share. Make a handoff below instead.", 13, "Muted"));
                return Card("Sidebars", body.ToArray());
            }
            body.Add(Ui.Text("Every profile reads the same transcript, so sharing puts this exact chat in another profile's sidebar. Either account can then read it and carry on in it.", 13, "Muted"));
            if (flash != null) { body.Add(Ui.Banner("Info", Ui.Text(flash, 13, "OkText"))); flash = null; }
            if (d.OpenIn.Count > 0)
                body.Add(Ui.Banner("Warn", Ui.Text("Open right now in " + string.Join(" and ", d.OpenIn) + ". Don't open it in a second account at the same time: two accounts writing to one chat at once can corrupt it. Use one at a time, and sync after switching.", 13, "WarnText")));

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("180,*,Auto") };
            int row = 0;
            foreach (var p in profiles)
            {
                bool on = running.Profiles.Contains(p.Name);
                var rec = d.Records.FirstOrDefault(r => r.Profile == p.Name);
                bool added = d.Added.Contains(p.Name);
                string state; Button btn = null;
                string pn = p.Name;
                if (rec != null && added)
                {
                    state = "In sidebar (shared here by DandyPicker)";
                    btn = Ui.Btn("Remove from " + pn, delegate
                    {
                        if (!Dialogs.Ask(this, "Remove from " + pn + "?", "The chat itself stays, and so does every other sidebar that has it. A backup of " + pn + "'s record is kept.", "Remove", "Cancel", false)) return;
                        Act(() => Sessions.Unshare(d.AppSessionId, pn), "Removed from " + pn + ".", path);
                    });
                }
                else if (rec != null) state = "In sidebar (original)" + (rec.Archived ? ", archived" : "");
                else
                {
                    state = "Not in sidebar";
                    btn = Ui.Btn("Share to " + pn, delegate
                    {
                        Act(() => { var under = Sessions.Share(d.AppSessionId, pn); return under; },
                            r => "Shared to " + pn + ". Open " + pn + " and it's in the sidebar under " + FolderName(d.Meta.Cwd) + ".", path);
                    }, "BtnPrimary");
                }
                if (btn != null && on) { btn.IsEnabled = false; ToolTip.SetShowOnDisabled(btn, true); btn.Tip("Quit " + pn + " first: DandyPicker only changes a profile's sidebar while it's closed."); }
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var who = Ui.Stack(1, Ui.Text(pn, 14, "Text", FontWeights.SemiBold), Ui.Text("account " + p.Account + " · " + (on ? "open" : "closed"), 12, "Muted"));
                var st = Ui.Text(state, 13, "Sub"); st.VerticalAlignment = VerticalAlignment.Center;
                who.Margin = new Thickness(0, 8);
                Grid.SetRow(who, row); Grid.SetRow(st, row); Grid.SetColumn(st, 1);
                grid.Children.Add(who); grid.Children.Add(st);
                if (btn != null) { btn.VerticalAlignment = VerticalAlignment.Center; Grid.SetRow(btn, row); Grid.SetColumn(btn, 2); grid.Children.Add(btn); }
                row++;
            }
            body.Add(grid);
            if (d.Records.Count > 1)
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
                body.Add(Ui.Row(10, sync, Ui.Text("Brings the other sidebars up to date after you've used it in one account.", 12.5, "Muted")));
            }
            return Card("Sidebars", body.ToArray());
        }

        async void Act(Action work, string ok, string path) { Act(() => { work(); return null; }, r => ok, path); }

        async void Act(Func<object> work, Func<object, string> ok, string path)
        {
            try
            {
                var r = await Task.Run(work);
                flash = ok(r);
            }
            catch (Exception e)
            {
                Dialogs.Info(this, "That didn't work", e.Message);
            }
            await Refresh();
            ShowSession(path);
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
                var copy = Ui.Btn("Copy prompt", async delegate { try { await Clipboard.SetTextAsync(h.Prompt); copied.Text = "Copied."; } catch { copied.Text = "Couldn't copy."; } }, "BtnPrimary");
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
            tools.IsCheckedChanged += delegate { draw(); };
            draw();
            var head = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(tools, Dock.Right);
            head.Children.Add(tools);
            head.Children.Add(Heading("Conversation"));
            return Ui.Stack(8, head, chat);
        }

        // ---------- linked folders ----------

        void ShowLinks()
        {
            current = null;
            RenderList();
            var page = Page(
                Ui.Text("Linked folders", 24, "Text", FontWeights.SemiBold),
                Ui.Text("Link a project folder to two or more profiles. When you click Sync, every chat from that folder shows up in all the linked sidebars, copies that have fallen behind catch up with the most recently used one, nesting comes along and same-named groups are filled in. Nothing happens on its own: it only syncs when you click.", 13.5, "Muted"));
            var links = Sessions.Links();
            var yours = new List<Control>();
            if (links.Count == 0) yours.Add(Ui.Text("No folders linked yet. Add one below.", 13, "Muted"));
            for (int i = 0; i < links.Count; i++)
            {
                if (i > 0) { var sep = new Border { Height = 1, Margin = new Thickness(0, 4) }; sep.SetResourceReference(Border.BackgroundProperty, "Border"); yours.Add(sep); }
                yours.Add(LinkRow(links[i]));
            }
            page.Children.Add(Card("Your links", yours.ToArray()));
            page.Children.Add(AddLinkCard());
            page.Children.Add(Card("Good to know", Ui.Text(
                "•  Profiles that are open are skipped, never written to. Quit a profile first (its ⋯ menu, or Claude's own window), then sync.\n" +
                "•  Use a chat in one account at a time. Two accounts writing to the same chat at once can corrupt it.\n" +
                "•  Sync after you've worked in one account and before you switch to the other.\n" +
                "•  Nesting comes along: each chat sits under its nearest parent that's also in that sidebar. If the parent isn't there yet, it shows at the top level until a later sync brings it.\n" +
                "•  Groups are matched by name. A chat grouped in one profile and ungrouped in another goes into the same-named group there (made if needed). Sync never ungroups or moves a chat that's already in a group.\n" +
                "•  Permission modes, folder trust and connectors aren't copied; each account keeps its own. Pins aren't carried over.\n" +
                "•  Every record or settings file changed is backed up to " + System.IO.Path.Combine(Sessions.ShareDir, "backups") + " first.", 13, "Sub")));
            right.Content = page;
            right.Offset = new Vector(0, 0);
        }

        Control LinkRow(LinkInfo l)
        {
            var planBox = Ui.Stack(8);
            var info = Ui.Stack(2,
                Ui.Text(FolderName(l.Folder), 16, "Text", FontWeights.SemiBold),
                Ui.Text(l.Folder, 12, "Faint"),
                Ui.Text("Profiles: " + string.Join(" ⇄ ", l.Profiles) + " · last synced " + (l.LastSync ?? "never"), 12.5, "Muted"));
            var preview = Ui.Btn("Preview", delegate { Preview(l, planBox, false); });
            var sync = Ui.Btn("Sync...", delegate { Preview(l, planBox, true); }, "BtnPrimary");
            var unlink = Ui.Btn("Unlink", delegate
            {
                if (!Dialogs.Ask(this, "Unlink " + FolderName(l.Folder) + "?", "Chats already shared stay in each sidebar.", "Unlink", "Cancel", false)) return;
                Sessions.RemoveLink(l.Folder);
                ShowLinks();
            });
            var buttons = Ui.Row(8, preview, sync, unlink);
            buttons.VerticalAlignment = VerticalAlignment.Top;
            var top = new DockPanel();
            DockPanel.SetDock(buttons, Dock.Right);
            top.Children.Add(buttons);
            top.Children.Add(info);
            return Ui.Stack(10, top, planBox);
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
                inner.Children.Add(Ui.Banner("Warn", Ui.Text(string.Join(" and ", p.Running) + (p.Running.Count > 1 ? " are" : " is") + " open, so " +
                    (p.Running.Count > 1 ? "they" : "it") + " will be skipped. Quit " + (p.Running.Count > 1 ? "them" : "it") + " to include " + (p.Running.Count > 1 ? "them" : "it") + ".", 13, "WarnText")));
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
                    await Refresh();
                };
                inner.Children.Add(go);
                if (offerSync) Dispatcher.UIThread.Post(() => go.BringIntoView(), DispatcherPriority.Loaded);
            }
            box.Children.Add(Ui.Panel(inner, 14, "Bg", "Border", 10));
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

        Control AddLinkCard()
        {
            var folders = all.Select(s => s.Cwd).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(FolderName, StringComparer.OrdinalIgnoreCase).ToList();
            var pick = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = loaded ? "Choose a project folder..." : "Reading sessions...", IsEnabled = loaded };
            pick.ItemsSource = folders.Select(f => FolderName(f) + "  —  " + f).ToList();
            string chosen = project.SelectedIndex > 0 ? projects[project.SelectedIndex - 1] : null;
            if (chosen != null && folders.Contains(chosen, StringComparer.OrdinalIgnoreCase)) pick.SelectedIndex = folders.FindIndex(f => string.Equals(f, chosen, StringComparison.OrdinalIgnoreCase));
            var boxes = profiles.Select(p => new CheckBox { Content = p.Name + " (account " + p.Account + ")", IsChecked = true, Tag = p.Name }).ToList();
            var checks = new WrapPanel { ItemSpacing = 18 };
            foreach (var b in boxes) checks.Children.Add(b);
            var msg = Ui.Text("", 13, "ErrText");
            var link = Ui.Btn("Link folder", delegate
            {
                try
                {
                    if (pick.SelectedIndex < 0) throw new InvalidOperationException("Pick a project folder first.");
                    Sessions.AddLink(folders[pick.SelectedIndex], boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList());
                    ShowLinks();
                }
                catch (Exception e) { msg.Text = e.Message; }
            }, "BtnPrimary");
            link.HorizontalAlignment = HorizontalAlignment.Left;
            return Card("Link a folder", pick, checks, link, msg);
        }
    }
}
