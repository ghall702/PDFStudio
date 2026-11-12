using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace PdfStudio.Infrastructure;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _run;
    private readonly Func<object?, bool>? _can;
    public RelayCommand(Action<object?> run, Func<object?, bool>? can = null) { _run = run; _can = can; }
    public RelayCommand(Action run, Func<bool>? can = null) : this(_ => run(), can == null ? null : _ => can()) { }
    public bool CanExecute(object? p) => _can?.Invoke(p) ?? true;
    public void Execute(object? p) => _run(p);
    public event EventHandler? CanExecuteChanged { add => CommandManager.RequerySuggested += value; remove => CommandManager.RequerySuggested -= value; }
}

public static class Glyphs
{
    // Segoe Fluent Icons / MDL2 code points used across the UI.
    public const string Home = "", Tools = "", Recent = "", Star = "", StarFill = "", Settings = "", Account = "", Help = "",
        Sidebar = "", Grid = "", Reader = "", ZoomIn = "", ZoomOut = "", Search = "", Share = "", Print = "", Save = "",
        Undo = "", Redo = "", Edit = "", Text = "", Image = "", Link = "", Redact = "", Highlight = "", Ink = "",
        Comment = "", Shape = "", Signature = "", Add = "", Close = "", More = "", Delete = "", Copy = "", Paste = "",
        Rotate = "", Crop = "", Export = "", Insert = "", Append = "", Extract = "", Page = "", Lock = "", Ruler = "",
        Form = "", Merge = "", Compress = "", Ocr = "", Compare = "", Number = "", Translate = "", Sparkle = "",
        Word = "", Folder = "", Open = "", ChevronDown = "", ChevronRight = "", ChevronLeft = "", Check = "", Info = "",
        Task = "", Send = "", Stop = "", Presentation = "", Water = "", Draw = "", Stamp = "", Measure = "", Duplicate = "",
        Reverse = "", Split = "", Blank = "", Metadata = "", Hand = "", Select = "", Note = "", Underline = "", Strike = "";
}
