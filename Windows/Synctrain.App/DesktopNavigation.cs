// Copyright (C) 2026 Gordon. SPDX-License-Identifier: MPL-2.0
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json.Nodes;
using Windows.ApplicationModel;

namespace Synctrain_App;

public sealed partial class MainPage
{
    private readonly JsonObject catalog = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "catalog.json")))!.AsObject();
    private bool folderShortcutsExpanded = true;
    private bool savingEditor;
    private bool loadingEditor;
    private bool closeRequested;
    private Func<bool>? editorChanged;
    private readonly List<(string ID, string Name)> folderShortcuts = [];

    private string CatalogTitle(string route)
    {
        if (route == "settings") return "Settings";
        var settings = route.StartsWith("settings:", StringComparison.Ordinal);
        var id = settings ? route[9..] : route;
        return catalog[settings ? "settings" : "destinations"]!.AsArray().FirstOrDefault(item => S(item, "id") == id)?["title"]?.ToString() ?? "Overview";
    }

    private void BuildNavigation()
    {
        (string Route, IconElement Icon)[] destinations =
        [
            ("overview", new SymbolIcon(Symbol.Home)),
            ("folders", new SymbolIcon(Symbol.Folder)),
            ("files", new SymbolIcon(Symbol.Document)),
            ("activity", new SymbolIcon(Symbol.Switch)),
            ("remoteAccess", new SymbolIcon(Symbol.World)),
            ("devices", new FontIcon { Glyph = "\uEA6C", FontSize = 16 }) // Fluent Devices3
        ];
        foreach (var (route, icon) in destinations)
        {
            var item = NavigationItem(route, CatalogTitle(route), icon);
            AutomationProperties.SetAutomationId(item, "navigation." + route);
            Navigation.MenuItems.Add(item);
        }
        Navigation.PaneOpened += (_, _) => UpdateFolderNavigation();
        Navigation.PaneClosed += (_, _) => UpdateFolderNavigation();
        UpdateNavigation();
    }

    private static NavigationViewItem NavigationItem(string route, string title, IconElement icon)
    {
        var item = new NavigationViewItem { Content = title, Tag = route, Icon = icon };
        AutomationProperties.SetName(item, title);
        return item;
    }

    private NavigationViewItem FileNavigationItem => Navigation.MenuItems.OfType<NavigationViewItem>().First(item => (string)item.Tag == "files");

    private void UpdateFolderNavigation()
    {
        var files = FileNavigationItem;
        // The collapsed rail opens Browse Files directly. Folder shortcuts appear in the labeled pane.
        var shortcuts = Navigation.IsPaneOpen ? folderShortcuts : [];
        if (files.MenuItems.Cast<NavigationViewItem>().Select(item => ((string)item.Tag, (string)item.Content))
            .SequenceEqual(shortcuts.Select(folder => ("folder:" + folder.ID, folder.Name)))) return;

        if (files.MenuItems.Count > 0) folderShortcutsExpanded = files.IsExpanded;
        files.MenuItems.Clear();
        foreach (var folder in shortcuts)
            files.MenuItems.Add(NavigationItem("folder:" + folder.ID, folder.Name, new SymbolIcon(Symbol.Folder)));
        if (files.MenuItems.Count > 0) files.IsExpanded = folderShortcutsExpanded;
    }

    private static bool IsSettingsRoute(string route) => route == "settings" || route.StartsWith("settings:", StringComparison.Ordinal);

    private void SelectPage(string route)
    {
        if (IsSettingsRoute(route) && !IsSettingsRoute(page)) appRoute = page;
        page = route;
        SelectNavigationItem();
    }

    private void SelectNavigationItem()
    {
        var route = page == "history" ? "files" : page;
        Navigation.SelectedItem = IsSettingsRoute(page)
            ? Navigation.SettingsItem
            : Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item => (string)item.Tag == route);
    }

    private void UpdateNavigation()
    {
        foreach (var item in Navigation.MenuItems.OfType<NavigationViewItem>())
            item.Visibility = NavigationEntry((string)item.Tag) is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateFolderNavigation();
        SelectNavigationItem();
    }

    private void SettingsHome()
    {
        Command("Back", Symbol.Back, () => NavigateTo(appRoute));
        var categories = new StackPanel { Spacing = 8, MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var category in catalog["settings"]!.AsArray())
        {
            var id = S(category, "id");
            if (NavigationEntry(id) is null) continue;
            var title = S(category, "title");
            var button = ActionButton(title, () => NavigateTo("settings:" + id));
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            categories.Children.Add(button);
        }
        Body.Children.Add(categories);
    }

    private bool AvailableSection(JsonNode? item) =>
        (item?["platforms"] is not JsonArray platforms || platforms.Any(value => value?.ToString() == "windows")) &&
        (S(item,"capability") is "always" or "" || S(item,"capability") == S(status,"mode"));

    private JsonNode? NavigationEntry(string id)
    {
        var destination = catalog["destinations"]!.AsArray().FirstOrDefault(item => S(item,"id") == id);
        if (destination is not null) return AvailableSection(destination) ? destination : null;
        var category = catalog["settings"]!.AsArray().FirstOrDefault(item => S(item,"id") == id);
        return category?["sections"]!.AsArray().Any(AvailableSection) == true ? category : null;
    }

    private async Task LoadFolderShortcuts(string mode)
    {
        var values = await Call(mode == "files" ? "files.children" : "engine.folders", mode == "files" ? new { Parent = 0 } : null);
        folderShortcuts.Clear();
        foreach (var item in values?.AsArray() ?? [])
        {
            var id = mode == "files" ? S(item, "Item") : S(item, "ID");
            var name = mode == "files" ? S(item, "Name") : S(item, "Label");
            folderShortcuts.Add((id, string.IsNullOrEmpty(name) ? id : name));
        }
        folderShortcuts.Sort((first, second) => { var order=StringComparer.OrdinalIgnoreCase.Compare(first.Name,second.Name);return order!=0?order:StringComparer.Ordinal.Compare(first.ID,second.ID); });
    }

    private async Task<bool> MayLeaveEditor(Action? beforeDiscardPrompt = null)
    {
        if (savingEditor) return false;
        if (editorChanged?.Invoke() != true) return true;
        beforeDiscardPrompt?.Invoke();
        return await Confirm("Discard unsaved changes?", "The changes on this page have not been saved.");
    }

    public async Task<bool> CanClose(Action? beforeDiscardPrompt = null)
    {
        if (closeRequested) return false;
        closeRequested = true;
        try {
            var accepted = false;
            await Run(async () =>
            {
                if (!await MayLeaveEditor(beforeDiscardPrompt)) return;
                if (editorToken is not null)
                {
                    await CloseEditor();
                    await Refresh();
                }
                accepted = true;
            });
            return accepted;
        }
        finally { closeRequested = false; }
    }

    private async Task SettingsCategory(string id, string mode)
    {
        var category = catalog["settings"]!.AsArray().First(item => S(item, "id") == id)!;
        foreach (var section in category["sections"]!.AsArray())
        {
            if (!AvailableSection(section)) continue;
            var title = S(section, "title");
            var capability = S(section, "capability");
            Text(title, true);
            if (capability != "always" && capability != mode)
            {
                Text("Available in " + capability + " mode. Change the operating mode in General.");
                continue;
            }
            try { await CatalogSetting(S(section, "action"), title, mode); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { Text("This section is unavailable: " + error.Message); }
        }
    }

    private async Task CatalogSetting(string action, string title, string mode)
    {
        switch (action)
        {
            case "name":
                Body.Children.Add(ActionButton("Change device name…", async () => { var name = await Input("Device Name", "Name shown to other devices"); if (name is not null) { await Call("desktop.engine.action", new { Action = "name", Name = name }); await Refresh(); } }));
                break;
            case "mode":
                Text("Current mode: " + (mode == "files" ? "Files" : mode=="synchronize" ? "Synchronize" : "Unavailable"));
                if(statusFailure is not null) { Text("Reconnect to the background service to change modes."); break; }
                Body.Children.Add(ActionButton(mode == "files" ? "Switch to Synchronize…" : "Switch to Files…", async () => { if (await Confirm("Switch modes?", "Pending changes must reach their gateway first. Existing synchronized folders stay on disk.")) await SetMode(mode == "files" ? "synchronize" : "files"); }));
                break;
            case "startup": await StartupSetting(); break;
            case "presence": Text("Closing the window leaves Synctrain running in the notification area. Use Quit and Stop to stop the background agent."); break;
            case "previews":
                Text("Browse files with native image and media previews. Use the file list’s filter to find items.");
                Body.Children.Add(ActionButton("Browse Files", async () => { page = "files"; await Refresh(); })); break;
            case "storage":
                var storage = await Call("files.storage");
                Text($"Download cache: {N(storage, "used") / 1048576.0:N1} MiB of {N(storage, "budget") / 1048576.0:N0} MiB");
                Text("Kept files and pending edits are retained independently of the disposable cache.");
                Body.Children.Add(ActionButton("Change cache budget…", async () => { var value = await Input("Cache Budget", "MiB of unpinned files to keep", (N(storage, "budget") / 1048576).ToString()); if (value is not null) { await Call("files.budget", new { Budget = checked(long.Parse(value) * 1048576) }); await Refresh(); } })); break;
            case "locations": Text(S(status, "root")); Body.Children.Add(ActionButton("Choose Explorer location…", ChooseLocation)); break;
            case "fileManager": Text("Windows Cloud Files provides on-demand access, offline availability, thumbnails, and Previous Versions in File Explorer."); break;
            case "menuAccess": Text("Open Synctrain from the notification area. Folder actions are available in File Explorer."); break;
            case "mcp": await AssistantSetting(); break;
            case "gui": await EngineAccessSetting(); break;
            case "policy": Text("Automatic pausing is not currently supported by the Windows backend. Pause and Resume are available on Overview."); break;
            case "resources": Body.Children.Add(ActionButton(title, () => EditSettings("engine"))); break;
            case "configuration":
                if(S(status,"configuration").Length>0)Text(S(status,"configuration"));
                Body.Children.Add(ActionButton("Export configuration…", async () => { var path = await PickSave("config.xml"); if (path is not null) await Call("desktop.configuration.export", new { Path = path }); }));
                Body.Children.Add(ActionButton("Import existing configuration…", ImportHome)); break;
            case "advanced":
                Body.Children.Add(ActionButton("Expert engine options", () => EditSettings("advanced/options")));
                Body.Children.Add(ActionButton("LDAP authentication", () => EditSettings("advanced/ldap"))); break;
            case "logs": Body.Children.Add(ActionButton(title, Diagnostics)); break;
            case "versions":
                if (Synctrain_App.Services.HostClient.IsolatedTest) Text("Synctrain for Windows · isolated Debug window");
                else { var version = Package.Current.Id.Version; Text($"Synctrain for Windows {version.Major}.{version.Minor}.{version.Build}.{version.Revision}"); }
                Text("ARM64 and x64 · Windows Cloud Files");
                if(mode=="synchronize")Text("Syncthing "+S(await Call("desktop.engine.status"),"engineVersion"));
                else Text("The engine runs on the gateway in Files mode.");
                break;
            case "support": Body.Children.Add(ActionButton("Support and source", () => OpenPath("https://github.com/gordon8214/syncthing-tools"))); break;
            case "licenses": Body.Children.Add(ActionButton("Open-source notices", () => OpenPath(Path.Combine(AppContext.BaseDirectory, "GoNotices.html")))); break;
            default: Body.Children.Add(ActionButton(title, () => EditSettings(action))); break;
        }
    }

    private async Task EngineAccessSetting()
    {
        var engine = await Call("desktop.engine.status");
        var confirmed = B(engine, "guiEnabled");
        var toggle = new ToggleSwitch { Header = "Enable Web GUI and REST API", IsOn = confirmed };
        toggle.Toggled += async (_, _) => {
            var desired = toggle.IsOn;
            if (desired == confirmed) return;
            toggle.IsOn = confirmed; toggle.IsEnabled = false;
            try { await Run(async () => {
                await Call("desktop.engine.action", new { Action = "gui", Enabled = desired });
                confirmed = desired; toggle.IsOn = confirmed;
                if (await Confirm("Restart required", "Restart the engine to apply the access change?")) await EngineAction("restart");
            }); } finally { toggle.IsEnabled = true; }
        };
        Body.Children.Add(toggle);
        Body.Children.Add(ActionButton("Authentication and connection settings…", () => EditSettings("gui")));
    }

    private async Task StartupSetting()
    {
        if (Synctrain_App.Services.HostClient.IsolatedTest) { Text("Login startup is disabled for this isolated test window."); return; }
        var startup = await StartupTask.GetAsync("SynctrainStartup");
        var confirmed = startup.State == StartupTaskState.Enabled;
        var toggle = new ToggleSwitch { Header = "Launch at login", IsOn = confirmed };
        toggle.Toggled += async (_, _) => {
            var desired = toggle.IsOn;
            if (desired == confirmed) return;
            toggle.IsOn = confirmed; toggle.IsEnabled = false;
            try { await Run(async () => {
                if (desired) { if (await startup.RequestEnableAsync() != StartupTaskState.Enabled) throw new InvalidOperationException("Enable Synctrain in Windows Settings → Apps → Startup."); }
                else startup.Disable();
                confirmed = desired; toggle.IsOn = confirmed;
            }); } finally { toggle.IsEnabled = true; }
        };
        Body.Children.Add(toggle);
    }

    private async Task AssistantSetting()
    {
        var settings = await Call("mcp.settings");
        var confirmed = B(settings, "enabled");
        var toggle = new ToggleSwitch { Header = "Enable MCP", IsOn = confirmed };
        toggle.Toggled += async (_, _) => {
            var desired = toggle.IsOn;
            if (desired == confirmed) return;
            toggle.IsOn = confirmed; toggle.IsEnabled = false;
            try { await Run(async () => { var updated = await Call("mcp.settings", new { enabled = desired }); confirmed = B(updated, "enabled"); toggle.IsOn = confirmed; }); }
            finally { toggle.IsEnabled = true; }
        };
        Body.Children.Add(toggle);
        Text("Connected assistants have full management access, including changing settings and deleting accessible files. Changes can propagate to other devices.");
        Body.Children.Add(new TextBox { Text = "{\"mcpServers\":{\"synctrain\":{\"command\":\"synctrain-mcp.exe\"}}}", IsReadOnly = true, TextWrapping = TextWrapping.Wrap });
    }

    private async Task HistoryPage()
    {
        Command("Back to Browse Files", Symbol.Back, () => NavigateTo("files"));
        Text("Previous Versions", true);
        Body.Children.Add(ActionButton("Choose a File", async () => { page = "files"; await Refresh(); }));
        Text("Choose Previous Versions from a file’s actions. Deleted files are available from their synchronized folder.");
        Body.Children.Add(ActionButton("Manage History Sources", HistorySources));
    }

    private async Task ActivityPage(string mode)
    {
        Text("Transfers", true);
        // Transfers change in place every second; the other sections build the page again when what they show changes
        Func<JsonNode?, bool, Task<bool>> update;
        if (mode == "files")
        {
            var transfers = new ProgressList("No recent transfers");
            async Task Load() { var current = await Call("files.transfers"); transfers.Show(FileTransferGroups(current), MoreTransfers(current)); }
            var polling = await FirstTransfers(Load, transfers.Element);
            Text("Pending Changes", true); var pending = await Pending();
            Text("Errors", true);
            var issues = status?["projectionIssues"]?.ToJsonString() ?? "";
            foreach (var issue in status?["projectionIssues"]?.AsArray() ?? []) Text(S(issue, "Name") + ": " + S(issue, "Reason"));
            update = async (next, changed) => {
                if ((next?["projectionIssues"]?.ToJsonString() ?? "") != issues) return false;
                // Transfers that couldn't be loaded are tried again when anything changes
                if (!polling) return !changed;
                await Load();
                return !changed || PendingShape(await Call("files.pending")) == pending;
            };
        }
        else
        {
            var downloads = new ProgressList("Not downloading", "Currently no files are being downloaded from other devices.");
            var uploads = new ProgressList("Not uploading", "Currently no files are being sent to other devices.");
            var totals = new TransferSummary(null);
            var sending = new TransferSummary(null);
            void Show(JsonNode? transfers) {
                totals.Show(new JsonObject { ["Download"] = transfers?["Download"]?.DeepClone() }); downloads.Show(DownloadGroups(transfers));
                sending.Show(new JsonObject { ["Upload"] = transfers?["Upload"]?.DeepClone() }); uploads.Show(UploadGroups(transfers));
            }
            var section = new StackPanel { Spacing = 12 };
            foreach (var element in new UIElement[] { Subheading("Downloads"), totals.Element, downloads.Element, Subheading("Uploads"), sending.Element, uploads.Element }) section.Children.Add(element);
            var polling = await FirstTransfers(async () => Show(await Call("desktop.engine.transfers")), section);
            update = async (_, changed) => {
                // Transfers that couldn't be loaded are tried again when anything changes
                if (!polling) return !changed;
                // Speeds need samples while anything moves, even between engine events
                if (changed || downloads.Count + uploads.Count > 0) Show(await Call("desktop.engine.transfers"));
                return true;
            };
            Body.Children.Add(ActionButton("Folder Errors", async () => { page = "folders"; await Refresh(); }));
            Text("Activity Log", true); Body.Children.Add(ActionButton("Activity Log", ShowLogs));
        }
        Text("Recovery", true); var captures = await RecoveredCaptures();
        Live(async (next, changed) => await update(next, changed) && (!changed || (await Call("recovery.captures"))?.ToJsonString() == captures));
    }

    private static TextBlock Subheading(string text)
    {
        var heading = new TextBlock { Text = text, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        return heading;
    }

    // The first load of the transfers adds what shows them; when it fails, the rest of the page is still built
    private async Task<bool> FirstTransfers(Func<Task> load, UIElement element)
    {
        try { await load(); Body.Children.Add(element); return true; }
        catch (OperationCanceledException) when (ViewChanged) { throw; }
        catch (Exception error) { Text("Transfers are unavailable: " + error.Message); return false; }
    }
}
