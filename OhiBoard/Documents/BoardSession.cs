using System.Windows.Media;
using OhiBoard.Models;

namespace OhiBoard.Documents;

internal readonly record struct PageSelectionChangedEventArgs(
    Guid SessionId,
    int PreviousIndex,
    int CurrentIndex,
    int PageCount,
    BoardPage CurrentPage,
    bool IsDocumentSwitch);

/// <summary>
/// R1 Single Source of Truth for whiteboard document identity, ordered page list,
/// active page selection, document path, and revision tracking.
/// UI-thread owned: switching pages preserves SessionId and NEVER mutates DocumentRevision;
/// opening a different document creates a new BoardSession with a distinct SessionId.
/// </summary>
internal sealed class BoardSession
{
    private readonly List<BoardPage> _pages = new();
    private int _currentPageIndex;

    public Guid SessionId { get; } = Guid.NewGuid();
    public IReadOnlyList<BoardPage> Pages => _pages;
    public int PageCount => _pages.Count;
    public int CurrentPageIndex => _currentPageIndex;
    public BoardPage CurrentPage => _pages[_currentPageIndex];

    public string? CurrentDocumentPath { get; private set; }
    public long DocumentRevision { get; private set; }
    public long LastSavedRevision { get; private set; }
    public long LastAutoSavedRevision { get; private set; }
    public bool HasUnsavedChanges => DocumentRevision != LastSavedRevision && HasAnyContent();
    public bool NeedsAutoSave => DocumentRevision != LastAutoSavedRevision && HasAnyContent();

    /// <summary>Fired when active page index or document changes (selection/navigation only).</summary>
    public event Action<PageSelectionChangedEventArgs>? PageSelectionChanged;

    /// <summary>Fired ONLY when document content or page structure actually mutates (NOT on pure page switches).</summary>
    public event Action<long>? ContentChanged;

    public BoardSession(BoardPage initialPage, string? documentPath = null)
    {
        ArgumentNullException.ThrowIfNull(initialPage);
        _pages.Add(initialPage);
        _currentPageIndex = 0;
        CurrentDocumentPath = documentPath;
    }

    private BoardSession(IReadOnlyList<BoardPage> pages, int activePageIndex, string? documentPath)
    {
        if (pages == null || pages.Count == 0)
        {
            _pages.Add(new BoardPage());
            _currentPageIndex = 0;
        }
        else
        {
            _pages.AddRange(pages);
            _currentPageIndex = Math.Clamp(activePageIndex, 0, _pages.Count - 1);
        }
        CurrentDocumentPath = documentPath;
        DocumentRevision = 0;
        LastSavedRevision = 0;
        LastAutoSavedRevision = 0;
    }

    public static BoardSession CreateInitial(Color backgroundColor, BackgroundPattern pattern)
    {
        return new BoardSession(new BoardPage
        {
            BackgroundColor = backgroundColor,
            Pattern = pattern
        });
    }

    public static BoardSession FromLoadedDocument(IReadOnlyList<BoardPage> loadedPages, int activePageIndex, string? filePath)
    {
        return new BoardSession(loadedPages, activePageIndex, filePath);
    }

    /// <summary>
    /// Creates a new page inheriting current page background/pattern, bumps revision, and selects it.
    /// Used uniformly by toolbar button, page drawer, keyboard shortcuts, and IBoardService.AddPage().
    /// </summary>
    public BoardPage AddPage()
    {
        var cur = CurrentPage;
        var next = new BoardPage
        {
            BackgroundColor = cur.BackgroundColor,
            Pattern = cur.Pattern
        };
        int prevIdx = _currentPageIndex;
        _pages.Add(next);
        _currentPageIndex = _pages.Count - 1;
        DocumentRevision++;
        ContentChanged?.Invoke(DocumentRevision);
        PageSelectionChanged?.Invoke(new PageSelectionChangedEventArgs(
            SessionId, prevIdx, _currentPageIndex, _pages.Count, CurrentPage, IsDocumentSwitch: false));
        return next;
    }

    /// <summary>
    /// Switches selection to the specified page index without mutating content revision or touching the page.
    /// Returns true if selection actually changed (or forceNotify is true).
    /// </summary>
    public bool SwitchToPage(int index, bool forceNotify = false)
    {
        if (index < 0 || index >= _pages.Count) return false;
        if (index == _currentPageIndex && !forceNotify) return false;

        int prevIdx = _currentPageIndex;
        _currentPageIndex = index;
        PageSelectionChanged?.Invoke(new PageSelectionChangedEventArgs(
            SessionId, prevIdx, _currentPageIndex, _pages.Count, CurrentPage, IsDocumentSwitch: false));
        return true;
    }

    public bool SwitchPrevious() => _currentPageIndex > 0 && SwitchToPage(_currentPageIndex - 1);
    public bool SwitchNext() => _currentPageIndex < _pages.Count - 1 && SwitchToPage(_currentPageIndex + 1);

