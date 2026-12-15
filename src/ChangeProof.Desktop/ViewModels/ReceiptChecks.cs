using ChangeProof.Core;
using ChangeProof.Review;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using static ChangeProof_Desktop.ViewModels.MainPageViewModel;

namespace ChangeProof_Desktop.ViewModels;

public sealed record ClaimOption(ClaimKind Kind, string Label, string? SubjectLabel);

public sealed class ReceiptChecks : ObservableObject
{
    private readonly SessionReceipt receipt;
    private ClaimOption? selectedClaim;
    private string subject = "";
    private string claimReport = "";
    private string expectedPaths = "";
    private string comparisonStatus = "";
    private IReadOnlyList<string> comparisons = [];

    public ReceiptChecks(SessionReceipt receipt)
    {
        this.receipt = receipt;
        selectedClaim = ClaimOptions[0];
        CheckClaim = new AsyncRelayCommand(CheckClaimAsync);
        ComparePaths = new AsyncRelayCommand(ComparePathsAsync);
    }

    public string RecordedTask => string.IsNullOrWhiteSpace(receipt.Launch.Task)
        ? "No task recorded." : EscapeForDisplay(receipt.Launch.Task);
    public IAsyncRelayCommand CheckClaim { get; }
    public IAsyncRelayCommand ComparePaths { get; }
    public ClaimOption[] ClaimOptions { get; } =
    [
        new(ClaimKind.FileChanged, "File changed", "Workspace-relative file path"),
        new(ClaimKind.FileUnchanged, "File stayed the same", "Workspace-relative file path"),
        new(ClaimKind.RootCommandSucceeded, "Root process exited successfully", null),
        new(ClaimKind.PackageInstalled, "Package was installed", "Package name"),
        new(ClaimKind.Other, "Other claim", "Claim to review")
    ];
    public ClaimOption? SelectedClaim
    {
        get => selectedClaim;
        set
        {
            if (!SetProperty(ref selectedClaim, value)) return;
            Subject = ClaimReport = "";
            OnPropertyChanged(nameof(SubjectLabel));
            OnPropertyChanged(nameof(NeedsSubject));
        }
    }
    public bool NeedsSubject => SelectedClaim?.SubjectLabel is not null;
    public string SubjectLabel => SelectedClaim?.SubjectLabel ?? "No subject required";
    public string Subject
    {
        get => subject;
        set { if (SetProperty(ref subject, value)) ClaimReport = ""; }
    }
    public string ClaimReport { get => claimReport; private set => SetProperty(ref claimReport, value); }
    public string ExpectedPaths
    {
        get => expectedPaths;
        set
        {
            if (!SetProperty(ref expectedPaths, value)) return;
            ComparisonStatus = "";
            Comparisons = [];
        }
    }
    public string ComparisonStatus { get => comparisonStatus; private set => SetProperty(ref comparisonStatus, value); }
    public IReadOnlyList<string> Comparisons { get => comparisons; private set => SetProperty(ref comparisons, value); }

    private async Task CheckClaimAsync()
    {
        var option = SelectedClaim;
        var input = Subject;
        if (option is null || NeedsSubject && string.IsNullOrWhiteSpace(input))
        {
            ClaimReport = option is null ? "Choose a claim type." : $"Required: {SubjectLabel}.";
            return;
        }
        var claim = new ReviewClaim(option.Kind, NeedsSubject ? input : null);
        var result = await Task.Run(() => ReceiptReview.VerifyClaim(receipt, claim));
        if (option != SelectedClaim || input != Subject) return;
        var verdict = result.Verdict switch
        {
            ClaimVerdict.Supported => "Supported by evidence",
            ClaimVerdict.Contradicted => "Contradicted by evidence",
            ClaimVerdict.InsufficientEvidence => "Insufficient evidence",
            ClaimVerdict.NotIndependentlyVerifiable => "Not independently verifiable",
            _ => throw new InvalidOperationException("Unknown claim verdict.")
        };
        ClaimReport = EscapeForDisplay($"{verdict}\n{result.Detail}\n{Evidence(result.EvidenceIds)}");
    }

    private async Task ComparePathsAsync()
    {
        var input = ExpectedPaths;
        var paths = input.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        if (paths.Length == 0 || receipt.Final is null)
        {
            ComparisonStatus = paths.Length == 0 ? "Enter at least one expected file path to compare."
                : "Final snapshot unavailable. Expected path coverage is unknown.";
            return;
        }
        try
        {
            var rows = await Task.Run(() => ReceiptReview.Suggest(receipt, paths)
                .OrderBy(f => f.EvidenceIds.Count == 0 ? 0 : 1)
                .Select(f => EscapeForDisplay($"{f.Title}\n{f.Detail}\n{Evidence(f.EvidenceIds)}")).ToArray());
            if (input != ExpectedPaths) return;
            Comparisons = rows;
            ComparisonStatus = $"Review suggestions: {rows.Length}. Paths with no reported change appear first. " +
                "Omitted paths have unknown coverage. Missing evidence does not prove a file stayed unchanged.";
        }
        catch (ArgumentException error)
        {
            if (input == ExpectedPaths) ComparisonStatus = error.Message;
        }
    }

    private static string Evidence(IReadOnlyList<string> ids) =>
        ids.Count == 0 ? "No evidence references." : $"Evidence: {string.Join(", ", ids)}";
}
