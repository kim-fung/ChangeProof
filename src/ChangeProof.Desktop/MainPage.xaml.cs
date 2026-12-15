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
#if CONTAINED_COPILOT_QUALIFICATION
        SelectedEditPanel.Visibility = Visibility.Visible;
        SelectedEditPanel.IsEnabled = true;
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(ViewModel.SelectedEditFile) or nameof(ViewModel.UseSelectedCopilotEdit))
                UpdateBoundary();
        };
#endif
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

    private async void ChooseSelectedEditFile(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        ViewModel.ClearSelectedEditFile();
        ViewModel.RequireSelectedEditAvailable();
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
        picker.FileTypeFilter.Add("*");
        var file = await picker.PickSingleFileAsync();
        if (file is not null) ViewModel.SelectEditFile(file.Path);
    });

    private void ClearSelectedEditFile(object sender, RoutedEventArgs e) => ViewModel.ClearSelectedEditFile();

    private async void ReviewCompanionControl(object sender, RoutedEventArgs e) =>
        await GuardAsync(() => StartQualificationAsync(control: true));

    private async Task StartQualificationAsync(bool control)
    {
        ViewModel.RequireSelectedEditAvailable();
#if CONTAINED_COPILOT_QUALIFICATION
        if (ViewModel.IsRunning) return;
        var endpoint = QualificationSession.Endpoint(QualificationPort.Text);
        var temp = Windows.Storage.ApplicationData.Current.TemporaryFolder.Path;
        var disclosure = $"Approved disposable guest only. Local model: {QualificationSession.Model} at {endpoint}. " +
            "Requires the pinned machine companion and native MXC denial capture. Isolated GUI only. " +
            "The proxy requires bidirectional privateNetworkClientServer capability; general network and host loopback remain denied. " +
            "MXC may send diagnostic data. No post-run AI analysis. Five-minute limit.";
        (LaunchRequest Draft, string File)? edit = null;
        if (control)
        {
            if (await ConfirmAsync("Check companion refusal before installation",
                "Separate control, not a coding task. The fixed Windows command processor would write marker.txt in a new empty package temporary directory if admitted. " +
                "No selected workspace, agent or custom arguments are used. Do not run this as evidence of an edit.\n\n" + disclosure,
                "Run marker control") != ContentDialogResult.Primary) return;
        }
        else
        {
            if (!ViewModel.UseSelectedCopilotEdit || ViewModel.SelectedEditFile.Length == 0)
                throw new ExecutionRefusedException("Choose an existing file and turn on selected-file mode, or clear both before an ordinary session.");
            var reviewed = (ViewModel.SelectedEditPolicy, ViewModel.Executable, ViewModel.TaskDescription);
            if (await ConfirmAsync("Authorize session-long Copilot write access?",
                $"{reviewed.SelectedEditPolicy}\n\n{disclosure}\n\nOne prompt, no follow-up input. Task and file content may reach the selected model; do not use secrets.\n" +
                $"Executable: {reviewed.Executable}\nTask: {reviewed.TaskDescription}",
                "Authorize and start") != ContentDialogResult.Primary)
            {
                ViewModel.ClearSelectedEditFile();
                return;
            }
            if (!ViewModel.UseSelectedCopilotEdit || reviewed != (ViewModel.SelectedEditPolicy, ViewModel.Executable, ViewModel.TaskDescription))
                throw new ExecutionRefusedException("The proposed session changed during review. Review the scope again.");
            edit = (ViewModel.CreateSelectedEditDraft(confirmSessionScopedWrite: true), ViewModel.SelectedEditFile);
            ViewModel.ClearSelectedEditFile();
        }
        await BeginRunAsync(token => QualificationSession.RunAsync(store, temp, endpoint, PostEvidenceAsync, token, edit),
            interactive: false);
#else
        await Task.CompletedTask;
#endif
    }

    private void PolicyChanged(object sender, RoutedEventArgs e)
    {
        if (NewPanel is not null) UpdateBoundary();
    }

    private IExecutionBackend CreateBackend()
    {
        IExecutionBackend backend = ViewModel.ObservationOnly
            ? new ObservationOnlyBackend() : new MxcExecutionBackend();
        return ViewModel.UseCopilotAcp ? new CopilotAcpBackend(backend) : backend;
    }

    private void UpdateBoundary()
    {
        var capability = CreateBackend().GetCapability();
        ViewModel.Boundary = ViewModel.ObservationOnly
            ? "OBSERVATION ONLY: no containment. The workload has your user account's filesystem, registry and network access. Snapshots monitor the chosen workspace only."
            : $"Enforced containment: {(capability.Available && capability.SupportsContainment ? "backend available; configuration still validated at launch" : "unavailable; launch will be refused")}. " +
              $"Network requested: {(ViewModel.AllowNetwork ? "allow" : "deny")}. Workspace write access only; receipt storage excluded.";
        ViewModel.Boundary += ViewModel.ObservationOnly
            ? "\nGUI restrictions are NOT enforced in observation-only mode."
            : $"\nIsolated GUI compatibility: {(ViewModel.AllowIsolatedGui ? "explicitly requested; host protection capabilities must pass" : "not requested")}. Host clipboard, input injection and desktop controls remain denied.";
        if (!ViewModel.ObservationOnly)
            ViewModel.Boundary += "\nThe MXC runtime may send its own diagnostic telemetry; expand backend coverage for details.";
        ViewModel.Boundary += ViewModel.UseCopilotAcp
            ? "\nCopilot ACP selected: the task is sent as the initial prompt; later input is sent as plain-language prompts. Tool permissions are denied."
            : "\nRaw redirected process streams selected; the task description is receipt metadata, not automatic process input.";
        if (ViewModel.UseSelectedCopilotEdit || ViewModel.SelectedEditFile.Length != 0)
            ViewModel.Boundary = ViewModel.SelectedEditNotice + "\n" + ViewModel.SelectedEditPolicy;
        ViewModel.CapabilityDetails = string.Join("\n\n", capability.Limitations);
    }

    private async void StartSession(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        if (ViewModel.IsRunning) return;
        if (ViewModel.UseSelectedCopilotEdit || ViewModel.SelectedEditFile.Length != 0)
        {
            await StartQualificationAsync(control: false);
            return;
        }
        var request = ViewModel.CreateRequest();
        ILocalAnalyzer? analyzer = ModelEnabled.IsOn
            ? new FoundryLocalAnalyzer(new Uri(ModelEndpoint.Text, UriKind.Absolute), ModelName.Text)
            : null;
        UpdateBoundary();
        if (await ConfirmAsync("Review execution boundary",
            $"{ViewModel.Boundary}\n\n{ViewModel.CapabilityDetails}\n\nExecutable: {request.Executable}\nWorkspace: {request.WorkingDirectory}\n\n" +
            $"Read-only grants: {string.Join(", ", request.Policy.ReadOnlyPaths.DefaultIfEmpty("(none)"))}\n" +
            $"Denied paths: {string.Join(", ", request.Policy.DeniedPaths.DefaultIfEmpty("(none beyond receipt storage)"))}\n" +
            $"Local analysis: {(analyzer is null ? "disabled; no model required" : $"enabled at {ModelEndpoint.Text}; structured metadata only")}.\n\n" +
            "The agent may communicate externally. Collected source, arguments and output can contain secrets. " +
            "Do not enter credentials through the line-input view.", "Start session") != ContentDialogResult.Primary) return;
        var service = new SessionService(store, CreateBackend(), analyzer, ReceiptReview.Analyze);
        await BeginRunAsync(token => service.RunAsync(request, PostEvidenceAsync, sessionInput, token), interactive: true);
    });

    private Task PostEvidenceAsync(EvidenceEvent item)
    {
        if (!DispatcherQueue.TryEnqueue(() => ViewModel.AddEvent(item)))
            throw new InvalidOperationException("The UI dispatcher is unavailable.");
        return Task.CompletedTask;
    }

    private Task BeginRunAsync(Func<CancellationToken, Task<SessionReceipt>> execute, bool interactive)
    {
        if (ViewModel.IsRunning) throw new InvalidOperationException("A session is already running.");
        runCancellation = interactive ? new() : new(TimeSpan.FromMinutes(5));
        sessionInput = interactive ? new() : null;
        ViewModel.InputEnabled = interactive;
        ViewModel.IsRunning = true;
        ViewModel.Output = "";
        ViewModel.AgentStatus = "";
        ViewModel.Timeline.Clear();
        ViewModel.Status = "Capturing baseline and starting execution...";
        GoTo(1);
        activeRun = RunSessionAsync(execute, runCancellation.Token);
        return activeRun;
    }

    private async Task RunSessionAsync(Func<CancellationToken, Task<SessionReceipt>> execute, CancellationToken token)
    {
        try
        {
            // Snapshotting and persistence must not block the XAML dispatcher.
            var receipt = await Task.Run(() => execute(token));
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
            ViewModel.InputEnabled = false;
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
    }

    private async void SaveSettings(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        if (!double.IsFinite(RetentionDays.Value) || RetentionDays.Value != Math.Truncate(RetentionDays.Value))
            throw new InvalidOperationException("Retention must be a whole number of days.");
        if (ModelEnabled.IsOn)
            _ = new FoundryLocalAnalyzer(new Uri(ModelEndpoint.Text, UriKind.Absolute), ModelName.Text);
        Directory.CreateDirectory(storageRoot);
        await File.WriteAllTextAsync(Path.Combine(storageRoot, "desktop-settings.json"),
            JsonSerializer.Serialize(new DesktopSettings(ThemeChoice.SelectedIndex, (int)RetentionDays.Value,
                ModelEnabled.IsOn, ModelEndpoint.Text, ModelName.Text)));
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
    string ModelEndpoint = "", string ModelName = "");
