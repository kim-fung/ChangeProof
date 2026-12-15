using ChangeProof.Core;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChangeProof_Desktop.ViewModels;

public sealed record SessionRow(SessionSummary Summary)
{
    public string Label => MainPageViewModel.EscapeForDisplay(
        $"{Summary.StartedAt.ToLocalTime():g}  |  {Summary.Status}  |  {Summary.Executable}");
    public string Detail => MainPageViewModel.EscapeForDisplay(
        $"{Summary.WorkingDirectory}  |  {Summary.ChangeCount} changes  |  {Summary.Id}");
}

public sealed class SessionHistory : ObservableObject
{
    private readonly Func<string, string?, CancellationToken, Task<SessionSummaryPage>> list;
    private readonly Func<string, CancellationToken, Task<SessionReceipt?>> get;
    private readonly Stack<string?> previous = new();
    private CancellationTokenSource? pending;
    private string search = "";
    private string? currentCursor;
    private string? nextCursor;
    private bool reloaded;
    private IReadOnlyList<SessionRow> rows = [];

    public SessionHistory(SessionStore store)
        : this((search, cursor, token) => store.ListSummariesAsync(search, cursor: cursor, cancellationToken: token),
            store.GetAsync)
    { }

    internal SessionHistory(Func<string, string?, CancellationToken, Task<SessionSummaryPage>> list,
        Func<string, CancellationToken, Task<SessionReceipt?>> get)
    {
        this.list = list;
        this.get = get;
    }

    public string Search
    {
        get => search;
        set { if (SetProperty(ref search, value)) Reset(); }
    }
    public IReadOnlyList<SessionRow> Rows { get => rows; private set => SetProperty(ref rows, value); }
    public bool NeedsRefresh { get; private set; } = true;
    public bool CanGoBack => pending is null && previous.Count > 0;
    public bool CanGoForward => pending is null && nextCursor is not null;
    public string PageStatus => pending is not null ? "Loading history..."
        : NeedsRefresh ? "Select Refresh to search."
        : (reloaded ? "History changed. " : "") + $"Page {previous.Count + 1} | {Rows.Count} sessions";

    public void CancelPending()
    {
        pending?.Cancel();
        pending = null;
        NotifyNavigation();
    }

    public void Reset()
    {
        previous.Clear();
        currentCursor = nextCursor = null;
        reloaded = false;
        NeedsRefresh = true;
        Rows = [];
        CancelPending();
    }

    public Task RefreshAsync()
    {
        Reset();
        return LoadPageAsync(null);
    }

    public Task NextAsync() => CanGoForward ? LoadPageAsync(nextCursor) : Task.CompletedTask;
    public Task PreviousAsync() => CanGoBack ? LoadPageAsync(previous.Peek(), back: true) : Task.CompletedTask;

    private Task LoadPageAsync(string? cursor, bool back = false)
    {
        var query = Search;
        return ReadAsync(async token =>
        {
            var page = await list(query, cursor, token);
            // Another process may have removed every remaining match since we loaded the last page.
            var restart = cursor is not null && page.Items.Count == 0;
            if (restart)
            {
                token.ThrowIfCancellationRequested();
                page = await list(query, null, token);
            }
            return (page, restart);
        }, result =>
        {
            reloaded = result.restart;
            if (reloaded) previous.Clear();
            else if (back) previous.Pop();
            else if (cursor is not null) previous.Push(currentCursor);
            currentCursor = reloaded ? null : cursor;
            nextCursor = result.page.NextCursor;
            NeedsRefresh = false;
            Rows = result.page.Items.Select(item => new SessionRow(item)).ToArray();
        });
    }

    public Task OpenAsync(SessionRow row, Action<SessionReceipt> opened)
    {
        if (!Rows.Any(item => ReferenceEquals(item, row))) return Task.CompletedTask;
        return ReadAsync(token => get(row.Summary.Id, token), receipt =>
        {
            if (receipt is null || receipt.Id != row.Summary.Id)
            {
                Reset();
                throw new InvalidOperationException("This session is no longer available. Refresh history to see the latest sessions.");
            }
            opened(receipt);
        });
    }

    private async Task ReadAsync<T>(Func<CancellationToken, Task<T>> read, Action<T> apply)
    {
        pending?.Cancel();
        using var request = new CancellationTokenSource();
        pending = request;
        NotifyNavigation();
        try
        {
            // Microsoft.Data.Sqlite executes async calls synchronously. Only the latest read may publish to the UI.
            var value = await Task.Run(() => read(request.Token), request.Token);
            if (request.IsCancellationRequested) return;
            pending = null;
            apply(value);
        }
        catch (Exception error) when (request.IsCancellationRequested)
        {
            // A superseded SQLite read may fault instead of noticing cancellation. Current errors still propagate.
            System.Diagnostics.Debug.WriteLine($"Discarded obsolete history read: {error.GetType().Name}.");
        }
        finally
        {
            if (pending == request) pending = null;
            if (!request.IsCancellationRequested) NotifyNavigation();
        }
    }

    private void NotifyNavigation()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(PageStatus));
    }
}
