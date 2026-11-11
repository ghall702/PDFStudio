using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace PdfStudio.Core.Services;

public enum TaskState { Queued, Running, Completed, Failed, Cancelled }

/// <summary>A background job shown in the task list: progress, status, cancel, outputs.</summary>
public sealed class BackgroundTask : INotifyPropertyChanged
{
    private double _progress;
    private string _status = "Waiting";
    private TaskState _state = TaskState.Queued;
    private string? _error;
    internal readonly CancellationTokenSource Cts = new();

    public string Title { get; init; } = "";
    public string Kind { get; init; } = "";
    public DateTime Started { get; } = DateTime.Now;
    public ObservableCollection<string> Outputs { get; } = new();

    /// <summary>0..1, or NaN for indeterminate.</summary>
    public double Progress { get => _progress; set => Set(ref _progress, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public TaskState State { get => _state; set { Set(ref _state, value); OnChanged(nameof(IsActive)); } }
    public string? Error { get => _error; set => Set(ref _error, value); }
    public bool IsActive => State is TaskState.Queued or TaskState.Running;
    public CancellationToken Token => Cts.Token;

    public void Report(double progress, string status) { Progress = progress; Status = status; }
    public void Cancel() { if (IsActive) Cts.Cancel(); }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => (SyncContext ?? SynchronizationContext.Current)?.Post(_ => PropertyChanged?.Invoke(this, new(name)), null);
    private void Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        if (SyncContext != null) SyncContext.Post(_ => PropertyChanged?.Invoke(this, new(name)), null);
        else PropertyChanged?.Invoke(this, new(name));
    }
    internal SynchronizationContext? SyncContext { get; set; }
}

/// <summary>
/// Runs expensive jobs (OCR, compression, conversion, AI, printing, exports) off the UI thread at below-normal
/// priority, a few at a time, with progress and cancellation. Jobs that touch an open document use
/// GatePriority.Background so viewing always wins.
/// </summary>
public sealed class BackgroundTaskManager
{
    private readonly SemaphoreSlim _slots;
    public ObservableCollection<BackgroundTask> Tasks { get; } = new();
    private readonly SynchronizationContext? _ui;

    public event Action<BackgroundTask>? TaskFinished;

    public BackgroundTaskManager(int concurrency = 2)
    {
        _slots = new SemaphoreSlim(Math.Max(1, concurrency));
        _ui = SynchronizationContext.Current;
    }

    public int ActiveCount => Tasks.Count(t => t.IsActive);

    public BackgroundTask Run(string title, string kind, Func<BackgroundTask, Task> work)
    {
        var task = new BackgroundTask { Title = title, Kind = kind, SyncContext = _ui };
        if (_ui != null) _ui.Send(_ => Tasks.Insert(0, task), null); else Tasks.Insert(0, task);
        _ = Task.Factory.StartNew(async () =>
        {
            await _slots.WaitAsync(task.Token).ConfigureAwait(false);
            try
            {
                task.State = TaskState.Running;
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                await work(task).ConfigureAwait(false);
                task.Progress = 1;
                task.State = TaskState.Completed;
                if (task.Status is "Waiting" or "") task.Status = "Done";
            }
            catch (OperationCanceledException) { task.State = TaskState.Cancelled; task.Status = "Cancelled"; }
            catch (Exception ex) { task.Error = ex.Message; task.State = TaskState.Failed; task.Status = "Failed: " + ex.Message; }
            finally
            {
                Thread.CurrentThread.Priority = ThreadPriority.Normal;
                _slots.Release();
                if (_ui != null) _ui.Post(_ => TaskFinished?.Invoke(task), null); else TaskFinished?.Invoke(task);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap().ContinueWith(_ => { }, TaskScheduler.Default);
        return task;
    }

    public void ClearFinished()
    {
        foreach (var t in Tasks.Where(t => !t.IsActive).ToList()) Tasks.Remove(t);
    }
}
