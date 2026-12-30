using System.Windows;
using System.Windows.Media;
using OhiBoard.Controls;
using OhiBoard.Hardware;
using OhiBoard.Models;

namespace OhiBoard.Editing;

internal sealed class EraseSession
{
    public readonly HashSet<StrokeItem> OriginalRemoved = new();
    public readonly HashSet<StrokeItem> CreatedFragments = new();
    public Point? LastWorldPoint;
    public bool HasChanges => OriginalRemoved.Count > 0;
}

internal enum BoardEditKind
{
    None,
    StrokeAdded,
    BulkStrokesMounted,
    EraseStep,
    EraseCommitted,
    ImageAdded,
    ImageRemoved,
    ImageMutated,
    BackgroundChanged,
    PageCleared,
    Undo,
    Redo,
    ExternalResync
}

/// <summary>
/// Minimal logical edit result emitted ONLY on logical edit boundaries (zero per-sample allocations).
/// </summary>
internal readonly struct BoardEditDelta
{
    public static readonly BoardEditDelta Empty = new() { Kind = BoardEditKind.None, DirtyWorldRect = Rect.Empty };

    public BoardEditKind Kind { get; init; }
    public Guid PageId { get; init; }
    public long PageRevision { get; init; }
    public StrokeItem? SingleAddedStroke { get; init; }
    public IReadOnlyList<StrokeItem>? AddedStrokes { get; init; }
    public IReadOnlyList<StrokeItem>? RemovedStrokes { get; init; }
    public BoardImageItem? AffectedImage { get; init; }
    public Rect DirtyWorldRect { get; init; }
    public bool RequiresFullStrokeResync { get; init; }
    public bool ImagesChanged { get; init; }
    public bool BackgroundChanged { get; init; }
    public bool DocumentDirty { get; init; }
}

/// <summary>
/// Single logical write owner for a bound BoardPage:
/// - Updates BoardPage.Strokes / Images, O(1) swap-remove _strokeIndexMap, StrokeSpatialIndex,
///   monotonic RenderOrder, Undo/Redo stacks, and Page.Revision in one canonical order.
/// - Emits minimal BoardEditDelta for render backends without duplicating model mutation code.
/// - Retains full compatibility with external plugins mutating public BoardPage lists via ResyncFromPage().
/// </summary>
internal sealed class BoardEditor
{
    private BoardPage _page;
    private readonly Dictionary<StrokeItem, int> _strokeIndexMap = new();
    private readonly StrokeSpatialIndex _spatialIndex = new();
    private long _renderOrderCounter;

    // Reusable zero-alloc scratch buffers for 120-240Hz eraser steps & undo deltas
    private readonly List<StrokeItem> _eraserCandidates = new(64);
    private readonly List<StrokePoint> _eraserScratch = new(256);
    private readonly List<StrokeItem> _stepRemovedScratch = new(32);
    private readonly List<StrokeItem> _stepAddedScratch = new(64);
    private readonly List<StrokeItem> _singleStrokeScratch = new(1);

    public BoardEditor(BoardPage? initialPage = null)
    {
        _page = initialPage ?? new BoardPage();
        ResyncFromPage();
    }

    public BoardPage Page => _page;
    public StrokeSpatialIndex SpatialIndex => _spatialIndex;
    public long RenderOrderCounter => _renderOrderCounter;

    /// <summary>
    /// Binds the editor to a different page without touching page.Revision (pure view/page switch).
    /// </summary>
    public void BindPage(BoardPage page)
    {
        _page = page ?? new BoardPage();
        ResyncFromPage();
    }

