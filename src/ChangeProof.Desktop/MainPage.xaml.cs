using System.Text.Json;
using ChangeProof.Core;
using ChangeProof.Execution.Windows;
using ChangeProof.Review;
using ChangeProof_Desktop.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace ChangeProof_Desktop;

public sealed partial class MainPage : Page
{
    public MainPageViewModel ViewModel { get; } = new();
    private readonly string storageRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChangeProof");
    private SessionStore store = null!;
    private CancellationTokenSource? runCancellation;
    private SessionInput? sessionInput;
    private Task? activeRun;
    private bool initialized;

    public MainPage()
    {
        InitializeComponent();
        Loaded += async (_, _) => await GuardAsync(async () =>
        {
            if (initialized) return;
            store = new SessionStore(storageRoot);
            StoragePath.Text = storageRoot;
            await LoadSettingsAsync();
            UpdateBoundary();
            await LoadHistoryAsync();
            initialized = true;
            Navigation.SelectedItem = Navigation.MenuItems[0];
        });
    }

    private void Navigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var target = args.IsSettingsSelected ? "settings" :
            (args.SelectedItem as NavigationViewItem)?.Tag as string ?? "new";
        ShowPanel(target);
    }

    private void ShowPanel(string target)
    {
        NewPanel.Visibility = target == "new" ? Visibility.Visible : Visibility.Collapsed;
        LivePanel.Visibility = target == "live" ? Visibility.Visible : Visibility.Collapsed;
        HistoryPanel.Visibility = target == "history" ? Visibility.Visible : Visibility.Collapsed;
        ReviewPanel.Visibility = target == "review" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = target == "settings" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GoTo(int index)
    {
        Navigation.SelectedItem = Navigation.MenuItems[index];
        ShowPanel(new[] { "new", "live", "history", "review" }[index]);
    }

    private async void BrowseWorkspace(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        var picker = new FolderPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null) ViewModel.Workspace = folder.Path;
    });

    private void SelectAgent(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox combo || combo.SelectedIndex < 0) return;
        ViewModel.Executable = new[] { "copilot", "claude", "codex", "opencode", "" }[combo.SelectedIndex];
    }

    private void PolicyChanged(object sender, RoutedEventArgs e)
    {
        if (NewPanel is not null) UpdateBoundary();
    }

    private IExecutionBackend CreateBackend(LocalModelBridge? bridge = null)
    {
        IExecutionBackend backend = ViewModel.ObservationOnly
            ? new ObservationOnlyBackend() : new MxcExecutionBackend(denialOutputDirectory: null, localModelBridge: bridge);
        return ViewModel.UseCopilotAcp ? new CopilotAcpBackend(backend) : backend;
    }

    private void UpdateBoundary()
    {
        var capability = CreateBackend().GetCapability();
        ViewModel.Boundary = ViewModel.ObservationOnly
            ? "OBSERVATION ONLY: no containment. The workload has your user account's filesystem, registry and network access. Snapshots monitor the chosen workspace only."
            : $"Enforced containment: {(capability.Available && capability.SupportsContainment ? "backend available; configuration still validated at launch" : "unavailable; launch will be refused")}. " +
              $"Network requested: {(ViewModel.AllowNetwork ? "allow" : "deny")}. " +
              (ViewModel.AllowLocalModel ? "Workspace plus a new disposable Copilot profile requested writable; receipt storage excluded." :
                  "Workspace write access only; receipt storage excluded.");
        ViewModel.Boundary += ViewModel.ObservationOnly
            ? "\nGUI restrictions are NOT enforced in observation-only mode."
            : $"\nIsolated GUI compatibility: {(ViewModel.AllowIsolatedGui ? "explicitly requested; host protection capabilities must pass" : "not requested")}. Host clipboard, input injection and desktop controls remain denied.";
        if (!ViewModel.ObservationOnly)
            ViewModel.Boundary += "\nThe MXC runtime may send its own diagnostic telemetry; expand backend coverage for details.";
        ViewModel.Boundary += ViewModel.UseCopilotAcp
            ? "\nCopilot ACP selected: the task is sent as the initial prompt; later input is sent as plain-language prompts. Tool permissions are denied."
            : "\nRaw redirected process streams selected; the task description is receipt metadata, not automatic process input.";
        if (ViewModel.AllowLocalModel)
            ViewModel.Boundary += "\nLOCAL MODEL ONLY: an authenticated, session-only bridge in this packaged app exposes only the selected model. " +
                "Only its exact peer/ephemeral port is requested; other host loopback and general egress remain denied. " +
                "A fresh auxiliary Copilot profile is writable and is outside workspace snapshots. No host credentials are inherited. " +
                "This mode replaces custom arguments/environment with a fixed, tool-disabled Copilot launch. " +
                $"Upstream: {LocalAgentEndpoint.Text}; model: {LocalAgentModel.Text}.";
        ViewModel.CapabilityDetails = string.Join("\n\n", capability.Limitations);
    }

    private async void StartSession(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        if (ViewModel.IsRunning) return;
        var request = ViewModel.CreateRequest();
        if (request.Policy.AllowLocalModel &&
            (string.IsNullOrWhiteSpace(LocalAgentEndpoint.Text) || string.IsNullOrWhiteSpace(LocalAgentModel.Text)))
            throw new InvalidOperationException("Configure the contained agent's loopback endpoint and loaded model in Settings first.");
        ILocalAnalyzer? analyzer = ModelEnabled.IsOn
            ? new FoundryLocalAnalyzer(new Uri(ModelEndpoint.Text, UriKind.Absolute), ModelName.Text)
            : null;
        UpdateBoundary();
        if (await ConfirmAsync("Review execution boundary",
            $"{ViewModel.Boundary}\n\n{ViewModel.CapabilityDetails}\n\nExecutable: {request.Executable}\nWorkspace: {request.WorkingDirectory}\n\n" +
            $"Read-only grants: {string.Join(", ", request.Policy.ReadOnlyPaths.DefaultIfEmpty("(none)"))}\n" +
            $"Denied paths: {string.Join(", ", request.Policy.DeniedPaths.DefaultIfEmpty("(none beyond receipt storage)"))}\n" +
            $"Local analysis: {(analyzer is null ? "disabled; no model required" : $"enabled at {ModelEndpoint.Text}; structured metadata only")}.\n\n" +
            "Collected source, arguments and output can contain secrets. " +
            "Do not enter credentials through the line-input view.", "Start session") != ContentDialogResult.Primary) return;
        runCancellation = new();
        sessionInput = new();
        ViewModel.IsRunning = true;
        ViewModel.Output = "";
        ViewModel.AgentStatus = "";
        ViewModel.Timeline.Clear();
        ViewModel.Status = "Capturing baseline and starting execution...";
        GoTo(1);
        activeRun = RunSessionAsync(request, analyzer, runCancellation.Token);
        await activeRun;
    });

    private async Task RunSessionAsync(LaunchRequest request, ILocalAnalyzer? analyzer, CancellationToken token)
    {
        try
        {
            await using var bridge = request.Policy.AllowLocalModel
                ? await LocalModelBridge.StartAsync(new Uri(LocalAgentEndpoint.Text, UriKind.Absolute), LocalAgentModel.Text, token,
                    profileParentDirectory: Windows.Storage.ApplicationData.Current.TemporaryFolder.Path)
                : null;
            if (bridge is not null)
                request = bridge.PrepareCopilotRequest(request);
            var service = new SessionService(store, CreateBackend(bridge), analyzer, ReceiptReview.Analyze);
            // Snapshotting and persistence must not block the XAML dispatcher.
            var receipt = await Task.Run(() => service.RunAsync(request, item =>
            {
                if (!DispatcherQueue.TryEnqueue(() => ViewModel.AddEvent(item)))
                    throw new InvalidOperationException("The UI dispatcher is unavailable.");
                return Task.CompletedTask;
            }, sessionInput, token));
            ViewModel.SelectReceipt(receipt);
            ViewModel.Status = $"Session {receipt.Status}. {receipt.Changes.Count} workspace changes recorded. " +
                (receipt.Contained ? "Contained execution." : "Not contained.");
            await LoadHistoryAsync();
            GoTo(3);
        }
        finally
        {
            sessionInput?.Dispose();
            sessionInput = null;
            runCancellation?.Dispose();
            runCancellation = null;
            ViewModel.IsRunning = false;
        }
    }

    private void StopSession(object sender, RoutedEventArgs e)
    {
        ViewModel.Status = "Stopping workload and preserving the partial receipt...";
        runCancellation?.Cancel();
        sessionInput?.Complete();
    }

    public async Task<bool> PrepareCloseAsync()
    {
        if (!ViewModel.IsRunning) return true;
        if (await ConfirmAsync("Stop the running session?",
            "Closing ChangeProof stops the workload. Wait for the partial receipt and final workspace comparison before closing.",
            "Stop and close") != ContentDialogResult.Primary) return false;
        runCancellation?.Cancel();
        sessionInput?.Complete();
        if (activeRun is not null)
        {
            try { await activeRun; }
            catch (Exception error)
            {
                ViewModel.Status = $"Session finalization failed: {error.Message}. Review local history before closing.";
                return false;
            }
        }
        return true;
    }

    private async void SendInput(object sender, RoutedEventArgs e) => await GuardAsync(() =>
    {
        sessionInput?.Send(ViewModel.Input);
        ViewModel.Input = "";
        return Task.CompletedTask;
    });

    private void CloseInput(object sender, RoutedEventArgs e)
    {
        sessionInput?.Complete();
        ViewModel.Status = "Standard input closed. Waiting for the workload to finish.";
    }

    private async Task LoadHistoryAsync()
    {
        var receipts = await store.ListAsync(ViewModel.Search);
        ViewModel.Sessions.Clear();
        foreach (var receipt in receipts) ViewModel.Sessions.Add(new(receipt));
    }

    private async void RefreshHistory(object sender, RoutedEventArgs e) =>
        await GuardAsync(LoadHistoryAsync);

    private void SelectHistory(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryList.SelectedItem is not SessionRow row) return;
        ViewModel.SelectReceipt(row.Receipt);
        GoTo(3);
    }

    private void SelectFile(object sender, SelectionChangedEventArgs e)
    {
        if ((sender as ListView)?.SelectedItem is ChangeRow row)
            ViewModel.Diff = $"Evidence: {row.Change.Id}\nAttribution: {row.Change.Attribution}\n" +
                $"Before: {row.Change.BeforeHash ?? "(absent)"}\nAfter: {row.Change.AfterHash ?? "(absent)"}\n\n" +
                (row.Change.Diff ?? "No text diff available (binary, excluded, size-limited or deleted content).");
    }

    private async void ExportReceipt(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        var receipt = ViewModel.SelectedReceipt;
        if (receipt is null) return;
        var markdown = (sender as Button)?.Tag as string == "markdown";
        var text = markdown ? ReceiptExporter.ToMarkdown(receipt) : ReceiptExporter.ToJson(receipt);
        var preview = new TextBox
        {
            Text = MainPageViewModel.EscapeForDisplay(text), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 300, MaxHeight = 350, MinWidth = 350, Header = "Review the complete export before saving (untrusted evidence)"
        };
        ScrollViewer.SetVerticalScrollBarVisibility(preview, ScrollBarVisibility.Auto);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(preview, "ExportPreview");
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Privacy review before export",
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = $"Session {receipt.Id}. This export may contain source, absolute paths, arguments, task text and output. Redaction is best-effort, not a guarantee. A synced destination may upload it. Review the content below.", TextWrapping = TextWrapping.Wrap },
                    preview
                }
            },
            PrimaryButtonText = "Choose local destination", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var picker = new FileSavePicker { SuggestedFileName = $"changeproof-{receipt.Id}" };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
        picker.FileTypeChoices.Add(markdown ? "Markdown receipt" : "JSON receipt", [markdown ? ".md" : ".json"]);
        var file = await picker.PickSaveFileAsync();
        if (file is null) return;
        await File.WriteAllTextAsync(file.Path, text);
        ViewModel.Status = $"Export saved to {file.Path}. Local history is unchanged.";
    });

    private async void DeleteSession(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        var receipt = ViewModel.SelectedReceipt;
        if (receipt is null) return;
        if (ViewModel.IsRunning) throw new InvalidOperationException("Wait for the running session before deleting saved receipts.");
        if (await ConfirmAsync("Delete local session?",
            $"Permanently remove receipt {receipt.Id}? Workspace files and separately exported reports are not removed.",
            "Delete session") != ContentDialogResult.Primary) return;
        await store.DeleteAsync(receipt.Id);
        ViewModel.ClearReceipt();
        await LoadHistoryAsync();
        ViewModel.Status = $"Deleted local receipt {receipt.Id}.";
        GoTo(2);
    });

    private void ChangeTheme(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeChoice is null) return;
        RequestedTheme = ThemeChoice.SelectedIndex switch
        {
            1 => ElementTheme.Light, 2 => ElementTheme.Dark, _ => ElementTheme.Default
        };
        if (App.Window?.Content is FrameworkElement root) root.RequestedTheme = RequestedTheme;
    }

    private async Task LoadSettingsAsync()
    {
        var path = Path.Combine(storageRoot, "desktop-settings.json");
        if (!File.Exists(path)) return;
        var settings = JsonSerializer.Deserialize<DesktopSettings>(await File.ReadAllTextAsync(path))
            ?? throw new InvalidDataException("Desktop settings are empty.");
        if (settings.Theme is < 0 or > 2 || settings.RetentionDays is < 0 or > 3650)
            throw new InvalidDataException("Desktop settings contain an invalid theme or retention value.");
        ThemeChoice.SelectedIndex = settings.Theme;
        RetentionDays.Value = settings.RetentionDays;
        ModelEnabled.IsOn = settings.ModelEnabled;
        ModelEndpoint.Text = settings.ModelEndpoint;
        ModelName.Text = settings.ModelName;
        LocalAgentEndpoint.Text = settings.LocalAgentEndpoint;
        LocalAgentModel.Text = settings.LocalAgentModel;
    }

    private async void SaveSettings(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        if (!double.IsFinite(RetentionDays.Value) || RetentionDays.Value != Math.Truncate(RetentionDays.Value))
            throw new InvalidOperationException("Retention must be a whole number of days.");
        if (ModelEnabled.IsOn)
            _ = new FoundryLocalAnalyzer(new Uri(ModelEndpoint.Text, UriKind.Absolute), ModelName.Text);
        if (ViewModel.AllowLocalModel)
            _ = new FoundryLocalAnalyzer(new Uri(LocalAgentEndpoint.Text, UriKind.Absolute), LocalAgentModel.Text);
        Directory.CreateDirectory(storageRoot);
        await File.WriteAllTextAsync(Path.Combine(storageRoot, "desktop-settings.json"),
            JsonSerializer.Serialize(new DesktopSettings(ThemeChoice.SelectedIndex, (int)RetentionDays.Value,
                ModelEnabled.IsOn, ModelEndpoint.Text, ModelName.Text, LocalAgentEndpoint.Text, LocalAgentModel.Text)));
        ViewModel.Status = "Desktop settings saved. Retention runs only when explicitly applied.";
    });

    private async void ApplyRetention(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        if (ViewModel.IsRunning) throw new InvalidOperationException("Wait for the running session before applying retention.");
        if (!double.IsFinite(RetentionDays.Value) || RetentionDays.Value < 1 ||
            RetentionDays.Value != Math.Truncate(RetentionDays.Value))
            throw new InvalidOperationException("Choose a positive whole number of days; 0 keeps all receipts.");
        if (await ConfirmAsync("Apply local retention?",
            $"Permanently delete receipts older than {(int)RetentionDays.Value} days from {storageRoot}? Workspace files are not changed.",
            "Delete old receipts") != ContentDialogResult.Primary) return;
        await store.ApplyRetentionAsync((int)RetentionDays.Value);
        ViewModel.ClearReceipt();
        await LoadHistoryAsync();
        ViewModel.Status = "Retention applied to local receipts.";
    });

    private Task<ContentDialogResult> ConfirmAsync(string title, string message, string action) =>
        new ContentDialog
        {
            XamlRoot = XamlRoot, Title = title, Content = message,
            PrimaryButtonText = action, CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        }.ShowAsync().AsTask();

    private async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error)
        {
            ViewModel.Status = $"Operation failed: {error.Message}";
            await new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "ChangeProof could not complete this operation",
                Content = error.Message, CloseButtonText = "Close"
            }.ShowAsync();
        }
    }
}

public sealed record DesktopSettings(int Theme, int RetentionDays, bool ModelEnabled = false,
    string ModelEndpoint = "", string ModelName = "", string LocalAgentEndpoint = "", string LocalAgentModel = "");
