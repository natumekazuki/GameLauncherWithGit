using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace GameLauncherWithGit.Components;

public partial class ScenarioFlowView
{
    private const int NodeWidth = 178;
    private const int NodeHeight = 75;
    private const int FocusInset = 6;
    private const int RowStep = 132;
    private const int ColumnStep = 222;
    private const int Margin = 26;
    private const int DefaultZoom = 2;
    private static readonly int[] ZoomLevels = [50, 75, 100, 125, 150, 200];

    [Parameter, EditorRequired] public ScenarioRangeFlowGraph Graph { get; set; } = new([], [], []);
    [Parameter] public bool MatchingComplete { get; set; }
    [Parameter, EditorRequired] public Func<ScenarioRangeFlowNode, string[]?>? ReadText { get; set; }
    [Parameter, EditorRequired] public Func<ScenarioRangeFlowNode, int, Task<ScenarioFlowRangePage>> LoadRangePage { get; set; } = default!;
    [Parameter, EditorRequired] public Func<CaptureEventKey, string, Task<byte[]>> ReadRangeImage { get; set; } = default!;
    [Parameter] public string ModulePath { get; set; } = "./scenario-flow.js";
    [Parameter, EditorRequired] public Func<ScenarioRangeFlowGraph, Task<ScenarioRangeFlowGraph>> CommitDiagram { get; set; } = default!;
    [Parameter, EditorRequired] public Func<ScenarioRangeFlowGraph, ScenarioRangeFlowMergeSelection, Task<ScenarioRangeFlowGraph>> PreviewMerge { get; set; } = default!;

    private enum EditMode { None, Target, Connection, MergeSelection, MergePreview }
    private readonly string _arrowId = $"flow-arrow-{Guid.NewGuid():N}";
    private readonly string _highlightId = $"flow-active-arrow-{Guid.NewGuid():N}";
    private ScenarioRangeFlowGraph? _laidOutGraph;
    private ScenarioRangeFlowGraph? _current, _draft;
    private EditMode _mode;
    private string? _fromId, _editError;
    private ScenarioRangeFlowEdge? _edge;
    private readonly List<(string Id, string Label, bool From)> _mergeNodes = [];
    private bool CanPreviewMerge => _mergeNodes.Any(node => node.From) && _mergeNodes.Any(node => !node.From);
    private bool _remove, _busy, _focusEditAction, _focusViewport;
    private string? _revealId;
    private ElementReference _root, _editAction, _viewport;
    private IJSObjectReference? _module;
    private DotNetObjectReference<ScenarioFlowView>? _receiver;
    private ScenarioRangeFlowNode? _reading;
    private ScenarioRangeFlowNode[] _nodes = [];
    private readonly Dictionary<string, (int X, int Y)> _positions = [];
    private readonly Dictionary<string, string> _numbers = [];
    private readonly List<(ScenarioRangeFlowEdge Edge, string Path, bool Revisit)> _edges = [];
    private int _canvasWidth = 1, _canvasHeight = 1;
    private int _zoomIndex = DefaultZoom;
    private bool _fit;

    private ScenarioRangeFlowGraph Current => _current ?? Graph;
    private ScenarioRangeFlowGraph Diagram => _mode == EditMode.MergePreview ? _draft! : Current;
    private bool CanSelectEdge => (_mode is EditMode.None or EditMode.Connection) && _draft is null;
    private int Zoom => ZoomLevels[_zoomIndex];
    private int Scaled(int size) => _fit ? size : (int)Math.Ceiling(size * Zoom / 100d);

    private string EditLabel => _mode switch
    {
        EditMode.Target => "接続先",
        EditMode.Connection => "接続",
        EditMode.MergeSelection => "マージ",
        EditMode.MergePreview => "マージのプレビュー",
        _ => ""
    };