    /// <summary>
    /// Rebuilds O(1) index map, SpatialIndex, and RenderOrder high-water mark from the current BoardPage.
    /// Safe compatibility hook when legacy plugins directly mutate BoardPage.Strokes.
    /// </summary>
    public BoardEditDelta ResyncFromPage()
    {
        _strokeIndexMap.Clear();
        long maxOrder = 0;
        var strokes = _page.Strokes;
        for (int i = 0; i < strokes.Count; i++)
        {
            var s = strokes[i];
            if (s.RenderOrder > maxOrder) maxOrder = s.RenderOrder;
        }
        _renderOrderCounter = Math.Max(_renderOrderCounter, maxOrder);

        for (int i = 0; i < strokes.Count; i++)
        {
            var s = strokes[i];
            if (s.Bounds.IsEmpty && s.Points.Count > 0) s.RecomputeBounds();
            if (s.RenderOrder == 0) s.RenderOrder = ++_renderOrderCounter;
            _strokeIndexMap[s] = i;
        }
        _spatialIndex.Rebuild(strokes);

        return new BoardEditDelta
        {
            Kind = BoardEditKind.ExternalResync,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            DirtyWorldRect = Rect.Empty,
            RequiresFullStrokeResync = true,
            ImagesChanged = true,
            BackgroundChanged = true,
            DocumentDirty = false
        };
    }

    /// <summary>
    /// Single-stroke commit (used by live pen-up AND plugin AddStrokeProgrammatically).
    /// Zero list allocations on the hot path.
    /// </summary>
    public BoardEditDelta CommitStroke(StrokeItem stroke, bool pushUndo = true)
    {
        if (stroke == null || stroke.Points.Count == 0) return BoardEditDelta.Empty;

        stroke.EnsureBoundsReady();
        stroke.GetOrCreateSnapshotChunks();
        if (stroke.RenderOrder == 0) stroke.RenderOrder = ++_renderOrderCounter;

        AddStrokeO1(stroke);
        _spatialIndex.Insert(stroke);
        if (pushUndo) _page.PushUndo(new AddStrokeAction(stroke));
        _page.Touch();

        return new BoardEditDelta
        {
            Kind = BoardEditKind.StrokeAdded,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            SingleAddedStroke = stroke,
            DirtyWorldRect = InflateStrokeBounds(stroke),
            DocumentDirty = true
        };
    }

    /// <summary>
    /// Bulk mounts a batch of strokes (stress tests, batch imports) with consistent RenderOrder and index maintenance.
    /// </summary>
    public BoardEditDelta BulkMountStrokes(IReadOnlyList<StrokeItem> strokes)
    {
        if (strokes == null || strokes.Count == 0) return BoardEditDelta.Empty;

        for (int i = 0; i < strokes.Count; i++)
        {
            var s = strokes[i];
            if (s.Points.Count == 0) continue;
            s.EnsureBoundsReady();
            s.GetOrCreateSnapshotChunks();
            if (s.RenderOrder == 0) s.RenderOrder = ++_renderOrderCounter;
            AddStrokeO1(s);
            _spatialIndex.Insert(s);
        }
        _page.MarkStructuralMutation();

        return new BoardEditDelta
        {
            Kind = BoardEditKind.BulkStrokesMounted,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            DirtyWorldRect = Rect.Empty,
            RequiresFullStrokeResync = true,
            DocumentDirty = true
        };
    }

