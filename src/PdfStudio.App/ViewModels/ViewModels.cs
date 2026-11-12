using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using PdfStudio.Core.AI;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Rendering;
using PdfStudio.Infrastructure;
using PdfStudio.Services;

namespace PdfStudio.ViewModels;

public abstract class TabViewModel : ObservableObject
{
    public abstract string Title { get; }
    public virtual bool IsHome => false;
    public virtual string? ToolTip => null;
}

public sealed class HomeTab : TabViewModel
{
    public override string Title => "Home";
    public override bool IsHome => true;
}

public enum DocumentMode { Read, Annotate, Edit, Pages, Forms, Sign, Redact, Measure }

/// <summary>One open document and its view state.</summary>
public sealed class DocumentTab : TabViewModel, IDisposable
{
    public PdfDocument Document { get; }
    public DocumentTab(PdfDocument doc)
    {
        Document = doc;
        doc.Undo.StateChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(() => { OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(IsDirty)); });
        doc.Changed += (_, e) => { if (e.Kind == PageChangeKind.Sizes) return; _index = null; Application.Current?.Dispatcher.BeginInvoke(() => { OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(IsDirty)); }); };
    }

    public override string Title => (IsDirty ? "● " : "") + Document.DisplayName;
    public override string? ToolTip => Document.FilePath ?? Document.DisplayName;
    public bool IsDirty => Document.IsDirty;

    private DocumentMode _mode = DocumentMode.Read;
    public DocumentMode Mode { get => _mode; set => Set(ref _mode, value); }

    private ViewMode _viewMode = ViewMode.Continuous;
    public ViewMode ViewMode { get => _viewMode; set => Set(ref _viewMode, value); }

    private bool _sidebar = true;
    public bool SidebarOpen { get => _sidebar; set => Set(ref _sidebar, value); }

    private bool _copilot;
    public bool CopilotOpen { get => _copilot; set => Set(ref _copilot, value); }

    public int CurrentPage { get; set; }

    // Local document index for Ask Copilot (built in the background on first use; offline).
    private DocumentIndex? _index;
    private Task<DocumentIndex>? _indexTask;
    public Task<DocumentIndex> GetIndexAsync(IProgress<double>? progress = null)
    {
        if (_index != null) return Task.FromResult(_index);
        if (_indexTask != null && !_indexTask.IsFaulted) return _indexTask;
        return _indexTask = Task.Run(() => _index = DocumentIndex.Build(Document, progress));
    }

    public ObservableCollection<ChatMessage> Chat { get; } = new();

    public void Dispose()
    {
        AppServices.Hub.Unregister(Document);
        RecoveryService.Clear(Document);
        Document.Dispose();
    }
}

public sealed class ChatMessage : ObservableObject
{
    public bool FromUser { get; init; }
    private string _text = "";
    public string Text { get => _text; set => Set(ref _text, value); }
    private string? _basis;
    public string? Basis { get => _basis; set => Set(ref _basis, value); }
    private string? _cost;
    public string? Cost { get => _cost; set => Set(ref _cost, value); }
    private bool _busy;
    public bool Busy { get => _busy; set => Set(ref _busy, value); }
    public IReadOnlyList<int> Pages { get; set; } = Array.Empty<int>();
    public string Question { get; init; } = "";
}

public sealed record ToolDef(string Id, string Title, string Category, string Glyph, string Color, bool NeedsDocument = true, string? Description = null)
{
    public Brush Tile => new SolidColorBrush((Color)ColorConverter.ConvertFromString(Color));
}

/// <summary>Every tool in the app (Home, Tools page, menus). Actions live in <c>ToolRunner</c>.</summary>
public static class ToolCatalog
{
    public const string EditPdfs = "Edit PDFs", Organise = "Organise and Optimise", Toolbox = "PDF Toolbox", Convert = "Convert", Ai = "AI Tools";