    /// <summary>
    /// Deep-clones the page at index (new BoardPage, new StrokeItems preserving exact RenderOrder &amp; points,
    /// new BoardImageItems safely sharing frozen BitmapSource), inserts right after index, bumps revision, and selects it.
    /// </summary>
    public BoardPage? DuplicatePage(int index)
    {
        if (index < 0 || index >= _pages.Count) return null;
        var src = _pages[index];
        var copy = new BoardPage
        {
            BackgroundColor = src.BackgroundColor,
            Pattern = src.Pattern,
            OffsetX = src.OffsetX,
            OffsetY = src.OffsetY,
            Zoom = src.Zoom
        };

        foreach (var img in src.Images)
        {
            var sharedBmp = img.Image;
            if (sharedBmp != null && sharedBmp.CanFreeze && !sharedBmp.IsFrozen)
            {
                sharedBmp.Freeze();
            }
            copy.Images.Add(new BoardImageItem(sharedBmp!, img.X, img.Y, img.Width, img.Height)
            {
                RotationDegrees = img.RotationDegrees,
                IsAboveStrokes = img.IsAboveStrokes
            });
        }

        // Preserve exact Z-order even when original page underwent O(1) swap-remove during erasing!
        var orderedStrokes = new List<StrokeItem>(src.Strokes);
        orderedStrokes.Sort(static (a, b) => a.RenderOrder.CompareTo(b.RenderOrder));
        for (int i = 0; i < orderedStrokes.Count; i++)
        {
            var s = orderedStrokes[i];
            var ns = new StrokeItem
            {
                Color = s.Color,
                BaseThickness = s.BaseThickness,
                IsHighlighter = s.IsHighlighter,
                ShapeKind = s.ShapeKind,
                Brush = s.Brush,
                TextureSeed = s.TextureSeed,
                RenderOrder = s.RenderOrder
            };
            for (int p = 0; p < s.Points.Count; p++) ns.AddPoint(s.Points[p]);
            ns.EnsureBoundsReady();
            copy.Strokes.Add(ns);
        }

        int prevIdx = _currentPageIndex;
        int insertIdx = index + 1;
        _pages.Insert(insertIdx, copy);
        _currentPageIndex = insertIdx;
        DocumentRevision++;
        ContentChanged?.Invoke(DocumentRevision);
        PageSelectionChanged?.Invoke(new PageSelectionChangedEventArgs(
            SessionId, prevIdx, _currentPageIndex, _pages.Count, CurrentPage, IsDocumentSwitch: false));
        return copy;
    }

    /// <summary>
    /// Deletes the page at index while ALWAYS retaining at least one page.
    /// Preserves the currently selected page by object identity when deleting another page.
    /// </summary>
    public bool DeletePage(int index)
    {
        if (_pages.Count <= 1 || index < 0 || index >= _pages.Count) return false;

        int prevIdx = _currentPageIndex;
        var prevSelectedPage = _pages[_currentPageIndex];
        _pages.RemoveAt(index);

        if (index == prevIdx)
        {
            _currentPageIndex = Math.Clamp(index, 0, _pages.Count - 1);
        }
        else
        {
            int relocated = _pages.IndexOf(prevSelectedPage);
            _currentPageIndex = relocated >= 0 ? relocated : Math.Clamp(prevIdx, 0, _pages.Count - 1);
        }

        DocumentRevision++;
        ContentChanged?.Invoke(DocumentRevision);
        PageSelectionChanged?.Invoke(new PageSelectionChangedEventArgs(
            SessionId, prevIdx, _currentPageIndex, _pages.Count, CurrentPage, IsDocumentSwitch: false));
        return true;
    }

    /// <summary>
    /// Records an actual content mutation on the current page (stroke, erase, image edit, background change, undo/redo).
    /// </summary>
    public long MarkContentChanged(bool touchCurrentPage = true)
    {
        DocumentRevision++;
        if (touchCurrentPage && _currentPageIndex >= 0 && _currentPageIndex < _pages.Count)
        {
            _pages[_currentPageIndex].Touch();
        }
        ContentChanged?.Invoke(DocumentRevision);
        return DocumentRevision;
    }

    public void MarkManualSaveCompleted(long savedRevision, string targetPath)
    {
        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            CurrentDocumentPath = targetPath;
        }
        LastSavedRevision = Math.Max(LastSavedRevision, savedRevision);
        LastAutoSavedRevision = Math.Max(LastAutoSavedRevision, savedRevision);
    }

    public void MarkAutoSaveCompleted(long savedRevision)
    {
        LastAutoSavedRevision = Math.Max(LastAutoSavedRevision, savedRevision);
    }

    public bool HasAnyContent()
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            if (_pages[i].Strokes.Count > 0 || _pages[i].Images.Count > 0) return true;
        }
        return false;
    }

    public int TotalStrokeCount()
    {
        int total = 0;
        for (int i = 0; i < _pages.Count; i++) total += _pages[i].Strokes.Count;
        return total;
    }
}