    /// <summary>
    /// Executes one swept-capsule partial erase step in world coordinates.
    /// Preserves original StrokeItem.RenderOrder on all created fragments for both WPF &amp; D2D!
    /// </summary>
    public BoardEditDelta ApplyEraseStep(Point prevWorld, Point worldPt, double worldRadius, EraseSession session)
    {
        double sampleStep = Math.Max(2.0, worldRadius * 0.25);

        // Compatibility guard if an external plugin mutated _page.Strokes directly
        if (_spatialIndex.Count != _page.Strokes.Count && _page.Strokes.Count > 0)
        {
            ResyncFromPage();
        }

        _spatialIndex.QuerySegment(prevWorld, worldPt, worldRadius, _eraserCandidates);
        if (_eraserCandidates.Count == 0)
        {
            return BoardEditDelta.Empty;
        }

        _stepRemovedScratch.Clear();
        _stepAddedScratch.Clear();
        Rect dirtyWorld = Rect.Empty;

        for (int cIdx = 0; cIdx < _eraserCandidates.Count; cIdx++)
        {
            var s = _eraserCandidates[cIdx];
            if (!s.HitTestSegment(prevWorld, worldPt, worldRadius)) continue;

            var runs = InfiniteBoardCanvas.CutStrokeWithSweptCapsule(s, prevWorld, worldPt, worldRadius, sampleStep, _eraserScratch, out bool anyErasedPoint);
            if (!anyErasedPoint) continue;

            if (!RemoveStrokeO1(s)) continue;
            _spatialIndex.Remove(s);
            _stepRemovedScratch.Add(s);

            Rect b = InflateStrokeBounds(s);
            if (!b.IsEmpty)
            {
                dirtyWorld = dirtyWorld.IsEmpty ? b : Rect.Union(dirtyWorld, b);
            }

            if (!session.CreatedFragments.Remove(s))
            {
                session.OriginalRemoved.Add(s);
            }

            for (int rIdx = 0; rIdx < runs.Count; rIdx++)
            {
                var run = runs[rIdx];
                var frag = new StrokeItem
                {
                    Color = s.Color,
                    BaseThickness = s.BaseThickness,
                    IsHighlighter = s.IsHighlighter,
                    ShapeKind = s.IsHighlighter ? BoardTool.Highlighter : BoardTool.Pen,
                    Brush = s.Brush,
                    TextureSeed = s.TextureSeed,
                    RenderOrder = s.RenderOrder // Unified across BOTH WPF & D2D so Z-order survives save/reload!
                };
                frag.Points.AddRange(run);
                frag.RecomputeBounds();
                frag.GetOrCreateSnapshotChunks();

                AddStrokeO1(frag);
                _spatialIndex.Insert(frag);
                session.CreatedFragments.Add(frag);
                _stepAddedScratch.Add(frag);
            }
        }

        if (_stepRemovedScratch.Count == 0)
        {
            return BoardEditDelta.Empty;
        }

        return new BoardEditDelta
        {
            Kind = BoardEditKind.EraseStep,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            RemovedStrokes = _stepRemovedScratch,
            AddedStrokes = _stepAddedScratch,
            DirtyWorldRect = dirtyWorld,
            DocumentDirty = false
        };
    }

    /// <summary>
    /// Finalizes an erase gesture into a single undo entry and marks the document dirty.
    /// </summary>
    public BoardEditDelta CommitEraseSession(EraseSession? session)
    {
        if (session == null || !session.HasChanges) return BoardEditDelta.Empty;

        _page.PushUndo(new ReplaceStrokesAction(session.OriginalRemoved.ToList(), session.CreatedFragments.ToList()));
        _page.Touch();

        return new BoardEditDelta
        {
            Kind = BoardEditKind.EraseCommitted,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            DirtyWorldRect = Rect.Empty,
            DocumentDirty = true
        };
    }

    public BoardEditDelta AddImage(BoardImageItem item, bool pushUndo = true)
    {
        if (item == null) return BoardEditDelta.Empty;
        _page.Images.Add(item);
        if (pushUndo) _page.PushUndo(new AddImageAction(item));
        _page.Touch();
        return new BoardEditDelta
        {
            Kind = BoardEditKind.ImageAdded,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            AffectedImage = item,
            DirtyWorldRect = Rect.Empty,
            ImagesChanged = true,
            DocumentDirty = true
        };
    }

    public BoardEditDelta RemoveImage(BoardImageItem item, bool pushUndo = true)
    {
        if (item == null || !_page.Images.Remove(item)) return BoardEditDelta.Empty;
        if (pushUndo) _page.PushUndo(new RemoveImageAction(item));
        _page.Touch();
        return new BoardEditDelta
        {
            Kind = BoardEditKind.ImageRemoved,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            AffectedImage = item,
            DirtyWorldRect = Rect.Empty,
            ImagesChanged = true,
            DocumentDirty = true
        };
    }

    public bool BringImageToFront(BoardImageItem item)
    {
        int idx = _page.Images.IndexOf(item);
        if (idx < 0 || idx == _page.Images.Count - 1) return false;
        _page.Images.RemoveAt(idx);
        _page.Images.Add(item);
        return true;
    }

    public BoardEditDelta RotateImage(BoardImageItem item, double deltaDegrees)
    {
        if (item == null) return BoardEditDelta.Empty;
        item.RotationDegrees = ((item.RotationDegrees + deltaDegrees) % 360.0 + 360.0) % 360.0;
        _page.Touch();
        return new BoardEditDelta
        {
            Kind = BoardEditKind.ImageMutated,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            AffectedImage = item,
            DirtyWorldRect = Rect.Empty,
            ImagesChanged = true,
            DocumentDirty = true
        };
    }

