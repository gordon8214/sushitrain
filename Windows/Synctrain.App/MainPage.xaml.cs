// Copyright (C) 2026 Gordon
// SPDX-License-Identifier: MPL-2.0
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Synctrain_App.Services;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Windows.ApplicationModel;
using Windows.Media.Core;

namespace Synctrain_App;

public sealed partial class MainPage : Page
{
    public event Action<string>? ModeChanged;
    private readonly HostClient host = new();
    private string page = "overview";
    private string appRoute = "overview";
    private JsonNode? status;
    private string? statusFailure;
    private int generation;
    private readonly Stack<long> parents = new();
    private long parent;
    private string? editorToken;
    private List<FileRow> fileRows = [];
    private string? syncFolder;
    private string syncPath="";
    private int activeOperations;
    private Func<Task>? detailRoute;
    private readonly Stack<Func<Task>> detailParents = new();
    private bool restoringDetail;
    private string detailMode="";
    // A shared reference carries generation changes back through awaited routes.
    private sealed class RenderOperation(int generation) { public int Generation = generation; }
    private readonly AsyncLocal<RenderOperation?> renderOperation=new();
    private void SetRenderGeneration(int value) {
        if(renderOperation.Value is {} operation)operation.Generation=value;
        else renderOperation.Value=new(value);
    }
    private string fileFilterScope="";
    private sealed record FileViewState(string Filter,string? Selection,double Offset,bool FilterFocused);
    private readonly Dictionary<string,FileViewState> fileStates=new();
    private readonly DispatcherTimer updates=new() { Interval=TimeSpan.FromSeconds(2) };

    public MainPage()
    {
        InitializeComponent();
        BuildNavigation();
        updates.Tick+=async(_,_)=>{
            if (activeOperations==0 && settingsQuery.Trim().Length>0) await LoadSettingsIndex(force:true);
            // A page with live progress follows the revision itself, updating in place
            if(activeOperations!=0 || editorToken is not null || status is null || LiveActive) return;
            await Run(async()=>{ var next=await Call("status"); if(S(next,"revision")!=S(status,"revision") || S(next,"mode")!=S(status,"mode")) await Refresh(); },clearError:false);
        };
        liveTimer.Tick+=async(_,_)=>await LiveTick();
        Loaded+=(_,_)=>{updates.Start();if(LiveActive)liveTimer.Start();}; Unloaded+=(_,_)=>{updates.Stop();liveTimer.Stop();};
        Loaded += async (_, _) => await Run(async () => { try { await host.EnsureRunning(); } catch (Exception error) { ShowError(error.Message); } await Refresh(); });
    }

