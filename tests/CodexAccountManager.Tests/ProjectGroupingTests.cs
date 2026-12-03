using CodexAccountManager.Core;
using System.Text.Json;

internal static class ProjectGroupingTests
{
    public static void Register(List<(string Name, Func<Task> Run)> tests, string root)
    {
        void Test(string name, Action run) => tests.Add((name, () => { run(); return Task.CompletedTask; }));
        string Home() { var path = Path.Combine(root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
        static void Check(bool value, string message) { if (!value) throw new Exception(message); }
        static CatalogSession Chat(string path, string? project = null, string title = "Chat") =>
            new(Guid.NewGuid().ToString(), title, path, DateTime.UtcNow, project);

        Test("current project groups pending Desktop assignments and CLI chats across overlapping roots", () =>
        {
            var home = Home(); var path = Path.Combine(home, "Thiet ke mach"); var nested = Path.Combine(path, "IO-lite-pro");
            Directory.CreateDirectory(nested);
            var sessions = Enumerable.Range(0, 18).Select(_ => Chat(path)).Append(Chat(path)).ToArray();
            using var db = new NativeSqlite(Path.Combine(home, ".codex-global-state.sqlite"), write: true, create: true);
            db.Query("CREATE TABLE settings(scope TEXT,key TEXT,value TEXT,PRIMARY KEY(scope,key))");
            void Set(string key, object value) => db.Query("INSERT INTO settings VALUES('global',?,?)", key, JsonSerializer.Serialize(value));
            Set("thread-project-assignments", sessions.Take(18).ToDictionary(s => s.Id, s => new { projectId = "legacy" }));
            Set("app-server-project-id-by-legacy-project-id-by-host", new Dictionary<string, object> { ["local:" + home] = new { legacy = "design" } });
            Set("electron-owner-value:app-server-projects-migration-by-host:fixture", new Dictionary<string, object> {
                ["local:" + home] = new { pendingThreadAssignmentIds = sessions.Take(18).Select(s => s.Id).ToArray() } });
            var projects = new CodexProject[] { new("biomass", "Biomass", [Path.Combine(home, "biomass"), path]),
                new("io", "IOeasy", [Path.Combine(home, "io"), path]), new("design", "Thiết kế mạch VSYS", [path, nested]) };
            var catalog = WorkspaceCatalogService.Build(home, sessions, currentProjects: projects);
            var design = catalog.Projects.Single(p => p.ProjectId == "design");
            Check(catalog.Projects.Count == 3 && design.Name == "Thiết kế mạch VSYS" && design.SessionCount == 19,
                "Desktop project split into folder rows");
            Check(design.Directory == path && design.RootDirectories.SequenceEqual(new[] { path, nested }), "New-chat root changed");
            Check(catalog.Sessions.All(design.Contains) && catalog.Projects.Where(p => p.ProjectId != "design").All(p => p.SessionCount == 0),
                "Shared auxiliary root duplicated chats across projects");
            Check(JsonSerializer.Serialize(sessions.OrderBy(s => s.Id), AutomationPipe.Json)
                == JsonSerializer.Serialize(catalog.Sessions.OrderBy(s => s.Id), AutomationPipe.Json), "Grouping changed session response fields");
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(design, AutomationPipe.Json));
            Check(json.RootElement.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(
                new[] { "directory", "lastUsedUtc", "sessionCount", "exists", "name" }.Order()), "Project response fields changed");
            Check(WorkspaceCatalogService.Build(home, sessions, currentProjects: projects.Reverse().ToArray()).Sessions.All(design.Contains),
                "API order changed inference");
        });

        Test("project identity wins over shared cwd and names without hiding unassigned chats", () =>
        {
            var home = Home(); var outside = Path.Combine(home, "outside"); Directory.CreateDirectory(outside);
            var sessions = new[] { Chat(home, "a"), Chat(home, "b"), Chat(outside, "a"), Chat(home), Chat(home, "deleted"),
                Chat(home) with { IsProjectless = true } };
            var catalog = WorkspaceCatalogService.Build(home, sessions, currentProjects: [new("a", "Same name", [home]), new("b", "Same name", [home])]);
            Check(catalog.Projects.Count == 3, "Same-name projects merged or ambiguous folder hidden");
            Check(catalog.Projects.Single(p => p.ProjectId == "a").SessionCount == 2, "Explicit assignment outside roots lost");
            Check(catalog.Projects.Single(p => p.ProjectId == "b").SessionCount == 1, "Shared cwd crossed project membership");
            Check(catalog.Projects.Single(p => p.ProjectId is null).SessionCount == 2, "Unknown/ambiguous projects guessed");
            foreach (var session in catalog.Sessions)
                Check(catalog.Projects.Count(p => p.Contains(session)) == (session.IsProjectless ? 0 : 1), "Chat duplicated or hidden");
        });

        Test("project grouping prefers dedicated roots and preserves missing session paths", () =>
        {
            var home = Home(); var offline = Path.Combine(home, "offline");
            var catalog = WorkspaceCatalogService.Build(home, [Chat(home), Chat(offline, "multi")],
                currentProjects: [new("multi", "Multi", [offline, home]), new("single", "Single", [home])]);
            Check(catalog.Projects.Single(p => p.ProjectId == "single").SessionCount == 1, "Dedicated root did not win cwd inference");
            var multi = catalog.Projects.Single(p => p.ProjectId == "multi");
            Check(multi.Exists && multi.Directory == home && multi.SessionCount == 1, "Available secondary root not usable for New chat");
            Check(catalog.Sessions.Single(s => s.ProjectId == "multi").WorkingDirectory == offline, "Missing cwd rewritten to project root");
        });

        Test("project without roots retains explicitly assigned chats with no cwd", () =>
        {
            var home = Home(); var chat = new CatalogSession(Guid.NewGuid().ToString(), "Unresolved cwd", null, DateTime.UnixEpoch, "a");
            var catalog = WorkspaceCatalogService.Build(home, [chat], currentProjects: [new("a", "Empty roots", [])]);
            Check(catalog.Projects.Single().Contains(catalog.Sessions.Single()) && catalog.Projects[0].SessionCount == 1
                && !catalog.Projects[0].Exists, "Rootless project hid its assigned chat");
        });

        Test("grouped picker searches secondary roots and refresh preserves project and resume target", () =>
        {
            var home = Home(); var first = Path.Combine(home, "first"); var second = Path.Combine(home, "secondary");
            Directory.CreateDirectory(first); Directory.CreateDirectory(second);
            var selected = Chat(second, "b", "Selected secondary chat") with { UpdatedUtc = DateTime.UnixEpoch };
            var sessions = new[] { Chat(first, "a"), Chat(first, "b"), selected };
            var renamed = false;
            WorkspaceCatalog Load() => WorkspaceCatalogService.Build(home, sessions, currentProjects:
                [new("a", "A", [first]), new("b", renamed ? "Renamed" : "B", renamed ? [second, first] : [first, second])]);
            Picker(Load, (form, controls, ready) =>
            {
                var projects = controls.OfType<ListBox>().Single(l => l.Items.OfType<SessionProject>().Any());
                projects.SelectedItem = projects.Items.OfType<SessionProject>().Single(p => p.ProjectId == "b");
                var chats = controls.OfType<ListBox>().Single(l => l.Items.OfType<CatalogSession>().Any());
                Check(chats.Items.Count == 2, "Project picker filtered by cwd instead of membership");
                chats.SelectedItem = chats.Items.OfType<CatalogSession>().Single(s => s.Id == selected.Id);
                renamed = true; controls.OfType<Button>().Single(b => b.Text == "Refresh").PerformClick(); ready();
                Check(((SessionProject)projects.SelectedItem!).ProjectId == "b" && ((CatalogSession)chats.SelectedItem!).Id == selected.Id,
                    "Refresh switched projects or selected chat when root/name changed");
                controls.OfType<TextBox>().Single().Text = "secondary";
                Check(projects.Items.Count == 1 && chats.Items.Count == 2, "Secondary-root search hid project chats");
                controls.OfType<TextBox>().Single().Text = "Selected secondary";
                Check(chats.Items.Count == 1, "Chat title search ignored grouped membership");
                controls.OfType<Button>().Single(b => b.Text == "Resume chat").PerformClick();
                Check(form.Selection?.SessionId == selected.Id && form.Selection.Directory == second, "Resume used group root instead of chat cwd");
            });
        });

        Test("grouped picker checks selected chat availability independently of the project root", () =>
        {
            var home = Home(); var offline = Path.Combine(home, "missing"); var outside = Home();
            var missing = Chat(offline, "a"); var valid = Chat(outside, "b");
            WorkspaceCatalog Load() => WorkspaceCatalogService.Build(home, [missing, valid], currentProjects:
                [new("a", "A", [home]), new("b", "B", [offline])]);
            Picker(Load, (form, controls, ready) =>
            {
                var projects = controls.OfType<ListBox>().Single(l => l.Items.OfType<SessionProject>().Any());
                var resume = controls.OfType<Button>().Single(b => b.Text == "Resume chat");
                var create = controls.OfType<Button>().Single(b => b.Text == "New chat");
                projects.SelectedItem = projects.Items.OfType<SessionProject>().Single(p => p.ProjectId == "a");
                Check(create.Enabled && !resume.Enabled, "Available project enabled a missing chat cwd");
                projects.SelectedItem = projects.Items.OfType<SessionProject>().Single(p => p.ProjectId == "b");
                Check(!create.Enabled && resume.Enabled, "Missing project disabled an available assigned chat");
                resume.PerformClick();
                Check(form.Selection?.SessionId == valid.Id && form.Selection.Directory == outside, "Available assigned chat did not resume");
            });
        });
    }

    private static void Picker(Func<WorkspaceCatalog> load, Action<CodexAccountManager.ProjectPickerForm, Control[], Action> check)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var form = new CodexAccountManager.ProjectPickerForm("fixture", _ => Task.FromResult(load()));
                form.Opacity = 0; form.ShowInTaskbar = false;
                IEnumerable<Control> Descendants(Control parent) => parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
                void Ready()
                {
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (!form.Ready.IsCompleted && DateTime.UtcNow < deadline) { Application.DoEvents(); Thread.Sleep(10); }
                    if (!form.Ready.IsCompletedSuccessfully) throw new Exception("Picker did not finish loading");
                    Application.DoEvents();
                }
                form.Shown += (_, _) => form.BeginInvoke(new Action(() =>
                {
                    try { Ready(); check(form, Descendants(form).ToArray(), Ready); }
                    catch (Exception ex) { failure = ex; }
                    finally { form.Close(); }
                }));
                Application.Run(form);
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(30))) throw new Exception("Picker test timed out");
        if (failure is not null) throw failure;
    }
}