    public BoardEditDelta ToggleImageLayer(BoardImageItem item)
    {
        if (item == null) return BoardEditDelta.Empty;
        item.IsAboveStrokes = !item.IsAboveStrokes;
        _page.Touch();
        return new BoardEditDelta
        {
            Kind = BoardEditKind.ImageMutated,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            AffectedImage = item,
            DirtyWorldRect = Rect.Empty,
            ImagesChanged = true,
            DocumentDirty = true
        };
    }

    public BoardEditDelta NotifyImagesMutated(BoardImageItem? item = null)
    {
        _page.Touch();
        return new BoardEditDelta
        {
            Kind = BoardEditKind.ImageMutated,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            AffectedImage = item,
            DirtyWorldRect = Rect.Empty,
            ImagesChanged = true,
            DocumentDirty = true
        };
    }

    public BoardEditDelta SetBackgroundColor(Color color)
    {
        _page.BackgroundColor = color;
        _page.Touch();
        return new BoardEditDelta
        {
            Kind = BoardEditKind.BackgroundChanged,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            DirtyWorldRect = Rect.Empty,
            BackgroundChanged = true,
            DocumentDirty = true
        };
    }

    public BoardEditDelta SetBackgroundPattern(BackgroundPattern pattern)
    {
        _page.Pattern = pattern;
        _page.Touch();
        return new BoardEditDelta
        {
            Kind = BoardEditKind.BackgroundChanged,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            DirtyWorldRect = Rect.Empty,
            BackgroundChanged = true,
            DocumentDirty = true
        };
    }

    public BoardEditDelta ClearPage()
    {
        if (_page.Strokes.Count == 0 && _page.Images.Count == 0) return BoardEditDelta.Empty;

        var action = new ClearPageAction(_page.Strokes, _page.Images);
        _page.Strokes.Clear();
        _strokeIndexMap.Clear();
        _spatialIndex.Clear();
        _page.Images.Clear();
        _page.MarkStructuralMutation();
        _page.PushUndo(action);

        return new BoardEditDelta
        {
            Kind = BoardEditKind.PageCleared,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            DirtyWorldRect = Rect.Empty,
            RequiresFullStrokeResync = true,
            ImagesChanged = true,
            DocumentDirty = true
        };
    }

    public BoardEditDelta Undo()
    {
        if (_page.UndoStack.Count == 0) return BoardEditDelta.Empty;
        var act = _page.UndoStack.Pop();
        act.Undo(_page);
        _page.MarkStructuralMutation();
        _page.RedoStack.Push(act);
        return SynchronizeAfterUndoRedo(act, isUndo: true);
    }

    public BoardEditDelta Redo()
    {
        if (_page.RedoStack.Count == 0) return BoardEditDelta.Empty;
        var act = _page.RedoStack.Pop();
        act.Redo(_page);
        _page.MarkStructuralMutation();
        _page.UndoStack.Push(act);
        return SynchronizeAfterUndoRedo(act, isUndo: false);
    }