    public static readonly IReadOnlyList<ToolDef> All = new List<ToolDef>
    {
        new("edit-text", "Edit Text", EditPdfs, Glyphs.Text, "#0A84FF"),
        new("edit-images", "Edit Images", EditPdfs, Glyphs.Image, "#30B0C7"),
        new("annotate", "Annotate", EditPdfs, Glyphs.Highlight, "#FFB800"),
        new("sign", "Sign PDF", EditPdfs, Glyphs.Signature, "#1E6FD9"),
        new("forms", "Fill Form", EditPdfs, Glyphs.Form, "#5E5CE6"),
        new("comment", "Comment", EditPdfs, Glyphs.Comment, "#FF9F0A"),
        new("resize", "Page Resize", EditPdfs, Glyphs.Crop, "#7D7AFF"),

        new("ocr", "Recognise Text", Organise, Glyphs.Ocr, "#6E6CF0"),
        new("pages", "Manage Pages", Organise, Glyphs.Grid, "#3E8EF7"),
        new("compress", "Compress PDF", Organise, Glyphs.Compress, "#E5383B"),
        new("merge", "Merge PDFs", Organise, Glyphs.Merge, "#F2A33A", NeedsDocument: false),
        new("compare", "Compare PDFs", Organise, Glyphs.Compare, "#5856D6", NeedsDocument: false),
        new("page-numbers", "Page Numbers", Organise, Glyphs.Number, "#E0A800"),
        new("split", "Split PDF", Organise, Glyphs.Split, "#34C759"),
        new("extract", "Extract Pages", Organise, Glyphs.Extract, "#0FA5A5"),

        new("blank", "Blank PDF", Toolbox, Glyphs.Blank, "#4D8EF7", NeedsDocument: false),
        new("measure", "Measure", Toolbox, Glyphs.Ruler, "#E5A000"),
        new("password", "Set Password", Toolbox, Glyphs.Lock, "#5856D6"),
        new("redact", "Redact", Toolbox, Glyphs.Redact, "#1D1D1F"),
        new("redline", "Redline", Toolbox, Glyphs.Strike, "#E5383B"),
        new("draw", "Draw", Toolbox, Glyphs.Draw, "#D4245F"),
        new("watermark", "Watermark", Toolbox, Glyphs.Water, "#2BA6DE"),
        new("metadata", "Metadata", Toolbox, Glyphs.Info, "#8E8E93"),

        new("images-to-pdf", "Images to PDF", Convert, Glyphs.Image, "#E5383B", NeedsDocument: false),
        new("word-to-pdf", "Word to PDF", Convert, Glyphs.Word, "#2B5797", NeedsDocument: false),
        new("excel-to-pdf", "Spreadsheet to PDF", Convert, Glyphs.Grid, "#1E7145", NeedsDocument: false),
        new("ppt-to-pdf", "PowerPoint to PDF", Convert, Glyphs.Presentation, "#D24726", NeedsDocument: false),
        new("pdf-to-images", "PDF to Images", Convert, Glyphs.Image, "#FF9500"),
        new("extract-images", "Extract Embedded Images", Convert, Glyphs.Export, "#AF52DE"),
        new("pdf-to-text", "PDF to Text", Convert, Glyphs.Text, "#636366"),
        new("pdf-to-word", "PDF to Word", Convert, Glyphs.Word, "#2B5797"),
        new("pdf-to-excel", "PDF to Excel", Convert, Glyphs.Grid, "#1E7145"),
        new("pdf-to-ppt", "PDF to PowerPoint", Convert, Glyphs.Presentation, "#D24726"),

        new("copilot", "Ask Copilot", Ai, Glyphs.Sparkle, "#7C4DFF"),
        new("ai-transcribe", "AI Transcription", Ai, Glyphs.Ocr, "#8E44EC"),
        new("translate", "Translate Document", Ai, Glyphs.Translate, "#0A84FF"),
        new("summarise", "Summarise", Ai, Glyphs.Note, "#34C759"),
        new("ai-word", "Generate Word Document", Ai, Glyphs.Word, "#2B5797"),
        new("presentation", "Generate Presentation", Ai, Glyphs.Presentation, "#D24726"),
        new("key-info", "Extract Key Information", Ai, Glyphs.Info, "#FF9F0A"),
        new("ai-compare", "Compare Documents", Ai, Glyphs.Compare, "#5856D6", NeedsDocument: false),
        new("study-notes", "Generate Study Notes", Ai, Glyphs.Edit, "#30B0C7"),
    };

    public static ToolDef Get(string id) => All.First(t => t.Id == id);
    public static IEnumerable<IGrouping<string, ToolDef>> ByCategory => All.GroupBy(t => t.Category);
}

public sealed class RecentItem : ObservableObject
{
    public string Path { get; init; } = "";
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    public string Date { get; init; } = "";
    public bool Favorite { get; set; }
    private ImageSource? _thumb;
    public ImageSource? Thumb { get => _thumb; set => Set(ref _thumb, value); }
}
