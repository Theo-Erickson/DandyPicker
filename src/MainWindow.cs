using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls.Shapes;
using Avalonia.Input.Platform;

namespace DandyPicker
{
    // "Seed Field": a headline, a plant per profile (soil, circuit-trace roots, a stem with a
    // leaf per place in the list, and the dandelion), and a bell that opens the notices (updates,
    // chats out of sync, a sign-in link on the clipboard). Everything grows in when the window opens.
    class MainWindow : Window
    {
        List<Profile> profiles;
        readonly Settings settings = Settings.Load();
        HashSet<string> running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool refreshing, statusKnown;
        string clipLink;          // a claude:// link on the clipboard, if any
        string dismissedLink;     // ...that the user said to ignore
        string arrivedLink;       // a claude:// link Windows passed to DandyPicker, not handled yet
        bool askingLink;
        bool linksDefault;        // Windows opens claude:// links with DandyPicker

        // The plants live as long as their profile, so a refresh doesn't make them grow again.
        readonly Dictionary<Profile, Button> plants = new Dictionary<Profile, Button>();
        readonly Dictionary<Profile, UsageInfo> usage = new Dictionary<Profile, UsageInfo>();
        DateTime usageAt = DateTime.MinValue;
        bool fetchingUsage;
        double shownAt = double.NaN;     // when the window first showed (PlantView.Clock)

        readonly TextBlock caption;
        readonly Button usageBtn;
        readonly WrapPanel field;
        readonly StackPanel bottom;

        // The bell in the headline, and the panel of notices it shows over the plants.
        readonly Button bell;
        readonly StackPanel notices = new StackPanel { Spacing = 10 };
        readonly Flyout noticesPopup;
        readonly DispatcherTimer timer;

        // Two tabs: the plants, and Sessions (made the first time it's picked).
        readonly ContentControl body;
        readonly Control profilesPage;
        SessionsView sessionsView;
        readonly Button profilesTab, sessionsTab;
        readonly HashSet<Profile> closing = new HashSet<Profile>();

        // The background pass (Housekeep): keeps deleted chats, auto-syncs, finds what's out of sync.
        List<SyncStatus> outOfSync = new List<SyncStatus>();
        public readonly List<string> AutoSyncLog = new List<string>();
        bool housekeeping;
        DateTime housekeptAt = DateTime.MinValue;

        // Updating a copy built from a git checkout (Updater.cs).
        UpdateInfo update;
        DateTime updateCheckedAt = DateTime.MinValue;
        bool checkingUpdate;
        string updating;          // progress while an update runs
        bool updated;             // the new .exe is in place: restart to use it