    private string? EditTarget
    {
        get
        {
            if (_edge is { } edge) return EdgeLabel(edge);
            if (_fromId is { } from) return NodeLabel(from);
            var sources = string.Join("、", _mergeNodes.Where(node => node.From).Select(node => node.Label));
            var targets = string.Join("、", _mergeNodes.Where(node => !node.From).Select(node => node.Label));
            return sources.Length == 0 ? targets : targets.Length == 0 ? sources : $"{sources} → {targets}";
        }
    }

    private Task OpenNodeAsync(ScenarioRangeFlowNode node)
    {
        if (_busy) return Task.CompletedTask;
        switch (_mode)
        {
            case EditMode.Target:
                StageConnection(_fromId!, node.Id);
                return Task.CompletedTask;
            case EditMode.Connection when _draft is not null:
            case EditMode.MergePreview:
                return Task.CompletedTask;
        }
        _reading = node;
        return Task.CompletedTask;
    }

    private void CloseReader() => _reading = null;

    protected override void OnParametersSet()
    {
        if (ReferenceEquals(_laidOutGraph, Graph))
            return;

        _laidOutGraph = Graph;
        _current = Graph;
        ResetEdit();
        Layout();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_revealId is { } id && _module is not null)
        {
            _revealId = null;
            await _module.InvokeVoidAsync("revealNode", _viewport, id);
        }
        if (_focusEditAction)
        {
            _focusEditAction = false;
            await _editAction.FocusAsync(preventScroll: true);
        }
        else if (_focusViewport)
        {
            _focusViewport = false;
            await _viewport.FocusAsync(preventScroll: true);
        }
        if (_module is not null) return;
        _module = await JS.InvokeAsync<IJSObjectReference>("import", ModulePath);
        _receiver = DotNetObjectReference.Create(this);
        await _module.InvokeVoidAsync("observeDiagram", _root, _receiver);
    }

    private void BeginConnection(string id)
    {
        if (_mode == EditMode.Target)
        {
            StageConnection(_fromId!, id);
            return;
        }
        ResetEdit();
        _fromId = id;
        _mode = EditMode.Target;
    }

    private void ToggleMergeNode(string id)
    {
        if (_mode != EditMode.MergeSelection) ResetEdit();
        var index = _mergeNodes.FindIndex(node => node.Id == id);
        if (index >= 0) _mergeNodes.RemoveAt(index);
        else _mergeNodes.Add((id, NodeLabel(id), !_mergeNodes.Any(node => node.From)));
        _mode = _mergeNodes.Count == 0 ? EditMode.None : EditMode.MergeSelection;
    }

    private void SwapMergeRole(string id)
    {
        var index = _mergeNodes.FindIndex(node => node.Id == id);
        if (index < 0) return;
        var node = _mergeNodes[index];
        _mergeNodes[index] = (node.Id, node.Label, !node.From);
    }

    private void SelectEdge(ScenarioRangeFlowEdge edge)
    {
        ResetEdit();
        _edge = edge;
        _mode = EditMode.Connection;
        _focusEditAction = true;
    }

    private void SelectEdgeWithKey(KeyboardEventArgs args, ScenarioRangeFlowEdge edge)
    {
        if (args.Key is " " or "Enter") SelectEdge(edge);
    }

    [JSInvokable]
    public Task ConnectNodesAsync(string from, string to) => InvokeAsync(() =>
    {
        if (_mode is EditMode.None or EditMode.Target && Current.Nodes.Any(node => node.Id == from) && Current.Nodes.Any(node => node.Id == to))
            StageConnection(from, to);
        StateHasChanged();
    });

    private void StageConnection(string from, string to)
    {
        var existing = Current.Edges.FirstOrDefault(edge => edge.FromId == from && edge.ToId == to);
        if (existing is not null) SelectEdge(existing);
        else
        {
            _edge = new(from, to);
            _draft = ScenarioRangeFlowEdits.Connect(Current, from, to);
            _mode = EditMode.Connection;
            _focusEditAction = true;
        }
    }

    private void RemoveEdge()
    {
        _remove = true;
        _draft = Current with { Edges = Current.Edges.Where(edge => edge != _edge).ToArray() };
        _focusEditAction = true;
    }

    private async Task PreviewAsync()
    {
        _busy = true;
        _editError = null;
        try
        {
            var current = Current;
            var result = await PreviewMerge(current, new(_mergeNodes.Where(node => node.From).Select(node => node.Id).ToArray(),
                _mergeNodes.Where(node => !node.From).Select(node => node.Id).ToArray()));
            if (!ReferenceEquals(current, Current)) return;
            _draft = result;
            _mode = EditMode.MergePreview;
            _revealId = result.Nodes.FirstOrDefault(node => !current.Nodes.Any(previous => previous.Id == node.Id))?.Id;
            _focusEditAction = true;
            Layout();
        }
        catch (Exception ex) { _editError = ex.Message; }
        finally { _busy = false; }
    }

    private async Task SaveAsync()
    {
        _busy = true;
        _editError = null;
        try
        {
            var graph = await CommitDiagram(_draft!);
            if (Graph.Version is { } latest && graph.Version is { } saved && latest.Observation.CaptureGameId != saved.Observation.CaptureGameId)
                return;
            _laidOutGraph = _current = graph;
            ResetEdit();
            Layout();
            _focusViewport = true;
        }
        catch (Exception ex) { _editError = ex.Message; }
        finally { _busy = false; }
    }

    private void ChooseAgain()
    {
        _mode = EditMode.MergeSelection;
        _draft = null;
        _editError = null;
        Layout();
        _focusViewport = true;
    }

    private void HandleKeys(KeyboardEventArgs args)
    {
        if (args.Key == "Escape" && !_busy && _mode != EditMode.None) CancelEdit();
    }

    private void CancelEdit()
    {
        ResetEdit();
        Layout();
        _focusViewport = true;
    }

    private void ResetEdit()
    {
        _mode = EditMode.None;
        _fromId = _editError = null;
        _edge = null;
        _draft = null;
        _remove = false;
        _mergeNodes.Clear();
    }

    private string? NodeSelection(string id) =>
        _mergeNodes.Any(node => node.Id == id && node.From) || _fromId == id || _edge?.FromId == id ? "flow-node-from" :
        _mergeNodes.Any(node => node.Id == id) || _edge?.ToId == id ? "flow-node-to" : null;

    private string EdgeLabel(ScenarioRangeFlowEdge edge) => $"{NodeLabel(edge.FromId)} → {NodeLabel(edge.ToId)}";

    private string NodeLabel(string id)
    {
        var name = Current.Nodes.First(node => node.Id == id).Name;
        return _numbers.TryGetValue(id, out var number) ? $"{number} {name}" : name;
    }

    public async ValueTask DisposeAsync()
    {
        if (_module is not null)
        {
            try
            {
                await _module.InvokeVoidAsync("unobserveDiagram", _root);
                await _module.DisposeAsync();
            }
            catch (JSDisconnectedException) { }
        }
        _receiver?.Dispose();
    }

    private void Fit() => _fit = true;
    private void ZoomOut()
    {
        _zoomIndex = Math.Max(0, _zoomIndex - 1);
    }
    private void ZoomIn()
    {
        _zoomIndex = _fit ? DefaultZoom : Math.Min(ZoomLevels.Length - 1, _zoomIndex + 1);
        _fit = false;
    }

    private void Layout()
    {
        _positions.Clear();
        _edges.Clear();
        _numbers.Clear();
        var diagram = Diagram;
        var nodesById = diagram.Nodes.ToDictionary(node => node.Id);
        _nodes = diagram.Charts.SelectMany(chart => chart.NodeIds).Select(id => nodesById[id]).ToArray();
        if (_nodes.Length == 0)
            return;

        var order = _nodes.Select((node, i) => (node.Id, Index: i)).ToDictionary(x => x.Id, x => x.Index);
        var edges = diagram.Edges.Where(e => order.ContainsKey(e.FromId) && order.ContainsKey(e.ToId)).ToArray();

        var outgoing = edges.GroupBy(e => e.FromId).ToDictionary(g => g.Key, g => g.ToArray());
        var inputs = edges.Where(e => e.FromId != e.ToId).Select(e => e.ToId).ToHashSet();
        var returns = FindReturns(_nodes.OrderBy(node => inputs.Contains(node.Id)).Select(node => node.Id), outgoing);

        // Rank only the acyclic part so a merge stays below its forward inputs, even if it was
        // first observed on a shorter path. Cycles are represented by their return arrows.
        var levels = new int[_nodes.Length];
        var indegrees = new int[_nodes.Length];
        foreach (var edge in edges.Where(e => !returns.Contains(e)))
            indegrees[order[edge.ToId]]++;
        var incoming = indegrees.ToArray();
        var queue = new Queue<string>(_nodes.Where(node => indegrees[order[node.Id]] == 0).Select(node => node.Id));
        while (queue.TryDequeue(out var id))
        {
            var from = order[id];
            foreach (var edge in outgoing.GetValueOrDefault(id) ?? [])
            {
                if (returns.Contains(edge))
                    continue;
                var to = order[edge.ToId];
                levels[to] = Math.Max(levels[to], levels[from] + 1);
                if (--indegrees[to] == 0)
                    queue.Enqueue(edge.ToId);
            }
        }

        var bands = diagram.Charts.Select(chart => chart.NodeIds.GroupBy(id => levels[order[id]]).OrderBy(row => row.Key).ToArray())
            .Where(band => band.Length > 0).ToArray();
        var peers = bands.SelectMany(band => band).SelectMany(row => row.Select(id => (Id: id, Row: row)))
            .ToDictionary(entry => entry.Id, entry => entry.Row);
        var bodies = new Dictionary<string, string[]?>();
        string[]? Body(string id)
        {
            if (!bodies.TryGetValue(id, out var body)) bodies[id] = body = ReadText?.Invoke(nodesById[id]);
            return body;
        }
        foreach (var node in _nodes) _numbers[node.Id] = (levels[order[node.Id]] + 1).ToString();
        foreach (var ends in outgoing.Values)
        foreach (var branchRow in ends.Where(edge => !returns.Contains(edge)).Select(edge => edge.ToId)
                     .GroupBy(id => levels[order[id]]).Where(group => group.Count() > 1))
        {
            var known = branchRow.Select(id => (Id: id, Text: Body(id))).Where(branch => branch.Text is not null).ToArray();
            var letter = 0;
            foreach (var (id, body) in known)
            {
                if (incoming[order[id]] != 1 ||
                    !known.Any(other => !body!.SequenceEqual(other.Text!, StringComparer.Ordinal)) ||
                    peers[id].Any(other => other != id && Body(other) is { } text && body!.SequenceEqual(text, StringComparer.Ordinal)))
                    continue;
                _numbers[id] = $"{branchRow.Key + 1}{BranchLetter(letter++)}";
            }
        }

        var columns = bands.SelectMany(band => band).Max(row => row.Count());
        _canvasWidth = Margin * 2 + (columns - 1) * ColumnStep + NodeWidth;
        var top = Margin;
        foreach (var band in bands)
        {
            foreach (var row in band)
            {
                var left = Margin + (columns - row.Count()) * ColumnStep / 2;
                foreach (var id in row)
                {
                    _positions.Add(id, (left, top + row.Key * RowStep));
                    left += ColumnStep;
                }
            }
            top += band[^1].Key * RowStep + NodeHeight + Margin * 2;
        }
        _canvasHeight = top - Margin;
        _nodes = bands.SelectMany(band => band).SelectMany(row => row).Select(id => nodesById[id]).ToArray();

        var outgoingPorts = edges.GroupBy(edge => edge.FromId).ToDictionary(group => group.Key,
            group => group.OrderBy(edge => _positions[edge.ToId].X).ToArray());
        var incomingPorts = edges.GroupBy(edge => edge.ToId).ToDictionary(group => group.Key,
            group => group.OrderBy(edge => _positions[edge.FromId].X).ToArray());
        foreach (var edge in edges)
        {
            var from = _positions[edge.FromId];
            var to = _positions[edge.ToId];
            var revisit = returns.Contains(edge);
            var nearLeft = from.X + NodeWidth / 2 <= _canvasWidth / 2;
            var rail = revisit ? Margin / 4 : nearLeft ? Margin * 3 / 4 : _canvasWidth - Margin / 2;
            var sourcePort = Port(edge, outgoingPorts[edge.FromId]);
            var targetPort = Port(edge, incomingPorts[edge.ToId]);
            _edges.Add((edge, EdgePath(from, to, rail, sourcePort, targetPort), revisit));
        }
    }

    private static int Port(ScenarioRangeFlowEdge edge, ScenarioRangeFlowEdge[] neighbors) =>
        NodeWidth / 4 + (Array.IndexOf(neighbors, edge) + 1) * (NodeWidth / 2) / (neighbors.Length + 1);

    private static string BranchLetter(int index)
    {
        var result = "";
        do
        {
            result = (char)('A' + index % 26) + result;
            index = index / 26 - 1;
        } while (index >= 0);
        return result;
    }

    private static HashSet<ScenarioRangeFlowEdge> FindReturns(IEnumerable<string> roots,
        Dictionary<string, ScenarioRangeFlowEdge[]> outgoing)
    {
        var visited = new HashSet<string>();
        var active = new HashSet<string>();
        var returns = new HashSet<ScenarioRangeFlowEdge>();
        var stack = new Stack<(string Id, int Next)>();
        foreach (var root in roots)
        {
            if (!visited.Add(root))
                continue;
            active.Add(root);
            stack.Push((root, 0));
            while (stack.TryPop(out var frame))
            {
                var edges = outgoing.GetValueOrDefault(frame.Id);
                if (edges is null || frame.Next == edges.Length)
                {
                    active.Remove(frame.Id);
                    continue;
                }

                stack.Push((frame.Id, frame.Next + 1));
                var edge = edges[frame.Next];
                if (active.Contains(edge.ToId))
                    returns.Add(edge);
                else if (visited.Add(edge.ToId))
                {
                    active.Add(edge.ToId);
                    stack.Push((edge.ToId, 0));
                }
            }
        }
        return returns;
    }

    private static string EdgePath((int X, int Y) from, (int X, int Y) to, int rail,
        int fromPort = NodeWidth / 2, int toPort = NodeWidth / 2)
    {
        var start = (X: from.X + fromPort, Y: from.Y + NodeHeight);
        var end = (X: to.X + toPort, Y: to.Y);
        if (from == to)
            return $"M {from.X + NodeWidth} {from.Y + 52} C {from.X + NodeWidth + 22} {from.Y + 52}, {from.X + NodeWidth + 22} {from.Y + 22}, {from.X + NodeWidth} {from.Y + 22}";
        if (to.Y - from.Y == RowStep)
            return $"M {start.X} {start.Y} C {start.X} {start.Y + 34}, {end.X} {end.Y - 34}, {end.X} {end.Y}";

        // Route shortcuts and returns around intervening cards. Use a separate port from the
        // adjacent-row path so the arrowheads at a merge do not cover each other.
        if (to.Y <= from.Y)
            return $"M {start.X} {start.Y} V {start.Y + 18} H {rail} V {to.Y + NodeHeight / 2} H {(rail < to.X ? to.X : to.X + NodeWidth)}";
        const int gutter = 18;
        return $"M {start.X} {start.Y} V {start.Y + gutter} H {rail} V {end.Y - gutter} H {end.X} V {end.Y}";
    }
}