    public void ShowError(string message) { Error.Message = message; Error.IsOpen = true; }
    public async Task PairLink(string link)
    {
        await Run(async () => {
            await host.EnsureRunning();
            var state = await Call("status");
            var uri=new Uri(link);
            if(uri.Scheme=="synctrain" && uri.Host=="versions") {
                var query=new Windows.Foundation.WwwFormUrlDecoder(uri.Query);
                if(S(state,"mode")!="files" || query.GetFirstValueByName("client")!=S(state,"clientID")) throw new InvalidOperationException("This file belongs to a different Files location.");
                var item=long.Parse(query.GetFirstValueByName("item"));if(item<=0) throw new InvalidOperationException("Invalid file identity.");
                status=state;await Versions(item);return;
            }
            if (S(state,"mode") != "files") { ShowError("Switch to Files mode to pair with a gateway."); return; }
            var confirmed = await Input("Pair with a gateway", "Pairing link", link);
            if (confirmed is not null) await Call("files.pair", new { Link=confirmed },600);
            page="remoteAccess";await Refresh();
        });
    }
    private static string S(JsonNode? value, string key) => value?[key]?.ToString() ?? "";
    private static long N(JsonNode? value, string key) => value?[key]?.GetValue<long>() ?? 0;
    private static bool B(JsonNode? value, string key) => value?[key]?.GetValue<bool>() ?? false;
    private async Task<JsonNode?> Call(string method,object? parameters=null,int seconds=60)
    {
        var result=await host.Call(method,parameters,livePoll.Value?Math.Min(seconds,LivePollSeconds):seconds);
        if(renderOperation.Value?.Generation!=generation) throw new OperationCanceledException("The view changed while its request was running.");
        return result;
    }
    private async Task Run(Func<Task> action,bool clearError=true)
    {
        var operation=new RenderOperation(generation);renderOperation.Value=operation;
        activeOperations++;
        try { if(clearError)Error.IsOpen = false; await action(); }
        catch (Exception error) { if(operation.Generation==generation){Error.Message = error.Message; Error.IsOpen = true;} }
        finally { activeOperations--; }
    }
    private async void Navigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (buildingNavigation) return;
        var next = args.IsSettingsSelected ? "settings:general" : (args.SelectedItem as NavigationViewItem)?.Tag?.ToString();
        // WinUI can report a cleared selection while rebuilding the navigation items.
        if (next is null || next == page) return;
        await Run(async () => {
            if (!await MayLeaveEditor()) { BuildNavigation(); return; }
            await CloseEditor();
            detailRoute = null; detailParents.Clear(); settingsResultsPage=false;
            if (next.StartsWith("folder:", StringComparison.Ordinal)) {
                if (S(status, "mode") == "files") { parent = long.Parse(next[7..]); parents.Clear(); parents.Push(0); }
                else { syncFolder = next[7..]; syncPath = ""; }
                page = "files";
            } else {
                if(next.StartsWith("settings:",StringComparison.Ordinal) && !page.StartsWith("settings:",StringComparison.Ordinal))appRoute=page;
                page = next;
            }
            BuildNavigation(); await Refresh();
        });
    }
    private Button ActionButton(string label, Func<Task> action)
    {
        var button = new Button { Content = label };
        button.Click += async (_, _) => await Run(action); return button;
    }
    private void Command(string label, Symbol symbol, Func<Task> action)
    {
        var button = new AppBarButton { Label = label, Icon = new SymbolIcon(symbol) };
        button.Click += async (_, _) => await Run(action); Commands.PrimaryCommands.Add(button);
    }
    private void Text(string text, bool title = false) => Body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = title ? 20 : 14, IsTextSelectionEnabled = true });
    private void Row(string title, string detail, params Button[] buttons) => StatusRow(title, detail, null, buttons);
    // A row with an element that updates in place below its detail
    private void StatusRow(string title, string detail, UIElement? state, params Button[] buttons)
    {
        var row = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 12) };
        row.Children.Add(new TextBlock { Text = title, FontSize = 18, TextWrapping = TextWrapping.Wrap });
        row.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        if (state is not null) row.Children.Add(state);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var button in buttons.Take(2)) actions.Children.Add(button);
        if(buttons.Length>2) {
            var more=new Button {Content="More"};var flyout=new Flyout();var remaining=new StackPanel {Spacing=8};foreach(var button in buttons.Skip(2))remaining.Children.Add(button);flyout.Content=remaining;more.Flyout=flyout;actions.Children.Add(more);
        }
        row.Children.Add(actions); Body.Children.Add(row);
    }
    private async Task<bool> Confirm(string title, string message) => await new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = message, PrimaryButtonText = "Continue", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close }.ShowAsync() == ContentDialogResult.Primary;
    private async Task<string?> Input(string title, string label, string value = "")
    {
        var box = new TextBox { Header = label, Text = value, MinWidth = 380 };
        var result = await new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = box, PrimaryButtonText = "Continue", CloseButtonText = "Cancel" }.ShowAsync();
        return result == ContentDialogResult.Primary ? box.Text : null;
    }
    private async Task Refresh()
    {
        var current = ++generation;SetRenderGeneration(current);
        try { status = await Call("status"); statusFailure=null; }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) { statusFailure=error.Message; status ??= new JsonObject { ["mode"]="unavailable" }; }
        if (current != generation) return;
        ShowBody(); Body.Children.Clear(); Commands.PrimaryCommands.Clear(); Heading.Text = CatalogTitle(page);
        Command("Refresh", Symbol.Refresh, Refresh);
        if(statusFailure is not null) ShowError("The background service is unavailable: " + statusFailure);
        var mode = S(status, "mode");
        ModeChanged?.Invoke(mode);
        if(statusFailure is null && detailRoute is not null && detailMode==mode) {
            restoringDetail=true; try { await detailRoute(); } finally { restoringDetail=false; } return;
        }
        detailRoute=null; detailParents.Clear();
        if (mode.Length == 0)
        {
            Text("Choose what this PC does", true);
            Text("Synchronize keeps full copies of your folders here. Files shows a gateway’s folders in File Explorer and fetches files when you open them.");
            Body.Children.Add(ActionButton("Synchronize", () => SetMode("synchronize")));
            Body.Children.Add(ActionButton("Files in Explorer", () => SetMode("files")));
            Text("Explorer location: "+S(status,"root"));Body.Children.Add(ActionButton("Choose Explorer location…",ChooseLocation));
            Body.Children.Add(ActionButton("Import existing Syncthing configuration…",ImportHome));return;
        }
        try { if(statusFailure is null) await LoadFolderShortcuts(mode); } catch (OperationCanceledException) { throw; } catch (Exception error) { ShowError(error.Message); }
        if (NavigationEntry(page.StartsWith("settings:",StringComparison.Ordinal) ? page[9..] : page) is null) {
            page = "overview";
            Heading.Text = CatalogTitle(page);
            ShowError("The previous page is unavailable in this mode. Overview is shown instead.");
        }
        BuildNavigation();
        _ = LoadSettingsIndex();
        if (settingsResultsPage) { ShowSettingsResults(); return; }
        if (page.StartsWith("settings:", StringComparison.Ordinal)) {
            var category = page[9..];
            // Search metadata owns its cache, independently of this page render.
            _ = LoadSettingsIndex();
            if (current != generation) return;
            await SettingsCategory(category, mode);
            return;
        }
        if(statusFailure is not null) { Text("Start the background service, then choose Refresh. Settings remains available."); return; }
        switch (page)
        {
            case "overview": await OverviewPage(mode); break;
            case "folders": if (mode == "files") await RemoteFolders(); else await SyncFolders(); break;
            case "devices": if (mode == "synchronize") await Devices(); else Text("Devices are managed by the gateway in Files mode."); break;
            case "files": if (mode == "files") await Browse(); else if(syncFolder is not null) await BrowseSync(syncFolder,syncPath); else await SyncFolders(); break;
            case "remoteAccess": if (mode == "files") await Gateways(); else await Gateway(); break;
            case "history": await HistoryPage(); break;
            case "activity": await ActivityPage(mode); break;
        }
    }
    private async Task SetMode(string mode) { await Call("mode.set", new { Mode = mode }, 150); parent = 0; parents.Clear(); await Refresh(); }
    private async Task EngineAction(string action, string? folder = null, string? device = null, string? id=null) { await Call("engine.action", new { Action = action, Folder = folder, Device = device,ID=id }); await Refresh(); }
    private static Task OpenPath(string path) { if (path.Length > 0) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); return Task.CompletedTask; }
    private async Task SyncFolders()
    {
        Command("Add folder", Symbol.Add, async () =>
        {
            var path = await PickFolder(); if (path is null) return;
            var id = await Input("Folder ID", "Use the same folder ID on devices sharing this folder", Guid.NewGuid().ToString("N")[..12]); if (id is null) return;
            await Call("engine.addFolder", new { ID = id, Path = path }); await Refresh();
        });
        var folders = await Call("engine.folders");
        var states = new Dictionary<string, FolderStatus>();
        foreach (var folder in folders?.AsArray() ?? [])
        {
            var id = S(folder, "ID");
            var state = new FolderStatus(); state.Show(folder); states[id] = state;
            StatusRow(S(folder, "Label") is { Length: > 0 } label ? label : id, S(folder, "Path"), state.Element,
                ActionButton("Details", () => FolderDetails(id)), ActionButton("Browse", () => BrowseSync(id, "")), ActionButton("Overview", () => EditSettings("basic/folder/" + id)), ActionButton("Synchronization", () => EditSettings("folder/" + id)), ActionButton("Reset Synchronization Settings…", () => EditSettings("reset/folder/" + id)), ActionButton("Versioning", () => EditSettings("versioning/" + id)), ActionButton("Share…",()=>ShareFolder(id)), ActionButton("Ignore patterns",()=>Ignores(id)), ActionButton("Deleted files",()=>DeletedFiles(id)), ActionButton("Errors",()=>FolderErrors(id)),
                ActionButton(B(folder, "Paused") ? "Resume" : "Pause", () => EngineAction(B(folder, "Paused") ? "resume" : "pause", id)),
                ActionButton("Rescan", () => EngineAction("rescan", id)),
                ActionButton("Open folder",()=>OpenPath(S(folder,"Path"))),
                ActionButton("Move…",async()=>{var target=await PickFolder();if(target is not null){await Call("engine.action",new { Action="relocate",Folder=id,Path=target },150);await Refresh();}}),
                ActionButton(B(folder,"Trash")?"Stop using Recycle Bin":"Use Recycle Bin",async()=>{await Call("engine.action",new { Action="trash",Folder=id,Enabled=!B(folder,"Trash") });await Refresh();}), ActionButton("Remove", async () => { if (await Confirm("Remove folder?", "The folder stays on this PC. Syncthing stops synchronizing it.")) await EngineAction("remove", id); }));
        }
        // States and synchronization progress change in place; anything the rows' buttons depend on builds the page again
        var shape = FoldersShape(folders);
        Live(async (_, changed) => {
            if (!changed && !states.Values.Any(state => state.Syncing)) return true;
            var current = await Call("engine.folders");
            if (FoldersShape(current) != shape) return false;
            foreach (var folder in current?.AsArray() ?? []) states[S(folder, "ID")].Show(folder);
            return true;
        });
    }
    private static string FoldersShape(JsonNode? folders) => string.Join("\n", folders?.AsArray().Select(folder => string.Join("\t", S(folder, "ID"), S(folder, "Label"), S(folder, "Path"), B(folder, "Paused"), B(folder, "Trash"))) ?? []);
    private async Task Devices()
    {
        Command("Add device", Symbol.Add, async () => { var id = await Input("Add device", "Syncthing device ID"); if (id is null) return; await Call("engine.addDevice", new { ID = id }); await Refresh(); });
        Text("Connection requests",true);
        foreach(var pending in (await Call("engine.pending"))?.AsArray()??[]) {
            var id=S(pending,"DeviceID");Row(S(pending,"Name"),id+"\n"+S(pending,"Address"),
                ActionButton("Add device",async()=>{await Call("engine.addDevice",new { ID=id });await Refresh();}),
                ActionButton("Ignore",()=>EngineAction("ignore",device:null,folder:null,id:id)));
        }
        Text("Devices",true);
        foreach (var device in (await Call("engine.devices"))?.AsArray() ?? [])
        {
            var id = S(device, "ID"); Row(S(device, "Name"), id + "\n" + (B(device, "Connected") ? "Connected" : "Disconnected"),
                ActionButton("Details", () => DeviceDetails(id)),
                ActionButton("Connection Settings", () => EditSettings("device/" + id)),
                ActionButton(B(device, "Paused") ? "Resume" : "Pause", () => EngineAction(B(device, "Paused") ? "resume" : "pause", device: id)),
                ActionButton("Remove", async () => { if (await Confirm("Remove device?", "This PC stops sharing folders with this device.")) await EngineAction("remove", device: id); }));
        }
    }
    private async Task CloseEditor() {
        if(editorToken is not string token) return;
        try { await Call("desktop.settings.close",new { Token=token }); }
        catch(OperationCanceledException) { throw; }
        catch(Exception error) { ShowError("The editor could not be released: " + error.Message); }
        // The user already chose Cancel or explicitly confirmed discarding the draft.
        editorToken=null; editorChanged=null;
    }
    private async Task EditSettings(string section, string? searchAnchor = null, string? searchField = null)
    {
        if (loadingEditor || !await MayLeaveEditor()) return;
        loadingEditor = true;
        JsonNode? editor;
        var ownerGeneration = ++generation;SetRenderGeneration(ownerGeneration);
        try {
            await CloseEditor();
            editor = await host.Call("desktop.settings.get", new { Section = section });
            if (ownerGeneration != generation) {
                await host.Call("desktop.settings.close", new { Token = S(editor, "Token") });
                return;
            }
        } finally { loadingEditor = false; }
        ShowBody(); Body.Children.Clear(); Commands.PrimaryCommands.Clear(); Heading.Text = "Settings";
        editorToken=S(editor,"Token");
        if (section.StartsWith("reset/", StringComparison.Ordinal))
        {
            Heading.Text = "Reset Synchronization Settings";
            Text("Restore built-in synchronization defaults. Folder location, direction, sharing, ignore patterns, and versioning stay unchanged. Review the settings, then choose Save.");
        }
        if (section.StartsWith("advanced/",StringComparison.Ordinal)) Text("These are expert settings. Incorrect values may damage your folder contents and stop synchronization.");
        FrameworkElement? searchControl = null;
        var values = new Dictionary<string, Func<string>>();
        var advancedFields = new StackPanel { Spacing = 12 };
        var advanced = new Expander
        {
            Header = "Advanced", Content = advancedFields, IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        foreach (var field in editor?["Fields"]?.AsArray() ?? [])
        {
            var key = S(field, "Path"); var label = S(field, "Label"); var value = S(field, "Value"); var enabled = !B(field, "IsReadOnly");
            var container = B(field, "IsAdvanced") ? advancedFields : Body;
            if (S(field, "Kind") == "bool") { var toggle = new ToggleSwitch { Header = label, IsOn = value == "true", IsEnabled = enabled }; container.Children.Add(toggle); values[key] = () => toggle.IsOn ? "true" : "false"; }
            else if (B(field, "IsSecret")) { var password = new PasswordBox { Header = label, IsEnabled = enabled }; container.Children.Add(password); values[key] = () => password.Password; }
            else if (S(field, "Kind") == "enum") { var options = field?["Options"]?.AsArray().Select(option => option!.ToString()).ToArray() ?? []; var combo = new ComboBox { Header = label, ItemsSource = options, SelectedItem = value, IsEnabled = enabled }; container.Children.Add(combo); values[key] = () => combo.SelectedItem?.ToString() ?? value; }
            else { var box = new TextBox { Header = label, Text = value, IsReadOnly = !enabled, AcceptsReturn = S(field, "Kind") is "list" or "json", TextWrapping = TextWrapping.Wrap }; container.Children.Add(box); values[key] = () => box.Text; }
            var control = (FrameworkElement)container.Children.Last();
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(control,"settings.control." + key);
            if (string.Equals(key,searchAnchor,StringComparison.OrdinalIgnoreCase) || string.Equals(key,searchField,StringComparison.OrdinalIgnoreCase)) { searchControl=control; if (container==advancedFields) advanced.IsExpanded=true; }

        }
        if (advancedFields.Children.Count > 0) Body.Children.Add(advanced);
        if (searchControl is FrameworkElement target) DispatcherQueue.TryEnqueue(() => { target.StartBringIntoView(); if (target is Control control) control.Focus(FocusState.Programmatic); });
        var baseline = values.ToDictionary(pair => pair.Key, pair => pair.Value());
        editorChanged = () => values.Any(pair => pair.Value() != baseline[pair.Key]);
        Command("Save", Symbol.Save, async () =>
        {
            if(savingEditor) return;
            JsonNode? result;
            savingEditor = true;
            BodyScroll.IsEnabled=false; Commands.IsEnabled=false; Navigation.IsEnabled=false;
            try
            {
                result = await Call("desktop.settings.save", new { Token = S(editor, "Token"), Values = values.ToDictionary(pair => pair.Key, pair => pair.Value()) });
            }
            catch
            {
                advanced.IsExpanded = true;
                throw;
            }
            finally { savingEditor = false; BodyScroll.IsEnabled=true; Commands.IsEnabled=true; Navigation.IsEnabled=true; }
            editorChanged=null; editorToken=null; await Refresh();
            if (B(result, "restartRequired") && await Confirm("Restart required", "Restart Syncthing to apply these settings?")) await EngineAction("restart");
        });
        Command("Back", Symbol.Back, async () => { if (!await MayLeaveEditor()) return; await CloseEditor(); await Refresh(); });
    }
    private void RememberFileState() {
        if(FileBrowser.Visibility!=Visibility.Visible || fileFilterScope.Length==0)return;
        fileStates[fileFilterScope]=new(FileFilter.Text,(FileList.SelectedItem as FileRow)?.Identity,FindScroll(FileList)?.VerticalOffset??0,FileFilter.FocusState!=FocusState.Unfocused);
    }
    private void ShowBody() { showingSettingsResults=false; RememberFileState(); BodyScroll.Visibility=Visibility.Visible; FileBrowser.Visibility=Visibility.Collapsed; }
    private void ShowFiles(List<FileRow> rows,string scope)
    {
        RememberFileState();
        var saved=fileStates.GetValueOrDefault(scope);
        fileRows=rows; BodyScroll.Visibility=Visibility.Collapsed; FileBrowser.Visibility=Visibility.Visible;
        fileFilterScope=scope;FileFilter.Text=saved?.Filter??"";
        FileList.ItemsSource=fileRows.Where(row=>row.Title.Contains(FileFilter.Text,StringComparison.CurrentCultureIgnoreCase)).ToList();
        if(saved?.Selection is string identity)FileList.SelectedItem=fileRows.FirstOrDefault(row=>row.Identity==identity);
        var current=generation;
        DispatcherQueue.TryEnqueue(()=>{
            if(current!=generation)return;
            FindScroll(FileList)?.ChangeView(null,saved?.Offset??0,null,true);
            if(saved?.FilterFocused==true)FileFilter.Focus(FocusState.Programmatic);
            else if(saved?.Selection is not null)FileList.Focus(FocusState.Programmatic);
        });
    }
    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        if(root is ScrollViewer scroll)return scroll;
        for(int i=0;i<Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);i++) if(FindScroll(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root,i)) is ScrollViewer child)return child;
        return null;
    }
    private void FilterFiles(object sender, TextChangedEventArgs args) => FileList.ItemsSource=fileRows.Where(row=>row.Title.Contains(FileFilter.Text,StringComparison.CurrentCultureIgnoreCase)).ToList();
    private async void OpenFileRow(object sender, ItemClickEventArgs args) { if(args.ClickedItem is FileRow row) await Run(row.Open); }
    private async void OpenFileButton(object sender, RoutedEventArgs args) { if(sender is FrameworkElement { DataContext:FileRow row }) await Run(row.Open); }
    private void FileActions(object sender, RoutedEventArgs args)
    {
        if(sender is not Button { DataContext:FileRow row } button) return;
        var menu=new MenuFlyout();
        foreach(var action in row.Actions) { var item=new MenuFlyoutItem { Text=action.Label }; item.Click+=async(_,_)=>await Run(action.Run);menu.Items.Add(item); }
        menu.ShowAt(button);
    }
    private async Task Preview(string location,string name)
    {
        var extension=Path.GetExtension(name).ToLowerInvariant();
        FrameworkElement? preview=null;
        if(new[]{".png",".jpg",".jpeg",".gif",".bmp",".webp"}.Contains(extension)) preview=new Image { Source=new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(location)), Stretch=Microsoft.UI.Xaml.Media.Stretch.Uniform,MaxWidth=900,MaxHeight=600 };
        else if(new[]{".mp4",".m4v",".mov",".mp3",".m4a",".aac",".wav",".webm"}.Contains(extension)) preview=new MediaPlayerElement { Source=MediaSource.CreateFromUri(new Uri(location)), AreTransportControlsEnabled=true, AutoPlay=true,MinWidth=500,MinHeight=280,MaxHeight=600 };
        if(preview is null) {await OpenPath(location);return;}
        try {
            var result=await new ContentDialog { XamlRoot=XamlRoot,Title=name,Content=preview,PrimaryButtonText="Open in default app",CloseButtonText="Close" }.ShowAsync();
            if(result==ContentDialogResult.Primary) await OpenPath(location);
        } finally { if(preview is MediaPlayerElement player) { player.MediaPlayer?.Pause();player.Source=null; } }
    }
    private async Task Browse()
    {
        if(parent!=0){
            try {await Call("files.entry",new {Item=parent});}
            catch(InvalidOperationException error)when(error.Message=="file does not exist"){parent=0;parents.Clear();}
        }
        var listingParent=parent;
        if (parents.Count > 0) Command("Back", Symbol.Back, async () => { parent = parents.Pop(); await Refresh(); });
        if(parent!=0) Command("New folder",Symbol.NewFolder,async()=>{var name=await Input("New folder","Folder name");if(name is not null){await Call("files.create",new { Parent=listingParent,Name=name,Directory=true });await Refresh();}});
        if(parent!=0) Command("Import…",Symbol.Add,()=>ImportFile(parentItem:listingParent));
        var rows=new List<FileRow>();
        foreach (var entry in (await Call("files.children", new { Parent = parent }))?.AsArray() ?? [])
        {
            var item = N(entry, "Item"); var name = S(entry, "Name"); var directory = N(entry, "Kind") != 0;
            var actions=RemoteFileActions(entry,listingParent);
            rows.Add(new(name,directory?"Folder":N(entry,"Size").ToString("N0")+" bytes",async()=>{
                if(directory){parents.Push(parent);parent=item;await Refresh();}
                else{var path=await Call("files.path",new { Item=item });await Preview(Path.Combine(S(status,"root"),path!.GetValue<string>()),name);}
            },OrderedFileActions(actions),item.ToString()));
        }
        ShowFiles(rows,"files:"+listingParent);
    }
    private async Task BrowseSync(string folder, string path)
    {
        var current=++generation;SetRenderGeneration(current);
        detailRoute=null;detailParents.Clear();page="files";syncFolder=folder;syncPath=path;
        var entries=await Call("desktop.engine.browse",new { Folder=folder,Path=path }); if(current!=generation)return; ShowBody();Body.Children.Clear();Commands.PrimaryCommands.Clear();Heading.Text="Files";
        Command("Back",Symbol.Back,()=>path.Length==0?LeaveSyncFolder():BrowseSync(folder,path.Contains('/')?path[..path.LastIndexOf('/')]:""));
        Command("Search",Symbol.Find,async()=>{var query=await Input("Search synchronized files","Name contains");if(query is not null) await SearchSync(folder,path,query);});
        Command("New folder…",Symbol.NewFolder,async()=>{var name=await Input("New Folder","Folder name");if(name is not null){await Call("desktop.engine.mkdir",new { Folder=folder,Path=path,Name=name });await Refresh();}});
        Command("Import…",Symbol.Add,()=>ImportFile(folder,path));
        var rows=new List<FileRow>();
        foreach(var entry in entries?.AsArray()??[]) {
            var name=S(entry,"Name");var isDirectory=B(entry,"Directory");
            rows.Add(new(name,isDirectory?"Folder":N(entry,"Size").ToString("N0")+" bytes",()=>isDirectory?BrowseSync(folder,S(entry,"Path")):Preview(S(entry,"URL"),name),OrderedFileActions(SyncFileActions(folder,entry)),folder+":"+S(entry,"Path")));
        }
        ShowFiles(rows,"sync:"+folder+"/"+path);
        // While files arrive the engine's revision moves constantly; the list is built again only when the listing
        // changes, so an open menu or file information stays usable. It's read at most every 2 seconds, as before.
        var listing=entries?.ToJsonString();var pending=false;var checkedAt=Environment.TickCount64;
        Live(async(_,changed)=>{
            pending|=changed;
            if(!pending || Environment.TickCount64-checkedAt<2000)return true;
            pending=false;checkedAt=Environment.TickCount64;
            return (await Call("desktop.engine.browse",new { Folder=folder,Path=path }))?.ToJsonString()==listing;
        });
    }
    private void Detail(Func<Task> route) {
        if (!restoringDetail) {
            ++generation;SetRenderGeneration(generation);
            if(detailRoute is not null)detailParents.Push(detailRoute);
        }
        detailRoute=route; detailMode=S(status,"mode");
    }
    private async Task LeaveDetails() {
        detailRoute=detailParents.Count>0 ? detailParents.Pop() : null;
        await Refresh();
    }
    public async Task OpenSettings() {
        await Run(async () => {
            if (!await MayLeaveEditor()) return;
            await CloseEditor(); detailRoute=null; detailParents.Clear();
            if(!page.StartsWith("settings:",StringComparison.Ordinal))appRoute=page;
            settingsResultsPage = false;
            page="settings:general"; BuildNavigation(); await Refresh();
        });
    }
    private async Task LeaveSyncFolder() {syncFolder=null;syncPath="";await Refresh();}
    private async Task<string?> PickFolder() => (await new Microsoft.Windows.Storage.Pickers.FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId).PickSingleFolderAsync())?.Path;
    private static string SafeSuggestedName(string name) {
        var invalid=Path.GetInvalidFileNameChars();name=new string(name.Select(c=>invalid.Contains(c)?'_':c).ToArray()).TrimEnd(' ','.');
        var period=name.IndexOf('.');
        var stem=(period<0?name:name[..period]).ToUpperInvariant();
        if(stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || (stem.Length==4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "123456789¹²³".Contains(stem[3])))name="_"+name;
        return name.Length==0?"Saved file":name[..Math.Min(name.Length,240)];
    }
    private async Task<string?> PickSave(string name) => (await new Microsoft.Windows.Storage.Pickers.FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { SuggestedFileName=SafeSuggestedName(name) }.PickSaveFileAsync())?.Path;
    private async Task ShareFolder(string folder)
    {
        Detail(()=>ShareFolder(folder));
        ShowBody();Body.Children.Clear();Commands.PrimaryCommands.Clear();Heading.Text="Share folder";Command("Back",Symbol.Back,LeaveDetails);
        foreach(var device in (await Call("engine.devices"))?.AsArray()??[]) {
            var id=S(device,"ID");Row(S(device,"Name"),id,
                ActionButton("Share",async()=>{await Call("engine.share",new { Folder=folder,Device=id,Enabled=true });await Refresh();}),
                ActionButton("Share encrypted…",async()=>{var password=new PasswordBox { Header="Encryption password",MinWidth=350 };if(await new ContentDialog{ XamlRoot=XamlRoot,Title="Share encrypted with "+S(device,"Name"),Content=password,PrimaryButtonText="Share",CloseButtonText="Cancel" }.ShowAsync()==ContentDialogResult.Primary){await Call("engine.share",new { Folder=folder,Device=id,Enabled=true,Password=password.Password });await Refresh();}}),
                ActionButton("Stop sharing",async()=>{await Call("engine.share",new { Folder=folder,Device=id,Enabled=false });await Refresh();}));
        }
    }
    private async Task Ignores(string folder)
    {
        var lines=await Call("engine.action",new { Folder=folder,Action="ignores" });
        var box=new TextBox { Header="One pattern per line",AcceptsReturn=true,TextWrapping=TextWrapping.NoWrap,MinWidth=450,MinHeight=260,Text=string.Join("\n",lines?.AsArray().Select(line=>line!.ToString())??[]) };
        if(await new ContentDialog{ XamlRoot=XamlRoot,Title="Ignore patterns",Content=box,PrimaryButtonText="Save",CloseButtonText="Cancel" }.ShowAsync()==ContentDialogResult.Primary) {await Call("engine.action",new { Folder=folder,Action="saveIgnores",Path=box.Text });await Refresh();}
    }
    private async Task FolderErrors(string folder)
    {
        Detail(()=>FolderErrors(folder));
        var errors=await Call("engine.action",new { Folder=folder,Action="failed" });ShowBody();Body.Children.Clear();Commands.PrimaryCommands.Clear();Heading.Text="Folder errors";Command("Back",Symbol.Back,LeaveDetails);
        foreach(var error in errors?.AsArray()??[]) Row(S(error,"Path"),S(error,"Error"));
    }
    private async Task DeletedFiles(string folder)
    {
        Detail(()=>DeletedFiles(folder));
        var entries=await Call("engine.action",new { Folder=folder,Action="deleted" });ShowBody();Body.Children.Clear();Commands.PrimaryCommands.Clear();Heading.Text="Deleted files";Command("Back",Symbol.Back,LeaveDetails);
        foreach(var entry in entries?.AsArray()??[]) {var path=S(entry,"Path");Row(path,S(entry,"Versions")+" versions",ActionButton("Previous versions",()=>SyncVersions(folder,path)));}
    }
    private async Task SyncVersions(string folder,string path)
    {
        Detail(()=>SyncVersions(folder,path));
        var versions=await Call("engine.versions",new { Folder=folder,Path=path });ShowBody();Body.Children.Clear();Commands.PrimaryCommands.Clear();Heading.Text="Previous Versions";Command("Back",Symbol.Back,LeaveDetails);
        foreach(var version in versions?.AsArray()??[]) {
            var id=S(version,"ID");Row(DateTimeOffset.FromUnixTimeMilliseconds(N(version,"VersionTime")).LocalDateTime.ToString("g"),N(version,"Size").ToString("N0")+" bytes",
                ActionButton("Save a copy…",async()=>{var destination=await PickSave(Path.GetFileName(path));if(destination is not null) await Call("engine.exportVersion",new { Folder=folder,Path=path,ID=id,Name=destination });}),
                ActionButton("Restore",async()=>{if(await Confirm("Restore this version?","This writes an older version as a new synchronized change.")) await Call("engine.restoreVersion",new { Folder=folder,Path=path,ID=id });}));
        }
    }
    private async Task SearchSync(string folder,string prefix,string query)
    {
        Detail(()=>SearchSync(folder,prefix,query));
        var results=await Call("engine.search",new { Folder=folder,Path=prefix,Name=query });Commands.PrimaryCommands.Clear();Heading.Text="Search results";Command("Back",Symbol.Back,()=>BrowseSync(folder,prefix));
        var rows=new List<FileRow>();foreach(var entry in results?.AsArray()??[]){var targetFolder=S(entry,"Folder");var targetPath=S(entry,"Path");rows.Add(new(S(entry,"Name"),targetPath,()=>B(entry,"Directory")?BrowseSync(targetFolder,targetPath):Preview(S(entry,"URL"),S(entry,"Name")),[new("Previous versions",()=>SyncVersions(targetFolder,targetPath))],targetFolder+":"+targetPath));}ShowFiles(rows,"search:"+folder+"/"+prefix+"/"+query);
    }
    private async Task ShowLogs()
    {
        Detail(()=>ShowLogs());
        var logs=await Call("engine.logs");ShowBody();Body.Children.Clear();Commands.PrimaryCommands.Clear();Heading.Text="Activity log";Command("Back",Symbol.Back,LeaveDetails);
        Body.Children.Add(new TextBox { Text=string.Join("\n",(logs?.AsArray()??[]).TakeLast(2000).Select(line=>S(line,"facility")+": "+S(line,"message"))),IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,MinHeight=400 });
    }
    private async Task Gateways()
    {
        Command("Pair", Symbol.Add, async () => { var link = await Input("Pair with a gateway", "Paste the synctrain+pair:// link from the gateway"); if (link is null) return; Text("Waiting for approval on the gateway…"); await Call("files.pair", new { Link = link }, 600); await Refresh(); });
        foreach (var gateway in (await Call("files.gateways"))?.AsArray() ?? [])
        {
            var id = S(gateway, "serviceID"); var name = S(gateway, "name"); var address = S(gateway, "address"); var state = S(gateway, "state");
            Row(name, state.Length > 0 ? address + " · " + state : address, ActionButton("Choose folders", () => ChooseRemoteFolders(id)), ActionButton("Change address", () => ChangeGatewayAddress(id, name, address)), ActionButton("Forget", async () => { if (await Confirm("Forget gateway?", "Remove its folders from this PC first.")) { await Call("files.forget", new { ServiceID = id }); await Refresh(); } }));
        }
    }
    // Changes where this PC reaches a paired gateway, as when another name reaches it from outside its network. The
    // pairing stays; the address is kept even if the gateway doesn't answer there from here.
    private async Task ChangeGatewayAddress(string service, string name, string address)
    {
        var text = await Input("Change the address of " + name, "Host or host:port. The pairing code gave it; enter another name that reaches the gateway, such as one set up for its router or VPN, to use it away from its network. The pairing stays as it is.", address);
        if (text is null || text.Trim() == address) return;
        var change = await Call("files.address", new { ServiceID = service, Address = text });
        await Refresh();
        var problem = S(change, "problem");
        if (problem.Length > 0) await new ContentDialog { XamlRoot = XamlRoot, Title = name + " didn't answer there", Content = new TextBlock { Text = "This PC reaches it at " + S(change?["gateway"], "address") + " from now on, but " + problem + ". Change the address again if it's wrong. If it works only away from the gateway's network, it's used once this PC is there.", TextWrapping = TextWrapping.Wrap }, CloseButtonText = "OK" }.ShowAsync();
    }
    private async Task ChooseRemoteFolders(string service)
    {
        Detail(()=>ChooseRemoteFolders(service));var folders=await Call("files.available",new { ServiceID=service });
        // The folders of this gateway already on this PC, by their ID on the gateway, with their name in Explorer
        var added=new Dictionary<string,string>();
        foreach(var folder in (await Call("files.folders"))?.AsArray()??[]) if(S(folder,"serviceID")==service) added.TryAdd(S(folder,"remoteID"),S(folder,"dirName"));
        ShowBody();Body.Children.Clear();Commands.PrimaryCommands.Clear();Heading.Text="Choose remote folders";Command("Back",Symbol.Back,LeaveDetails);
        foreach(var folder in folders?.AsArray()??[]){
            var id=S(folder,"id");var detail=id+" · "+(B(folder?["permissions"],"write")?"read and write":"read only");
            if(added.TryGetValue(id,out var dirName)) {
                Row(S(folder,"label"),detail+"\nAdded to this PC",ActionButton("Open in File Explorer",()=>{var path=Path.Combine(S(status,"root"),dirName);return OpenPath(Directory.Exists(path)?path:S(status,"root"));}));
                continue;
            }
            Button? add=null;
            add=ActionButton("Add to this PC",async()=>{
                add!.IsEnabled=false;add.Content="Adding…";
                try { await Call("files.add",new { ServiceID=service,Folder=id }); }
                catch { add.IsEnabled=true;add.Content="Add to this PC";throw; }
                await Refresh();
            });
            Row(S(folder,"label"),detail,add);
        }
    }
    private async Task RemoteFolders()
    {
        foreach (var folder in (await Call("files.folders"))?.AsArray() ?? [])
        {
            var id = N(folder, "id"); Row(S(folder, "label"), S(folder, "gateway") + "\n" + S(folder, "state"), ActionButton("Remove from this PC", async () =>
            {
                if (await Confirm("Remove folder from this PC?", "The folder stays on its gateway. Changes must be synchronized first, and local-only files will be preserved.")) { await Call("files.remove", new { Item = id }); await Refresh(); }
            }));
        }
        Body.Children.Add(ActionButton("Choose folders from a gateway", async () => { page = "remoteAccess"; await Refresh(); }));
    }
    // Returns what the rows show, to notice when they change
    private async Task<string> Pending()
    {
        var edits = await Call("files.pending");
        foreach (var edit in edits?.AsArray() ?? [])
        {
            var id = N(edit, "id"); Row(S(edit, "path"), S(edit, "state") + "\n" + S(edit, "error"),
                ActionButton("Export", async () => { var destination = await PickSave(Path.GetFileName(S(edit,"path"))); if (destination is not null) await Call("files.export", new { Item = id, Path = destination }); }),
                ActionButton("Discard", async () => { if (await Confirm("Discard pending change?", "This gives up the local change and restores what the gateway has.")) { await Call("files.discard", new { Item = id }); await Refresh(); } }));
        }
        return PendingShape(edits);
    }
    private static string PendingShape(JsonNode? edits) => string.Join("\n", edits?.AsArray().Select(edit => string.Join("\t", S(edit, "id"), S(edit, "path"), S(edit, "state"), S(edit, "error"))) ?? []);
    private async Task Versions(long item)
    {
        Detail(()=>Versions(item));
        var versions=await Call("files.versions",new { Item=item });ShowBody();Body.Children.Clear();Commands.PrimaryCommands.Clear();Heading.Text="Previous Versions";
        Command("Back",Symbol.Back,LeaveDetails);
        foreach(var version in versions?["versions"]?.AsArray()??[]) {
            var id=S(version,"id");Row(S(version,"archived"),N(version,"size").ToString("N0")+" bytes",
                ActionButton("Preview",async()=>{var path=await Call("files.versionPreview",new { Item=item,ID=id });if(path is not null) await Preview(path.GetValue<string>(),Path.GetFileName(path.GetValue<string>()));}),
                ActionButton("Restore as a copy",async()=>{await Call("files.copyVersion",new { Item=item,ID=id });await Refresh();}),
                ActionButton("Restore",async()=>{if(await Confirm("Restore this version?","The gateway writes this version as a new change.")) await Call("files.restore",new { Item=item,ID=id });}));
        }
    }
    private async Task Gateway(string? searchAnchor = null)
    {
        var enabled = B(status, "gatewayEnabled");
        var serviceButton = ActionButton(enabled ? "Turn off remote file service" : "Turn on remote file service", async () => { await Call("gateway.enable", new { Enabled = !enabled }); await Refresh(); });
        Body.Children.Add(serviceButton);
        FrameworkElement searchControl = serviceButton;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(serviceButton,"settings.control.gateway.enabled");
        void Reveal() => DispatcherQueue.TryEnqueue(() => { searchControl.StartBringIntoView(); if (searchControl is Control control) control.Focus(FocusState.Programmatic); });
        var address = S(status, "gatewayAddress");
        var addressButton = ActionButton("Change address", async () =>
        {
            var text = await Input("Address for clients", "Host or host:port that pairing codes give from now on, for devices to reach this PC. Leave it empty for this PC's name and port 20920.", address);
            if (text is null || text.Trim() == address) return;
            await Call("gateway.address", new { Address = text }); await Refresh();
        });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(addressButton, "settings.control.gateway.host");
        Row("Address", address + "\nA PC's name usually works only on its own network. To connect from elsewhere, enter a name that reaches this PC from there, through a VPN or a port your router forwards. Devices paired already keep their address; change it on the gateway's page on each of them.", addressButton);
        if (searchAnchor == "gateway.host") searchControl = addressButton;
        if (S(status,"gatewayError").Length>0) Text(S(status,"gatewayError"));
        if (!enabled || !B(status,"gatewayRunning")) { if (searchAnchor is not null) Reveal(); return; }
        Command("Pair a client", Symbol.Add, async () => { var pairing = await Call("gateway.pair"); var box = new TextBox { Text = S(pairing, "url"), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MinWidth = 420 }; await new ContentDialog { XamlRoot = XamlRoot, Title = "Pair with this PC", Content = box, CloseButtonText = "Done" }.ShowAsync(); });
        Text("Shared folders", true);
        if (searchAnchor == "gateway.exports") searchControl = (FrameworkElement)Body.Children.Last();
        foreach (var folder in (await Call("engine.folders"))?.AsArray() ?? [])
        {
            var id = S(folder, "ID"); Row(S(folder, "Label"), id,
                ActionButton("Read only", async () => { await Call("gateway.export", new { Folder = id, Enabled = false }); await Refresh(); }),
                ActionButton("Read and write", async () => { await Call("gateway.export", new { Folder = id, Enabled = true }); await Refresh(); }),
                ActionButton("Stop sharing", async () => { await Call("gateway.unexport", new { Folder = id }); await Refresh(); }));
        }
        Text("Waiting for approval", true);
        foreach (var pending in (await Call("gateway.pending"))?.AsArray() ?? [])
        {
            var id=S(pending,"requestID");
            Row(S(pending,"clientName"), S(pending,"platform")+" · "+S(pending,"clientID"),
                ActionButton("Approve…", async () => {
                    var choices=new StackPanel { Spacing=12 }; var grants=new Dictionary<string,ComboBox>();
                    foreach (var export in (await Call("gateway.exports"))?.AsArray() ?? []) {
                        var folderID=S(export,"folderID"); var options=B(export,"allowWrite") ? new[]{"No access","Read only","Read and write"} : new[]{"No access","Read only"};
                        var choice=new ComboBox { Header=folderID, ItemsSource=options, SelectedIndex=0 }; choices.Children.Add(choice); grants[folderID]=choice;
                    }
                    if (await new ContentDialog { XamlRoot=XamlRoot, Title="Approve "+S(pending,"clientName"), Content=choices, PrimaryButtonText="Approve", CloseButtonText="Cancel", DefaultButton=ContentDialogButton.Close }.ShowAsync()==ContentDialogResult.Primary) {
                        var selected=grants.Where(pair=>pair.Value.SelectedIndex>0).ToDictionary(pair=>pair.Key,pair=>pair.Value.SelectedIndex==2?"write":"read");
                        await Call("gateway.approve",new { ID=id, Grants=selected }); await Refresh();
                    }
                }), ActionButton("Deny",async()=>{ await Call("gateway.deny",new { ID=id }); await Refresh(); }));
        }
        Text("Paired clients", true);
        if (searchAnchor == "gateway.clients") searchControl = (FrameworkElement)Body.Children.Last();
        foreach (var client in (await Call("gateway.clients"))?.AsArray() ?? []) { var id = S(client, "clientID"); Row(S(client, "name"), S(client, "platform"), ActionButton("Permissions…",()=>ClientPermissions(client!)), ActionButton("Revoke", async () => { if (await Confirm("Revoke this client?", "Its gateway access stops immediately.")) { await Call("gateway.revoke", new { ID = id }); await Refresh(); } })); }
        if (searchAnchor is not null) Reveal();
    }
    private async Task ClientPermissions(JsonNode client)
    {
        var controls=new StackPanel {Spacing=12};var grants=new Dictionary<string,ComboBox>();
        foreach(var export in (await Call("gateway.exports"))?.AsArray()??[]) {
            var id=S(export,"folderID");var options=B(export,"allowWrite")?new[]{"No access","Read only","Read and write"}:new[]{"No access","Read only"};
            var current=client["permissions"]?[id]?.ToString();var selection=current=="write" && options.Length>2?2:current is "write" or "read"?1:0;
            var choice=new ComboBox {Header=id,ItemsSource=options,SelectedIndex=selection};grants[id]=choice;controls.Children.Add(choice);
        }
        if(await new ContentDialog {XamlRoot=XamlRoot,Title="Permissions for "+S(client,"name"),Content=controls,PrimaryButtonText="Save",CloseButtonText="Cancel"}.ShowAsync()!=ContentDialogResult.Primary)return;
        foreach(var pair in grants) await Call("gateway.permission",new {ID=S(client,"clientID"),Folder=pair.Key,Action=pair.Value.SelectedIndex==2?"write":pair.Value.SelectedIndex==1?"read":""});
        await Refresh();
    }
    private async Task ImportHome(){var source=await PickFolder();if(source is not null && await Confirm("Import Syncthing configuration?","Syncthing must be stopped. Its configuration and identity are copied; synchronized folders stay where they are.")){await Call("home.import",new {Path=source});await SetMode("synchronize");}}
    // Returns what the rows show, to notice when they change
    private async Task<string> RecoveredCaptures()
    {
        Text("These complete snapshots were retained before a save could finish. Export keeps the original capture for recovery.");
        var captures = await Call("recovery.captures");
        foreach(var capture in captures?.AsArray()??[]) {
            var name=S(capture,"Name");var path=S(capture,"Path");Row(path.Length>0?path:"Unassigned captured file",N(capture,"Size").ToString("N0")+" bytes · "+S(capture,"Modified"),ActionButton("Export…",async()=>{var destination=await PickSave(path.Length>0?Path.GetFileName(path):"Recovered file");if(destination is not null)await Call("recovery.export",new {Captured=name,Path=destination});}));
        }
        return captures?.ToJsonString() ?? "";
    }
    private async Task ChooseLocation(){var path=await PickFolder();if(path is not null){await Call("root.set",new {Path=path});await Refresh();}}
    private async Task HistorySources()
    {
        Detail(HistorySources);
        ShowBody(); Body.Children.Clear(); Commands.PrimaryCommands.Clear(); Heading.Text = "History Sources";
        Command("Back", Symbol.Back, LeaveDetails);
        Command("Pair history source", Symbol.Add, async () => {
            var link = await Input("Pair history source", "Paste the gateway's pairing link");
            if (link is null) return;
            await Call("history.pair", new { Link = link }, 660); await Refresh();
        });
        foreach (var source in (await Call("history.sources"))?.AsArray() ?? []) {
            var id = S(source?["Endpoint"], "serviceID"); var enabled = B(source,"Enabled");
            Row(S(source,"Name"), S(source?["Endpoint"],"host"),
                ActionButton(enabled ? "Disable" : "Enable", async () => { await Call("history.enable",new { ID=id, Enabled=!enabled }); await Refresh(); }),
                ActionButton("Forget", async () => { if(await Confirm("Forget history source?","Its independent history pairing will be removed.")) { await Call("history.forget",new { ID=id });await Refresh(); } }));
        }
    }

}