        // 'link': the claude:// link Windows started DandyPicker to open, if any.
        public MainWindow(string link)
        {
            Title = Program.Title;
            Width = 980; Height = 880; MinWidth = 640; MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = Ui.UiFont;
            FontSize = 14;
            this.SetResourceReference(BackgroundProperty, "Bg");
            this.SetResourceReference(ForegroundProperty, "Text");
            UseLayoutRounding = true;
            try { Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://DandyPicker/dandelion.ico"))); } catch { }

            profiles = Profiles.Load();
            if (settings.handleLinks) { try { Links.Register(); } catch (Exception e) { Log("registering for claude:// links", e); } }
            linksDefault = Links.IsDefault();

            var root = new DockPanel { Margin = new Thickness(56, 20, 56, 24) };

            // headline
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            usageBtn = Ui.IconBtn("gauge", "", ToggleUsage, "BtnPillOutline", "Text");
            var plant = Ui.IconBtn("plus", "Plant a profile", AddProfile, "BtnPillOutline", "Text");
            bell = Ui.IconBtn("bell", null, ShowNotices, "BtnPillOutline", "Text");
            ((StackPanel)bell.Content).Children.Add(new ContentControl { VerticalAlignment = VerticalAlignment.Center });
            bell.MinWidth = 0;
            bell.Padding = new Thickness(16, 0);
            var noticesCard = Ui.Panel(notices, 12, "Panel", "Line");
            noticesCard.Width = 560;
            noticesCard.SetValue(Avalonia.Controls.Documents.TextElement.FontFamilyProperty, Ui.UiFont);   // a popup doesn't get the window's
            noticesCard.Margin = new Thickness(12, 6, 12, 12);
            noticesCard.BoxShadow = Ui.Shadow();
            noticesPopup = new Flyout { Content = noticesCard, Placement = PlacementMode.BottomEdgeAlignedRight };
            noticesPopup.FlyoutPresenterClasses.Add("bare");
            var buttons = Ui.Row(8, bell, usageBtn, plant);
            buttons.VerticalAlignment = VerticalAlignment.Bottom;
            DockPanel.SetDock(buttons, Dock.Right);
            head.Children.Add(buttons);
            caption = Ui.Text("", 12.5, "Muted");
            caption.LetterSpacing = 2;
            var title = new TextBlock { FontSize = 42, FontWeight = FontWeights.Light, LetterSpacing = -0.6 };
            title.Inlines.Add(new Avalonia.Controls.Documents.Run("Which Claude "));
            var today = new Avalonia.Controls.Documents.Run("today?") { FontWeight = FontWeights.SemiBold };
            today.Bind(Avalonia.Controls.Documents.TextElement.ForegroundProperty, this.GetResourceObservable("Accent"));
            title.Inlines.Add(today);
            head.Children.Add(Ui.Stack(6, caption, title));
            DockPanel.SetDock(head, Dock.Top);
            root.Children.Add(head);

            bottom = new StackPanel { Spacing = 12, Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(bottom, Dock.Bottom);
            root.Children.Add(bottom);

            field = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            root.Children.Add(new ScrollViewer { Content = field, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalContentAlignment = VerticalAlignment.Center });
            profilesPage = root;

            // tabs
            profilesTab = Tab("seed", "Profiles", ShowProfiles);
            sessionsTab = Tab("chats", "Sessions", () => ShowSessions(null));
            sessionsTab.Tip("Every Claude Code chat from every profile: read one, share it into another profile's sidebar, keep it in sync, or bring back an archived or deleted one");
            var tabRow = Ui.Row(24, profilesTab, sessionsTab);
            tabRow.Margin = new Thickness(56, 10, 56, 0);
            var tabBar = new Border { Child = tabRow, BorderThickness = new Thickness(0, 0, 0, 1) };
            tabBar.SetResourceReference(Border.BorderBrushProperty, "Border");
            body = new ContentControl { Content = profilesPage };
            var outer = new DockPanel();
            DockPanel.SetDock(tabBar, Dock.Top);
            outer.Children.Add(tabBar);
            var about = AboutLine();
            DockPanel.SetDock(about, Dock.Bottom);
            outer.Children.Add(about);
            outer.Children.Add(body);
            Content = outer;
            SelectTab(profilesTab);

            // The header rises in first; the plants grow once we know which are running.
            Opened += delegate
            {
                shownAt = PlantView.Now;
                Ui.Rise(caption, 0); Ui.Rise(title, 120); Ui.Rise(buttons, 220);
                WindowTitles.Start();
                RefreshStatus(); CheckClipboard(); RefreshUsage(true);
                Housekeep(true);
                DispatcherTimer.RunOnce(() => CheckForUpdate(false), TimeSpan.FromSeconds(4));
                timer.Start();
                if (link != null) LinkArrived(link);
            };
            ShowUsageButton();
            Render();

            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += delegate { RefreshStatus(); CheckClipboard(); RefreshUsage(false); Housekeep(false); CheckForUpdate(false); };
            Activated += delegate { CheckClipboard(); RefreshUsage(false); CheckLinksDefault(); };
            Closed += delegate { timer.Stop(); WindowTitles.Stop(); };
        }

        // Milliseconds left until 'ms' after the window opened; -1 once that's past (no animation).
        double Later(double ms)
        {
            if (double.IsNaN(shownAt)) return ms;
            double d = shownAt + ms - PlantView.Now;
            return d > 0 ? d : -1;
        }

        // ---------- tabs ----------

        Button Tab(string icon, string text, Action onClick)
        {
            var label = new TextBlock { Text = text, FontSize = 15, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var badge = new ContentControl { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { Ui.Icon(icon, 16, "Muted", 1.8), label, badge } };
            var line = new Border { Height = 2, CornerRadius = new CornerRadius(1), Margin = new Thickness(0, 9, 0, 0) };
            var b = new Button { Theme = Ui.Theme("Bare"), Content = new StackPanel { Children = { row, line }, Margin = new Thickness(2, 6, 2, 0) } };
            Avalonia.Automation.AutomationProperties.SetName(b, text);
            b.Click += delegate { onClick(); };
            return b;
        }

        // "Windows 11 25H2". Windows 11 still calls itself 10.0, so the build number tells them apart;
        // the 25H2 part is only in the registry.
        static string OsName()
        {
            var v = Environment.OSVersion.Version;
            string release = null;
            try { release = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion", null) as string; } catch { }
            return "Windows " + (v.Major == 10 && v.Build >= 22000 ? "11" : v.Major.ToString()) + (string.IsNullOrEmpty(release) ? "" : " " + release);
        }

        // Bottom right, on every tab: the Windows it's running on, what DandyPicker is built on, its version and the commit it was
        // built from (which is the one it last updated to). Clicking copies the details.
        Control AboutLine()
        {
            string commit = Updater.BuiltCommit;
            var av = typeof(Application).Assembly.GetName().Version;
            string platform = OsName() + "  ·  Avalonia " + av.Major + "." + av.Minor + " on .NET " + Environment.Version.Major;
            var text = Ui.Text(platform + "  ·  v" + Updater.Version + (commit != null ? "  ·  " : ""), 12, "Muted");
            var row = Ui.Row(0, Ui.Icon("layers", 14, "Muted"), text);
            text.Margin = new Thickness(7, 0, 0, 0);
            if (commit != null)
            {
                var hash = Ui.Text(commit.Substring(0, 7), 12, "Muted");
                hash.FontFamily = Ui.Mono;
                hash.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(hash);
            }
            string details = "DandyPicker " + Updater.Version + "\nCommit " + (commit ?? "unknown") + "\nAvalonia " + av.ToString(3) + ", .NET " + Environment.Version + ", " + OsName() + " (" + Environment.OSVersion.Version + ")";
            var b = new Button { Theme = Ui.Theme("Bare"), Content = row, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 4, 16, 6) };
            b.Tip(details + "\nClick to copy");
            Avalonia.Automation.AutomationProperties.SetName(b, details);
            b.Click += async delegate
            {
                try { await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(Clipboard, details); } catch { return; }
                string was = text.Text;
                if (was == "Copied  ·  ") return;
                text.Text = "Copied  ·  ";
                DispatcherTimer.RunOnce(() => text.Text = was, TimeSpan.FromSeconds(1.5));
            };
            return b;
        }

        // The projects collapsed in the Sessions list.
        public IEnumerable<string> CollapsedProjects
        {
            get { return settings.collapsed ?? new List<string>(); }
            set { settings.collapsed = value.OrderBy(x => x).ToList(); try { settings.Save(); } catch { } }
        }

        void SelectTab(Button tab)
        {
            foreach (var t in new[] { profilesTab, sessionsTab })
            {
                var sp = (StackPanel)t.Content;
                var row = (StackPanel)sp.Children[0];
                bool on = t == tab;
                ((TextBlock)row.Children[1]).SetResourceReference(TextBlock.ForegroundProperty, on ? "Text" : "Muted");
                ((TextBlock)row.Children[1]).FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
                ((Border)sp.Children[1]).SetResourceReference(Border.BackgroundProperty, on ? "Accent" : "Bg");
            }
        }

        void ShowSessionsBadge()
        {
            var badge = (ContentControl)((StackPanel)((StackPanel)sessionsTab.Content).Children[0]).Children[2];
            if (outOfSync.Count == 0) { badge.Content = null; return; }
            var pill = Ui.Pill(outOfSync.Count + " out of sync", "WarnBg", "WarnText");
            badge.Content = pill;
        }

        void ShowProfiles()
        {
            body.Content = profilesPage;
            SelectTab(profilesTab);
        }

        // The Sessions tab, narrowed to 'profile' if given.
        void ShowSessions(string profile, bool outOfSyncPage = false)
        {
            noticesPopup.Hide();
            bool first = sessionsView == null;
            if (first)
            {
                sessionsView = new SessionsView(this);
                // Sessions wants room: widen a narrow window the first time, keeping it centered.
                double want = 1240;
                var screen = Screens.ScreenFromWindow(this);
                if (screen != null) want = Math.Min(want, screen.WorkingArea.Width / screen.Scaling - 40);
                if (Width < want - 40 && WindowState == WindowState.Normal)
                {
                    double grow = want - Width;
                    Width = want;
                    double scale = screen?.Scaling ?? 1;
                    Position = new PixelPoint(Math.Max(screen?.WorkingArea.X ?? 0, Position.X - (int)(grow * scale / 2)), Position.Y);
                }
            }
            body.Content = sessionsView;
            SelectTab(sessionsTab);
            if (outOfSyncPage) sessionsView.ShowOutOfSync(); else sessionsView.Shown();
            if (profile != null) sessionsView.FilterProfile(profile);
            if (first || outOfSyncPage) sessionsView.Housekept(outOfSync, true);
        }

        // ---------- background pass ----------

        // Once a minute, and straight away when a profile opens or closes: copies what's needed to
        // bring back deleted chats, syncs the chats set to keep in sync, and finds what's out of sync.
        public async void Housekeep(bool now)
        {
            if (housekeeping) return;
            if (!now && DateTime.Now - housekeptAt < TimeSpan.FromMinutes(1)) return;
            housekeeping = true;
            housekeptAt = DateTime.Now;
            List<string> gone = null, synced = null;
            List<SyncStatus> found = null;
            await Task.Run(() =>
            {
                try { gone = Keep.Scan(); } catch (Exception e) { Log("keeping deleted chats", e); }
                try { synced = Sessions.AutoSync(); } catch (Exception e) { Log("auto-sync", e); }
                try { found = Sessions.OutOfSync(true); } catch (Exception e) { Log("checking sync", e); }
            });
            housekeeping = false;
            if (synced != null)
                foreach (var line in synced) AutoSyncLog.Insert(0, DateTime.Now.ToString("HH:mm") + "  " + line);
            if (AutoSyncLog.Count > 50) AutoSyncLog.RemoveRange(50, AutoSyncLog.Count - 50);
            if (found != null) outOfSync = found;
            ShowSessionsBadge();
            sessionsView?.Housekept(found, gone != null && gone.Count > 0 || synced != null && synced.Count > 0);
            Render();
        }

        static void Log(string what, Exception e)
        {
            try { System.IO.File.AppendAllText(Program.LogPath, DateTime.Now + " (" + what + ")\n" + e + "\n\n"); } catch { }
        }

        // ---------- page ----------

        void Render()
        {
            int on = profiles.Count(p => Profiles.IsRunning(running, p));
            caption.Text = (CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(DateTime.Now.DayOfWeek) + " · " + on + " of " + profiles.Count + " open").ToUpperInvariant();

            foreach (var gone in plants.Keys.Where(k => !profiles.Contains(k)).ToList()) plants.Remove(gone);
            field.Children.Clear();
            if (statusKnown)
            {
                for (int i = 0; i < profiles.Count; i++) field.Children.Add(PlantItem(profiles[i], i));
                field.Children.Add(NewItem(profiles.Count));
            }

            bottom.Children.Clear();
            if (!Profiles.ClaudeFound)
            {
                bottom.Children.Add(Ui.Banner("Err", Ui.Stack(2,
                    Ui.Text("Claude Desktop isn't installed", 14, "ErrText", FontWeights.SemiBold),
                    Ui.Text("DandyPicker looks for it at " + Profiles.ClaudeAlias + ". Install it from claude.ai/download, then reopen DandyPicker.", 12.5, "ErrText"))));
            }
            RenderNotices();
            var foot = new DockPanel();
            if (clipLink == null)
            {
                var how = Ui.Btn("How signing in a new profile works", ShowSignInHelp, "BtnLink");
                how.FontSize = 13;
                DockPanel.SetDock(how, Dock.Right);
                foot.Children.Add(how);
            }
            var updates = UpdatesLink();
            var left = Ui.Row(18, updates, LinksLink());
            left.HorizontalAlignment = HorizontalAlignment.Left;
            foot.Children.Add(left);
            bottom.Children.Add(foot);
        }

        void RenderNotices()
        {
            notices.Children.Clear();
            if (clipLink != null) notices.Children.Add(LinkStrip());
            var upd = UpdateStrip();
            if (upd != null) notices.Children.Add(upd);
            if (settings.handleLinks && !linksDefault) notices.Children.Add(LinksStrip());
            if (outOfSync.Count > 0) notices.Children.Add(SyncStrip());

            int n = notices.Children.Count;
            var badge = (ContentControl)((StackPanel)bell.Content).Children[1];
            badge.Content = n > 0 ? Ui.Pill(n.ToString(), "WarnBg", "WarnText") : null;
            badge.Margin = new Thickness(n > 0 ? 7 : 0, 0, 0, 0);
            string label = n == 0 ? "No notifications" : n + (n == 1 ? " notification" : " notifications");
            bell.Tip(label);
            Avalonia.Automation.AutomationProperties.SetName(bell, label);
            if (n == 0)
            {
                var none = Ui.Text("Nothing needs you right now.", 13.5, "Muted");
                none.Margin = new Thickness(8, 6);
                notices.Children.Add(none);
            }
        }

        // Shows the notices under the bell. A click on the bell or anywhere else hides them again.
        void ShowNotices()
        {
            if (body.Content == profilesPage && !noticesPopup.IsOpen) noticesPopup.ShowAt(bell);
        }

        Control PlantItem(Profile p, int index)
        {
            bool on = Profiles.IsRunning(running, p);
            double t0 = index * 260;

            Button holder;
            PlantView view;
            if (plants.TryGetValue(p, out holder) && (int)holder.Tag == index)
            {
                view = (PlantView)holder.Content;
                (holder.Parent as Panel)?.Children.Remove(holder);
                view.Running = on;
            }
            else
            {
                // Plants that appear after the window opened (a new profile) grow on their own.
                double appear = double.IsNaN(shownAt) || Later(t0) < 0 ? PlantView.Now - t0 : shownAt;
                if (holder != null) appear = PlantView.Now - 100000;   // its place changed: show it grown
                view = new PlantView(p, index, on, appear) { Width = 228, Height = 427 };
                holder = new Button { Theme = Ui.Theme("Bare"), Content = view, Tag = index, HorizontalAlignment = HorizontalAlignment.Center };
                holder.Tip("Customize " + p.name + "'s dandelion");
                Avalonia.Automation.AutomationProperties.SetName(holder, "Customize " + p.name);
                holder.Click += delegate { CustomizeProfile(p); };
                holder.DoubleTapped += delegate { Open(p); };
                plants[p] = holder;
            }
            UsageInfo info = null;
            bool showUsage = settings.usage || Program.DemoUsage;
            if (showUsage) usage.TryGetValue(p, out info);
            view.Usage = showUsage ? info : null;

            var name = Ui.Line(p.name, 22, "Text", FontWeights.Medium);
            name.HorizontalAlignment = HorizontalAlignment.Center;
            name.MaxWidth = 230;

            Control status;
            if (on)
            {
                var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
                dot.SetResourceReference(Shape.FillProperty, "DotOk");
                status = Ui.Row(6, dot, Ui.Text("In bloom · running", 13, "OkText"));
            }
            else status = Ui.Text(Profiles.IsDefault(p) ? "Closed · default folder" : "Closed", 13, "Muted");
            status.HorizontalAlignment = HorizontalAlignment.Center;
            status.Tip(Profiles.DataDirOf(p));

            var words = Ui.Text(Dandelion.SeedWords(Dandelion.PayloadOf(p)), 12, "Faint");
            words.FontFamily = Ui.Mono;
            words.HorizontalAlignment = HorizontalAlignment.Center;

            var labels = Ui.Stack(3, name, status, words);
            if (showUsage) labels.Children.Add(UsageLines(info));

            bool shutting = closing.Contains(p);
            var open = Ui.Btn(shutting ? "Closing..." : on ? "Show window" : "Open", delegate { Open(p); }, on ? "BtnPillOutline" : "BtnPill");
            open.IsEnabled = !shutting;
            var more = Ui.IconBtn("more", null, null, "BtnRound");
            more.Tip("More");
            Avalonia.Automation.AutomationProperties.SetName(more, "More for " + p.name);
            more.Click += delegate { ShowMenu(more, p); };
            var actions = Ui.Row(4, open, more);
            actions.HorizontalAlignment = HorizontalAlignment.Center;
            if (on)
            {
                // A running profile gets a Close button on the left, which also keeps the main button centered.
                var close = Ui.IconBtn("close", null, async delegate { await CloseClaude(p); }, "BtnRound");
                close.Tip("Close Claude (" + p.name + ")");
                Avalonia.Automation.AutomationProperties.SetName(close, "Close Claude for " + p.name);
                close.IsEnabled = !shutting;
                actions.Children.Insert(0, close);
                actions.Margin = new Thickness(0, 2, 0, 0);
            }
            else actions.Margin = new Thickness(48, 2, 0, 0);   // centers the main button; ⋯ hangs off to its right

            Ui.Rise(labels, Later(t0 + 1500));
            Ui.Rise(actions, Later(t0 + 1680));
            return new StackPanel { Width = 250, Spacing = 10, Margin = new Thickness(6, 18, 6, 12), Children = { holder, labels, actions } };   // room above for the usage rings
        }

        Control UsageLines(UsageInfo info)
        {
            var sp = new StackPanel { Spacing = 3, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            if (info == null) { sp.Children.Add(Ui.Text("Checking usage...", 12.5, "Faint")); return sp; }
            if (info.Error != null)
            {
                var t = Ui.Text("Usage unavailable", 12.5, "Faint");
                t.HorizontalAlignment = HorizontalAlignment.Center;
                t.Tip(info.Error);
                sp.Children.Add(t);
                return sp;
            }
            // No reset time means no session has started yet.
            sp.Children.Add(UsageLine("Session", info.SessionReset == null ? "not started" : "resets in " + Until(info.SessionReset), info.Session, info.SessionTip, "#f2c14e"));
            sp.Children.Add(UsageLine("This week", "resets " + When(info.WeekReset), info.Week, info.WeekTip, "#8fb4ff"));
            if (info.StaleReason != null)
            {
                var asOf = Ui.Text("as of " + info.ReadAt.ToString("h:mm tt", CultureInfo.CurrentCulture), 12, "Faint");
                asOf.HorizontalAlignment = HorizontalAlignment.Center;
                asOf.Tip("Couldn't read newer numbers: " + info.StaleReason);
                sp.Children.Add(asOf);
            }
            return sp;
        }

        static Control UsageLine(string what, string reset, double percent, string tip, string color)
        {
            bool hot = percent >= 90;
            var dot = new Ellipse { Width = 8, Height = 8, Fill = Ui.B(hot ? "#e8825f" : color), VerticalAlignment = VerticalAlignment.Center };
            string text = hot ? what + " almost out · " + reset : what + " " + Math.Round(percent) + "% · " + reset;
            var t = Ui.Text(text, 12.5, "Sub");
            if (hot) t.Foreground = Ui.B("#f0a37a");
            var row = Ui.Row(7, dot, t);
            row.HorizontalAlignment = HorizontalAlignment.Center;
            row.Background = Brushes.Transparent;   // hover anywhere on the line, not just the text
            row.Tip(tip);
            return row;
        }

        static string Until(DateTime? at)
        {
            if (at == null) return "soon";
            var d = at.Value - DateTime.Now;
            if (d.TotalMinutes < 1) return "a moment";
            return d.TotalHours >= 1 ? (int)d.TotalHours + "h " + d.Minutes.ToString("00") + "m" : d.Minutes + "m";
        }

        static string When(DateTime? at)
        {
            if (at == null) return "soon";
            return at.Value.ToString("ddd h:mm tt", CultureInfo.CurrentCulture);
        }

        Control NewItem(int index)
        {
            var ring = new Ellipse { Width = 196, Height = 196, StrokeThickness = 1.5, StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 4 } };
            ring.SetResourceReference(Shape.StrokeProperty, "Dashed");
            var plus = Ui.Icon("plus", 40, "Faint", 1.5);
            var grid = new Grid { Children = { ring, plus } };
            var b = new Button { Theme = Ui.Theme("Puff"), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Content = grid, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 30, 0, 0) };
            Avalonia.Automation.AutomationProperties.SetName(b, "Plant a new profile");
            b.Click += delegate { AddProfile(); };

            var name = Ui.Text("New", 22, "Sub", FontWeights.Medium);
            name.HorizontalAlignment = HorizontalAlignment.Center;
            var sub = Ui.Text("Its own sign-in and chats", 13, "Muted");
            sub.HorizontalAlignment = HorizontalAlignment.Center;
            var item = new StackPanel { Width = 250, Spacing = 14, Margin = new Thickness(6, 4, 6, 12), Children = { b, Ui.Stack(4, name, sub) } };
            Ui.Rise(item, Later(index * 260 + 1200));
            return item;
        }

        void ShowMenu(Control anchor, Profile p)
        {
            Action close = null;
            var list = new StackPanel { MinWidth = 210 };
            Action<string, string, Action, string> item = (icon, text, act, brush) =>
            {
                var r = Ui.Row(10, Ui.Icon(icon, 16, brush ?? "Muted"), Ui.Text(text, 13, brush ?? "Text"));
                var b = new Button { Theme = Ui.Theme("Row"), Content = r };
                b.Click += delegate { close(); act(); };
                list.Children.Add(b);
            };
            item("edit", "Customize...", delegate { CustomizeProfile(p); }, null);
            if (!Profiles.IsDefault(p)) item("link", "Send sign-in link...", delegate { SendLink(p, null); }, null);
            item("chats", "Its sessions...", delegate { ShowSessions(p.name); }, null);
            if (Profiles.IsRunning(running, p)) item("close", "Close Claude", async delegate { await CloseClaude(p); }, null);
            item("folder", "Open data folder", delegate { OpenFolder(p); }, null);
            item("shortcut", "Desktop shortcut", delegate { CreateShortcut(p); }, null);
            if (!Profiles.IsDefault(p))
            {
                var sep = new Border { Height = 1, Margin = new Thickness(6, 4, 6, 4) };
                sep.SetResourceReference(Border.BackgroundProperty, "Border");
                list.Children.Add(sep);
                item("trash", "Remove from list", delegate { RemoveProfile(p); }, "DotErr");
            }
            var card = Ui.Panel(list, 6, "Panel", "Line");
            card.Margin = new Thickness(12, 4, 12, 12);
            card.BoxShadow = Ui.Shadow();
            close = Ui.ShowPopup(anchor, card);
        }

        // ---------- usage (opt-in) ----------

        void ShowUsageButton()
        {
            var sp = (StackPanel)usageBtn.Content;
            ((TextBlock)sp.Children[1]).Text = settings.usage ? "Usage on" : "Usage off";
            Avalonia.Automation.AutomationProperties.SetName(usageBtn, settings.usage ? "Usage on" : "Usage off");
            usageBtn.Tip(settings.usage ? "Showing each profile's session and weekly usage. Click to turn off." : "Show each profile's session and weekly usage");
        }

        void ToggleUsage()
        {
            if (!settings.usage)
            {
                if (!Dialogs.Ask(this, "Show plan usage?", Usage.Warning, "Turn on usage", "Keep it off", true)) return;
                settings.usage = true;
            }
            else
            {
                settings.usage = false;
                usage.Clear();
            }
            try { settings.Save(); } catch { }
            ShowUsageButton();
            Render();
            RefreshUsage(true);
        }

        // Every five minutes, or when the window comes back after a minute or more.
        async void RefreshUsage(bool force)
        {
            if (Program.DemoUsage)
            {
                // --demo-usage: made-up numbers, to see the rings without reading any sign-in
                if (usage.Count > 0) return;
                double[][] demo = { new double[] { 18, 41 }, new double[] { 72, 55 }, new double[] { 94, 91 } };
                for (int i = 0; i < profiles.Count; i++)
                    usage[profiles[i]] = new UsageInfo { Session = demo[i % 3][0], Week = demo[i % 3][1], SessionReset = DateTime.Now.AddMinutes(100 - 30 * (i % 3)), WeekReset = DateTime.Today.AddDays(3).AddHours(9) };
                Render();
                return;
            }
            if (!settings.usage || fetchingUsage) return;
            var age = DateTime.Now - usageAt;
            if (!force && age < TimeSpan.FromMinutes(5) && !(IsActive && age > TimeSpan.FromMinutes(1))) return;
            fetchingUsage = true;
            usageAt = DateTime.Now;
            try
            {
                foreach (var p in profiles.ToList())
                {
                    var info = await Usage.FetchAsync(p);
                    if (!settings.usage) return;
                    // Keep showing the last numbers that came back, marked with their time.
                    if (info.Error != null && usage.TryGetValue(p, out var old) && old.Error == null)
                        info = new UsageInfo { Session = old.Session, Week = old.Week, SessionReset = old.SessionReset, WeekReset = old.WeekReset, ReadAt = old.ReadAt, StaleReason = info.Error };
                    usage[p] = info;
                }
            }
            finally { fetchingUsage = false; }
            Render();
        }

        // ---------- signing in ----------

        void ShowSignInHelp()
        {
            if (settings.handleLinks && linksDefault)
            {
                Dialogs.Info(this, "Signing in a new profile",
                    "1.  Open the new profile and start signing in from its window.\n" +
                    "2.  When your browser asks to open DandyPicker, allow it.\n" +
                    "3.  DandyPicker asks which profile gets the link: pick the one you started from.");
                return;
            }
            Dialogs.Info(this, "Signing in a new profile",
                "Windows sends every claude:// link to the default Claude window, so a new profile never hears back from the browser. DandyPicker passes the link along instead.\n\n" +
                "The easy way: turn on \"Claude links\" at the bottom of this window, and DandyPicker asks which profile gets each link.\n\n" +
                "By hand, if the page lets you copy its link:\n" +
                "1.  Open the new profile and start signing in from its window.\n" +
                "2.  When your browser asks to open Claude, choose Cancel.\n" +
                "3.  Right-click the page's Open Claude button and choose Copy link.\n" +
                "4.  Come back here: DandyPicker spots the link and offers to send it.");
        }

        Control LinkStrip()
        {
            var targets = profiles.Where(p => !Profiles.IsDefault(p) && Profiles.IsRunning(running, p)).ToList();
            var dock = new DockPanel();

            var seed = Ui.Icon("seed", 26, "Text", 1.6);
            seed.Margin = new Thickness(0, 0, 16, 0);
            seed.RenderTransform = new RotateTransform(-30);
            DockPanel.SetDock(seed, Dock.Left);
            dock.Children.Add(seed);

            var actions = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
            foreach (var t in targets)
            {
                var p = t;
                var send = Ui.Btn("Send to " + p.name, delegate { SendLink(p, clipLink); }, "BtnPrimary");
                send.Height = 44; send.CornerRadius = new CornerRadius(12); send.FontSize = 14; send.Padding = new Thickness(18, 0);
                actions.Children.Add(send);
            }
            var dismiss = Ui.IconBtn("close", null, delegate { dismissedLink = clipLink; clipLink = null; Render(); }, "BtnRound");
            dismiss.CornerRadius = new CornerRadius(12);
            dismiss.Tip("Ignore this link");
            DockPanel.SetDock(dismiss, Dock.Right);
            dock.Children.Add(dismiss);
            if (targets.Count > 0)
            {
                actions.HorizontalAlignment = HorizontalAlignment.Right;
                actions.Margin = new Thickness(0, 12, 0, 0);
                DockPanel.SetDock(actions, Dock.Bottom);
                dock.Children.Insert(0, actions);
            }

            var link = Ui.Line(clipLink, 12, "Muted");
            link.FontFamily = Ui.Mono;
            var msg = Ui.Stack(3,
                Ui.Text(targets.Count > 0 ? "A sign-in link drifted in" : "A sign-in link drifted in. Open the profile you're signing in to send it there.", 15, "Text", FontWeights.Medium),
                link);
            msg.VerticalAlignment = VerticalAlignment.Center;
            dock.Children.Add(msg);

            var strip = Ui.Panel(dock, 14, "InfoBg", "InfoBorder", 16);
            strip.Padding = new Thickness(20, 14, 14, 14);
            return strip;
        }

        async void CheckClipboard()
        {
            if (Clipboard == null) return;
            string text = null;
            try { text = await Clipboard.TryGetTextAsync(); } catch { }
            string link = Links.Clean(text);
            if (link == dismissedLink) link = null;
            if (link == clipLink) return;
            clipLink = link;
            Render();
            if (link != null) ShowNotices();   // just copied to be sent on: don't make them look for it
        }

        // Windows always routes claude:// links (e.g. the browser's sign-in hand-off) to
        // the default instance. Re-launching with the profile's --user-data-dir plus the
        // link forwards it to that profile's running instance instead.
        void SendLink(Profile p, string link)
        {
            if (!Profiles.IsRunning(running, p))
            {
                Dialogs.Info(this, "Open " + p.name + " first", "Start signing in from " + p.name + "'s own window first: the link only works in the window that asked for it.");
                return;
            }
            if (link == null) link = Dialogs.AskForLink(this, p, clipLink);
            if (link == null || !Ready()) return;
            Profiles.Launch(p, link);
            dismissedLink = link;
            clipLink = null;
            try { Clipboard?.ClearAsync(); } catch { }
            Render();
        }

        // ---------- opening claude:// links (Links.cs) ----------

        // Windows passed DandyPicker a link: ask which profile gets it. If more arrive while it's
        // asking (a second click on the page), the newest one is asked about next.
        public async void LinkArrived(string link)
        {
            arrivedLink = link;
            if (askingLink) return;
            askingLink = true;
            try
            {
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                while (arrivedLink != null)
                {
                    var now = await Task.Run(() => Profiles.RunningDirs());
                    link = arrivedLink;
                    var p = Dialogs.PickForLink(this, link, profiles, now);
                    if (arrivedLink == link) arrivedLink = null;   // the same link twice is one question
                    if (p == null || !Ready()) continue;
                    Profiles.Launch(p, link);
                    RefreshSoon();
                }
            }
            catch (Exception e) { Program.Report(e); }
            finally { askingLink = false; }
        }

        void CheckLinksDefault()
        {
            bool now = Links.IsDefault();
            if (now == linksDefault) return;
            linksDefault = now;
            Render();
        }

        // "Claude links: ... ▾" at the bottom.
        Control LinksLink()
        {
            string label = !settings.handleLinks ? "off" : linksDefault ? "ask which profile" : "one step left";
            var b = Ui.Btn("Claude links: " + label + "  ▾", null, "BtnLink");
            b.FontSize = 13;
            b.Tip("What happens when a web page opens a claude:// link");
            b.Click += delegate { ShowLinksMenu(b); };
            return b;
        }

        void ShowLinksMenu(Control anchor)
        {
            Action close = null;
            var list = new StackPanel { MinWidth = 300 };
            Action<bool, string, string> pick = (value, title, sub) =>
            {
                var tick = Ui.Text(settings.handleLinks == value ? "✓" : "", 14, "Accent", FontWeights.SemiBold);
                tick.Width = 16;
                var r = Ui.Row(10, tick, Ui.Stack(1, Ui.Text(title, 13, "Text"), Ui.Text(sub, 11.5, "Muted")));
                r.Margin = new Thickness(0, 5);
                var b = new Button { Theme = Ui.Theme("Row"), Content = r };
                b.Click += delegate { close(); if (settings.handleLinks != value) SetHandleLinks(value); };
                list.Children.Add(b);
            };
            pick(true, "Ask which profile", "DandyPicker opens claude:// links and passes them on");
            pick(false, "Off", "Links go to the default Claude");
            if (settings.handleLinks)
            {
                var sep = new Border { Height = 1, Margin = new Thickness(6, 4, 6, 4) };
                sep.SetResourceReference(Border.BackgroundProperty, "Border");
                list.Children.Add(sep);
                var win = new Button { Theme = Ui.Theme("Row"), Content = Ui.Row(10, Ui.Icon("shortcut", 16, "Muted"), Ui.Text("Windows' default apps...", 13, "Text")) };
                win.Click += delegate { close(); OpenLinkSettings(); };
                list.Children.Add(win);
            }
            var card = Ui.Panel(list, 6, "Panel", "Line");
            card.Margin = new Thickness(12, 4, 12, 12);
            card.BoxShadow = Ui.Shadow();
            close = Ui.ShowPopup(anchor, card, PlacementMode.TopEdgeAlignedLeft);
        }

        void SetHandleLinks(bool on)
        {
            if (on && !Dialogs.Ask(this, "Let DandyPicker open Claude links?",
                "Each time a web page opens a claude:// link, DandyPicker asks which profile gets it. That covers every Claude link, not just signing in.\n\n" +
                "Windows wants you to confirm it: on the settings page that opens next, choose DandyPicker for CLAUDE.\n\n" +
                "Turn this off here before you delete DandyPicker.exe, or Claude links may stop opening.",
                "Turn on", "Cancel", true)) return;
            bool wasDefault = linksDefault;
            try
            {
                if (on) Links.Register(); else Links.Unregister();
                settings.handleLinks = on;
                settings.Save();
            }
            catch (Exception e)
            {
                Dialogs.Info(this, "That didn't work", e.Message);
                return;
            }
            linksDefault = Links.IsDefault();
            Render();
            if (on && !linksDefault) OpenLinkSettings();
            if (!on && wasDefault) Dialogs.Info(this, "Claude links are off", "DandyPicker no longer opens them. If Windows asks what to use the next time you click one, choose Claude.");
        }

        void OpenLinkSettings()
        {
            try { Links.OpenWindowsSettings(); }
            catch (Exception e) { Dialogs.Info(this, "Couldn't open Windows settings", "Open Settings > Apps > Default apps > DandyPicker yourself.\n\n" + e.Message); }
        }

        // Turned on, but Windows still sends the links elsewhere.
        Control LinksStrip()
        {
            return Ui.Banner("Info", Ui.Stack(2,
                Ui.Text("One step left for Claude links", 14, "Text", FontWeights.SemiBold),
                Ui.Text("In Windows' default apps, choose DandyPicker for CLAUDE.", 12.5, "Sub")),
                Ui.Btn("Open Windows settings", OpenLinkSettings, "BtnPrimary"));
        }

        // ---------- status ----------

        void RefreshStatus()
        {
            if (refreshing) return;
            refreshing = true;
            Task.Run(() => Profiles.RunningProcesses()).ContinueWith(t =>
            {
                Dispatcher.UIThread.Post(delegate
                {
                    refreshing = false;
                    RetitleWindows(t.Result);
                    var dirs = new HashSet<string>(t.Result.Values, StringComparer.OrdinalIgnoreCase);
                    if (statusKnown && dirs.SetEquals(running)) return;
                    bool changed = statusKnown;
                    running = dirs;
                    statusKnown = true;
                    Render();
                    if (changed) { Housekeep(true); sessionsView?.RunningChanged(); }
                });
            });
        }

        Dictionary<int, string> processes = new Dictionary<int, string>();

        // Names each running profile's Claude window after the profile.
        void RetitleWindows(Dictionary<int, string> procs)
        {
            processes = procs;
            var titles = new Dictionary<int, string>();
            foreach (var kv in procs)
            {
                var p = profiles.FirstOrDefault(x => string.Equals(Profiles.DataDirOf(x).TrimEnd('\\'), kv.Value, StringComparison.OrdinalIgnoreCase));
                if (p != null) titles[kv.Key] = WindowTitles.TitleOf(p);
            }
            WindowTitles.Update(titles);
        }

        void RefreshSoon()
        {
            DispatcherTimer.RunOnce(RefreshStatus, TimeSpan.FromSeconds(1.5));
        }

        // ---------- actions ----------

        bool Ready()
        {
            if (Profiles.ClaudeFound) return true;
            Dialogs.Info(this, "Claude Desktop isn't installed", "DandyPicker looks for it at\n" + Profiles.ClaudeAlias);
            return false;
        }

        void Open(Profile p)
        {
            if (!Ready()) return;
            // Launching a profile that's already running just brings its window forward.
            Profiles.Launch(p, null);
            RefreshSoon();
        }

        void Save()
        {
            Profiles.Save(profiles);
            RetitleWindows(processes);   // a new name or title shows straight away
            Render();
        }

        void AddProfile()
        {
            var p = new Profile { dataDir = "" };
            if (!Dialogs.Customize(this, p, true, profiles.Count)) return;
            profiles.Add(p);
            Save();
        }

        void CustomizeProfile(Profile p)
        {
            var copy = new Profile { name = p.name, dataDir = p.dataDir, color = p.color, wave = p.wave, bend = p.bend, tips = p.tips, windowTitle = p.windowTitle };
            if (!Dialogs.Customize(this, copy, false, profiles.IndexOf(p))) return;
            p.name = copy.name; p.color = copy.color; p.wave = copy.wave; p.bend = copy.bend; p.tips = copy.tips; p.windowTitle = copy.windowTitle;
            Button holder;
            if (plants.TryGetValue(p, out holder)) ((PlantView)holder.Content).SetPlant(new Plant(p, profiles.IndexOf(p)));
            Save();
        }

        void RemoveProfile(Profile p)
        {
            if (!Dialogs.Ask(this, "Remove " + p.name + "?", "It's only taken off this list. Its data folder is kept:\n" + p.dataDir, "Remove", "Cancel", false)) return;
            profiles.Remove(p);
            Save();
        }

        void OpenFolder(Profile p)
        {
            string dir = Profiles.RealFolder(p);
            if (dir != null) Profiles.OpenFolder(dir);
            else Dialogs.Info(this, "No folder yet", "Open " + p.name + " once first and Claude will create it.");
        }

        public Task<bool> CloseClaude(string name)
        {
            var p = profiles.FirstOrDefault(x => x.name == name);
            return p == null ? Task.FromResult(false) : CloseClaude(p);
        }

        // Asks first, then quits the profile's Claude (Profiles.Close).
        public async Task<bool> CloseClaude(Profile p)
        {
            if (closing.Contains(p)) return false;
            int chats = 0;
            try { chats = await Task.Run(() => Sessions.RunningState(true).Open.Values.Count(v => v == p.name)); } catch { }
            string msg = "Its windows close and Claude quits, tray icon and all." +
                (chats > 0 ? " " + chats + " Claude Code chat" + (chats > 1 ? "s are" : " is") + " running in it: a reply that's still being written is stopped, and picks up when you resume it." : "");
            if (!Dialogs.Ask(this, "Close " + p.name + "?", msg, "Close Claude", "Cancel", false)) return false;
            closing.Add(p);
            Render();
            bool ok = false;
            try { ok = await Task.Run(() => Profiles.Close(p)); } catch { }
            closing.Remove(p);
            RefreshStatus();
            if (!ok) Dialogs.Info(this, "It's still running", "Claude (" + p.name + ") didn't close. Quit it from its tray icon instead.");
            return ok;
        }

        // ---------- updating ----------

        // At start, then every six hours ('now': straight away).
        async void CheckForUpdate(bool now)
        {
            string channel = Updater.Channel(settings.updateChannel);
            if (checkingUpdate || updating != null || updated) return;
            if (channel == "off") { update = null; Render(); return; }
            if (!now && DateTime.Now - updateCheckedAt < TimeSpan.FromHours(6)) return;
            checkingUpdate = true;
            updateCheckedAt = DateTime.Now;
            UpdateInfo u = null;
            try { u = await Task.Run(() => Updater.Check(channel)); } catch { }
            checkingUpdate = false;
            if (Updater.Channel(settings.updateChannel) != channel) return;   // switched while checking
            update = u;
            Render();
        }

        // "Updates: new commits ▾" at the bottom: pick the channel, or check now.
        Control UpdatesLink()
        {
            string channel = Updater.Channel(settings.updateChannel);
            string label = channel == "commits" ? "new commits" : channel == "releases" ? "new releases" : "off";
            var b = Ui.Btn("Updates: " + label + (checkingUpdate ? " · checking..." : "") + "  ▾", null, "BtnLink");
            b.FontSize = 13;
            b.Tip("DandyPicker " + Updater.Version + (Updater.BuiltCommit != null ? " (commit " + Updater.BuiltCommit.Substring(0, 7) + ")" : ""));
            b.Click += delegate { ShowUpdatesMenu(b); };
            return b;
        }

        void ShowUpdatesMenu(Control anchor)
        {
            Action close = null;
            string channel = Updater.Channel(settings.updateChannel);
            var list = new StackPanel { MinWidth = 300 };
            var version = Ui.Text("This is DandyPicker " + Updater.Version + (Updater.BuiltCommit != null ? ", built from " + Updater.BuiltCommit.Substring(0, 7) : ""), 12, "Faint");
            version.Margin = new Thickness(10, 6, 10, 6);
            list.Children.Add(version);
            Action<string, string, string, bool> pick = (value, title, sub, enabled) =>
            {
                var tick = Ui.Icon("plus", 14, "Accent", 2);
                tick.Opacity = 0;
                if (channel == value) { tick = Ui.Text("✓", 14, "Accent", FontWeights.SemiBold); }
                tick.Width = 16;
                var r = Ui.Row(10, tick, Ui.Stack(1, Ui.Text(title, 13, "Text"), Ui.Text(sub, 11.5, "Muted")));
                r.Margin = new Thickness(0, 5);
                var b = new Button { Theme = Ui.Theme("Row"), Content = r, IsEnabled = enabled };
                b.Click += delegate
                {
                    close();
                    settings.updateChannel = value;
                    settings.skipUpdate = null;
                    try { settings.Save(); } catch { }
                    update = null;
                    Render();
                    CheckForUpdate(true);
                };
                if (!enabled) { ToolTip.SetShowOnDisabled(b, true); b.Tip("Only for a DandyPicker.exe built in a git checkout with build.cmd."); }
                list.Children.Add(b);
            };
            pick("commits", "New commits", "Pull and build every change pushed to the branch", Updater.Root != null);
            pick("releases", "New releases", "Download each released version from GitHub", true);
            pick("off", "Off", "Don't check", true);
            var sep = new Border { Height = 1, Margin = new Thickness(6, 4, 6, 4) };
            sep.SetResourceReference(Border.BackgroundProperty, "Border");
            list.Children.Add(sep);
            var check = new Button { Theme = Ui.Theme("Row"), Content = Ui.Row(10, Ui.Icon("refresh", 16, "Muted"), Ui.Text("Check now", 13, "Text")), IsEnabled = channel != "off" };
            check.Click += delegate
            {
                close();
                settings.skipUpdate = null;   // asked by hand: show what's there
                CheckForUpdate(true);
                Render();
                WhenChecked();
            };
            list.Children.Add(check);
            var card = Ui.Panel(list, 6, "Panel", "Line");
            card.Margin = new Thickness(12, 4, 12, 12);
            card.BoxShadow = Ui.Shadow();
            close = Ui.ShowPopup(anchor, card, PlacementMode.TopEdgeAlignedLeft);
        }

        // After "Check now": say so when there's nothing new (an update shows as the strip).
        async void WhenChecked()
        {
            while (checkingUpdate) await Task.Delay(200);
            var u = update;
            if (u == null || u.Available || updating != null || updated) return;
            if (u.Error != null) Dialogs.Info(this, "Couldn't check for updates", u.Error);
            else Dialogs.Info(this, "DandyPicker is up to date", u.Release
                ? "This is " + Updater.Version + ". The newest release is " + u.Tag + "."
                : "This was built from the newest commit on " + u.Upstream + ".");
        }

        Control UpdateStrip()
        {
            if (updating != null)
                return Ui.Banner("Info", Ui.Text(updating, 14, "Text", FontWeights.Medium));
            if (updated)
            {
                var restart = Ui.Btn("Restart now", delegate { Program.Restart(this); }, "BtnPrimary");
                return Ui.Banner("Info", Ui.Stack(2,
                    Ui.Text("DandyPicker is updated", 14, "OkText", FontWeights.SemiBold),
                    Ui.Text("Restart it to use the new version.", 12.5, "Sub")), restart);
            }
            var u = update;
            if (u == null || !u.Available || u.Key == settings.skipUpdate) return null;
            string head, sub;
            if (u.Release)
            {
                head = "DandyPicker " + u.NewVersion + " is out (this is " + Updater.Version + ")";
                sub = u.Changes.Count > 0 ? string.Join(" · ", u.Changes.Take(3)) + (u.Changes.Count > 3 ? " · ..." : "") : u.ReleaseName ?? u.Tag;
            }
            else
            {
                head = u.Behind > 0 ? u.Behind + " new change" + (u.Behind > 1 ? "s" : "") + " for DandyPicker on " + u.Upstream
                    : "This DandyPicker is older than your checkout";
                sub = u.Changes.Count > 0 ? string.Join(" · ", u.Changes.Take(3).Select(c => c.Contains(' ') ? c.Substring(c.IndexOf(' ') + 1) : c)) + (u.Changes.Count > 3 ? " · ..." : "")
                    : "Rebuild to pick up what's checked out.";
            }
            var go = Ui.Btn(u.Release || u.Behind > 0 ? "Update..." : "Rebuild...", AskToUpdate, "BtnPrimary");
            var later = Ui.Btn("Not now", delegate
            {
                settings.skipUpdate = u.Key;   // asks again once there's something newer
                try { settings.Save(); } catch { }
                Render();
            });
            later.Tip("Hide this until there's something newer");
            return Ui.Banner("Info", Ui.Stack(2, Ui.Text(head, 14, "Text", FontWeights.SemiBold), Ui.Text(sub, 12.5, "Sub")), later, go);
        }

        async void AskToUpdate()
        {
            var u = update;
            if (u == null) return;
            var msg = new System.Text.StringBuilder();
            if (u.Release)
            {
                msg.Append("DandyPicker downloads ").Append(u.Tag).Append(" from github.com/").Append(Updater.Repo).Append(", checks it, and puts it in place of this DandyPicker.exe (").Append(Updater.Version).Append(").\n");
                if (u.Changes.Count > 0)
                {
                    msg.Append("\nWhat's new:\n");
                    foreach (var c in u.Changes.Take(10)) msg.Append("•  ").Append(c).Append('\n');
                }
                if (!Dialogs.Ask(this, "Update to " + u.NewVersion + "?", msg.ToString().TrimEnd(), "Download and update", "Cancel", true)) return;
            }
            else if (!AskToBuild(u, msg)) return;
            await RunUpdate(u);
        }

        bool AskToBuild(UpdateInfo u, System.Text.StringBuilder msg)
        {
            if (u.Behind > 0) msg.Append("DandyPicker pulls ").Append(u.Behind).Append(" new commit").Append(u.Behind > 1 ? "s" : "").Append(" into ").Append(u.Root).Append(" (fast-forward only), ");
            else msg.Append("The checkout at ").Append(u.Root).Append(" is newer than this .exe. DandyPicker ");
            msg.Append("builds it as build.cmd does, and puts the new DandyPicker.exe in place. Building takes a minute and needs the .NET 10 SDK.\n");
            if (u.Changes.Count > 0)
            {
                msg.Append("\nWhat's new:\n");
                foreach (var c in u.Changes.Take(10)) msg.Append("•  ").Append(c.Contains(' ') ? c.Substring(c.IndexOf(' ') + 1) : c).Append('\n');
                if (u.Changes.Count > 10 || u.Behind > 10) msg.Append("•  ...and more\n");
            }
            if (u.Behind > 0 && u.Ahead > 0)
            {
                Dialogs.Info(this, "Can't update by itself", u.Branch + " has " + u.Ahead + " commit(s) of its own that " + u.Upstream + " doesn't have, so it can't simply move forward. Merge or rebase it yourself, then build with build.cmd.");
                return false;
            }
            if (u.Dirty > 0) msg.Append("\n").Append(u.Dirty).Append(" file(s) in the checkout have changes that aren't committed. They stay as they are and are built in too.\n");
            return Dialogs.Ask(this, u.Behind > 0 ? "Update DandyPicker?" : "Rebuild DandyPicker?", msg.ToString().TrimEnd(), u.Behind > 0 ? "Update and rebuild" : "Rebuild", "Cancel", true);
        }

        async Task RunUpdate(UpdateInfo u)
        {
            string err = null;
            updating = "Starting the update...";
            Render();
            ShowNotices();   // its progress
            try
            {
                await Task.Run(() => Updater.Apply(u, text => Dispatcher.UIThread.Post(() => { updating = text; Render(); })));
            }
            catch (Exception e) { err = e.Message; }
            updating = null;
            if (err != null)
            {
                Render();
                Dialogs.Info(this, "The update didn't work", err + "\n\nThis DandyPicker.exe wasn't replaced and keeps running. The full output is in " + Updater.LogFile + ".");
                CheckForUpdate(true);
                return;
            }
            updated = true;
            Render();
            if (Dialogs.Ask(this, "DandyPicker is updated", "Restart it now to use the new version?", "Restart now", "Later", true)) Program.Restart(this);
        }

        // "N shared chats are out of sync", with a way to the list.
        Control SyncStrip()
        {
            var n = outOfSync.Count;
            var auto = outOfSync.Count(s => s.Auto);
            string names = string.Join(", ", outOfSync.Take(3).Select(s => "“" + Sessions.Cut(s.Title, 40) + "”")) + (n > 3 ? " and " + (n - 3) + " more" : "");
            string sub = auto == n ? "Each is kept in sync automatically and catches up once the profiles behind are closed."
                : auto > 0 ? auto + " of them catch up on their own once the profiles behind are closed." : names;
            var review = Ui.Btn("Review", delegate { ShowSessions(null, true); }, "BtnPrimary");
            var strip = Ui.Banner("Warn", Ui.Stack(2,
                Ui.Text(n + (n == 1 ? " shared chat is" : " shared chats are") + " out of sync", 14, "WarnText", FontWeights.SemiBold),
                Ui.Text(sub, 12.5, "WarnText")), review);
            // the whole strip is a way in, not just the button
            var b = new Button { Theme = Ui.Theme("Bare"), Content = strip, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            b.Tip(names);
            b.Click += delegate { ShowSessions(null, true); };
            return b;
        }

        void CreateShortcut(Profile p)
        {
            Dialogs.Info(this, "Shortcut created", "It's on your desktop as " + Profiles.CreateShortcut(p) + ".");
        }
    }
}