    private BoardEditDelta SynchronizeAfterUndoRedo(IBoardUndoAction act, bool isUndo)
    {
        var kind = isUndo ? BoardEditKind.Undo : BoardEditKind.Redo;
        RebuildStrokeIndexMapOnly();

        IReadOnlyList<StrokeItem>? toRemove = null;
        IReadOnlyList<StrokeItem>? toAdd = null;
        bool imagesChanged = false;

        if (act is AddStrokeAction addAct)
        {
            _singleStrokeScratch.Clear();
            _singleStrokeScratch.Add(addAct.Stroke);
            if (isUndo) toRemove = _singleStrokeScratch;
            else toAdd = _singleStrokeScratch;
        }
        else if (act is RemoveStrokesAction remAct)
        {
            if (isUndo) toAdd = remAct.Removed;
            else toRemove = remAct.Removed;
        }
        else if (act is ReplaceStrokesAction repAct)
        {
            toRemove = isUndo ? repAct.Added : repAct.Removed;
            toAdd = isUndo ? repAct.Removed : repAct.Added;
        }
        else if (act is AddImageAction or RemoveImageAction)
        {
            imagesChanged = true;
            return new BoardEditDelta
            {
                Kind = kind,
                PageId = _page.Id,
                PageRevision = _page.Revision,
                DirtyWorldRect = Rect.Empty,
                ImagesChanged = true,
                DocumentDirty = true
            };
        }
        else
        {
            // ClearPageAction or custom plugin IBoardUndoAction -> rebuild spatial index cleanly
            ResyncFromPage();
            return new BoardEditDelta
            {
                Kind = kind,
                PageId = _page.Id,
                PageRevision = _page.Revision,
                DirtyWorldRect = Rect.Empty,
                RequiresFullStrokeResync = true,
                ImagesChanged = true,
                DocumentDirty = true
            };
        }

        Rect dirtyWorld = Rect.Empty;
        if (toRemove != null)
        {
            for (int i = 0; i < toRemove.Count; i++)
            {
                var s = toRemove[i];
                _spatialIndex.Remove(s);
                Rect r = InflateStrokeBounds(s);
                if (!r.IsEmpty) dirtyWorld = dirtyWorld.IsEmpty ? r : Rect.Union(dirtyWorld, r);
            }
        }
        if (toAdd != null)
        {
            for (int i = 0; i < toAdd.Count; i++)
            {
                var s = toAdd[i];
                if (s.Bounds.IsEmpty && s.Points.Count > 0) s.RecomputeBounds();
                if (s.RenderOrder == 0) s.RenderOrder = ++_renderOrderCounter;
                _spatialIndex.Insert(s);
                Rect r = InflateStrokeBounds(s);
                if (!r.IsEmpty) dirtyWorld = dirtyWorld.IsEmpty ? r : Rect.Union(dirtyWorld, r);
            }
        }

        return new BoardEditDelta
        {
            Kind = kind,
            PageId = _page.Id,
            PageRevision = _page.Revision,
            SingleAddedStroke = (toRemove == null || toRemove.Count == 0) && toAdd != null && toAdd.Count == 1 ? toAdd[0] : null,
            AddedStrokes = toAdd,
            RemovedStrokes = toRemove,
            DirtyWorldRect = dirtyWorld,
            ImagesChanged = imagesChanged,
            DocumentDirty = true
        };
    }

    private void RebuildStrokeIndexMapOnly()
    {
        _strokeIndexMap.Clear();
        var strokes = _page.Strokes;
        for (int i = 0; i < strokes.Count; i++)
        {
            _strokeIndexMap[strokes[i]] = i;
        }
    }

    private void AddStrokeO1(StrokeItem s)
    {
        int idx = _page.Strokes.Count;
        _page.Strokes.Add(s);
        _strokeIndexMap[s] = idx;
    }

    private bool RemoveStrokeO1(StrokeItem s)
    {
        if (!_strokeIndexMap.TryGetValue(s, out int idx)
            || idx < 0
            || idx >= _page.Strokes.Count
            || !ReferenceEquals(_page.Strokes[idx], s))
        {
            RebuildStrokeIndexMapOnly();
            if (!_strokeIndexMap.TryGetValue(s, out idx)) return false;
        }

        int lastIdx = _page.Strokes.Count - 1;
        if (idx != lastIdx)
        {
            var moved = _page.Strokes[lastIdx];
            _page.Strokes[idx] = moved;
            _strokeIndexMap[moved] = idx;
        }
        _page.Strokes.RemoveAt(lastIdx);
        _strokeIndexMap.Remove(s);
        _page.MarkStructuralMutation();
        return true;
    }

    public static Rect InflateStrokeBounds(StrokeItem s)
    {
        if (s.Bounds.IsEmpty && s.Points.Count > 0) s.RecomputeBounds();
        if (s.Bounds.IsEmpty) return Rect.Empty;
        var r = s.Bounds;
        double pad = s.BaseThickness * 1.4 + 6.0;
        r.Inflate(pad, pad);
        return r;
    }
}
