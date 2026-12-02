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
    [Parameter, EditorRequired] public Func<ScenarioRangeFlowNode, int, Task<ScenarioFlowRangePage>> LoadRangePage { get; set; } = default!;
    [Parameter, EditorRequired] public Func<CaptureEventKey, string, Task<byte[]>> ReadRangeImage { get; set; } = default!;
    [Parameter] public string ModulePath { get; set; } = "./scenario-flow.js";
    [Parameter, EditorRequired] public Func<ScenarioRangeFlowGraph, Task<ScenarioRangeFlowGraph>> CommitDiagram { get; set; } = default!;
    [Parameter, EditorRequired] public Func<ScenarioRangeFlowGraph, ScenarioRangeFlowMergeSelection, Task<ScenarioRangeFlowGraph>> PreviewMerge { get; set; } = default!;

    private enum EditMode { None, Source, Target, Connection, MergeFrom, MergeTo, MergePreview }
    private readonly string _arrowId = $"flow-arrow-{Guid.NewGuid():N}";
    private readonly string _highlightId = $"flow-active-arrow-{Guid.NewGuid():N}";
    private ScenarioRangeFlowGraph? _laidOutGraph;
    private ScenarioRangeFlowGraph? _current, _draft;
    private EditMode _mode;
    private string? _chartId;
    private string? _chartBeforePreview, _fromId, _editError;
    private ScenarioRangeFlowEdge? _edge;
    private readonly Dictionary<string, string> _mergeFrom = [], _mergeTo = [];
    private bool _remove, _busy, _focusEditAction, _focusViewport;
    private ElementReference _root, _editAction, _viewport;
    private IJSObjectReference? _module;
    private DotNetObjectReference<ScenarioFlowView>? _receiver;
    private ScenarioRangeFlowNode? _reading;
    private ScenarioRangeFlowNode[] _nodes = [];
    private readonly Dictionary<string, (int X, int Y)> _positions = [];
    private readonly Dictionary<string, string> _numbers = [];
    private readonly List<(ScenarioRangeFlowEdge Edge, string Path, bool Revisit)> _edges = [];
    private int _canvasWidth = 1, _canvasHeight = 1;
    private int _viewportRevision;
    private int _zoomIndex = DefaultZoom;
    private bool _fit, _overview = true;

    private ScenarioRangeFlowGraph Current => _current ?? Graph;
    private ScenarioRangeFlowGraph Diagram => _mode == EditMode.MergePreview ? _draft! : Current;
    private bool CanSelectEdge => (_mode is EditMode.None or EditMode.Connection) && _draft is null;
    private bool IsPickingNode => _mode is EditMode.Source or EditMode.Target or EditMode.Connection or EditMode.MergeFrom or EditMode.MergeTo;
    private int Zoom => ZoomLevels[_zoomIndex];
    private int Scaled(int size) => _fit ? size : (int)Math.Ceiling(size * Zoom / 100d);

    private string EditLabel => _mode switch
    {
        EditMode.Source => "接続元",
        EditMode.Target => "接続先",
        EditMode.Connection => "接続",
        EditMode.MergeFrom => "マージ元",
        EditMode.MergeTo => "マージ先",
        EditMode.MergePreview => "マージ結果",
        _ => ""
    };

    private string? EditTarget
    {
        get
        {
            if (_edge is { } edge) return EdgeLabel(edge);
            if (_fromId is { } from) return NodeLabel(from);
            if (_mergeFrom.Count == 0) return null;

            var sources = string.Join("、", _mergeFrom.Values);
            return _mergeTo.Count == 0 ? sources : $"{sources} → {string.Join("、", _mergeTo.Values)}";
        }
    }

    private Task OpenNodeAsync(ScenarioRangeFlowNode node)
    {
        if (_busy) return Task.CompletedTask;
        switch (_mode)
        {
            case EditMode.Source:
                _fromId = node.Id;
                _mode = EditMode.Target;
                return Task.CompletedTask;
            case EditMode.Target:
                return StageConnectionAsync(_fromId!, node.Id);
            case EditMode.MergeFrom:
                _mergeTo.Remove(node.Id);
                if (!_mergeFrom.Remove(node.Id)) _mergeFrom.Add(node.Id, NodeLabel(node.Id));
                return Task.CompletedTask;
            case EditMode.MergeTo:
                if (!_mergeFrom.ContainsKey(node.Id) && !_mergeTo.Remove(node.Id)) _mergeTo.Add(node.Id, NodeLabel(node.Id));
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

    private void StartConnection()
    {
        ResetEdit();
        _mode = EditMode.Source;
        _focusViewport = true;
    }

    private void StartMerge()
    {
        ResetEdit();
        _mode = EditMode.MergeFrom;
        _focusViewport = true;
    }

    private void ChooseMergeTargets()
    {
        _mode = EditMode.MergeTo;
        _focusViewport = true;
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
    public Task ConnectNodesAsync(string from, string to) => InvokeAsync(async () =>
    {
        if (_mode == EditMode.None && Current.Nodes.Any(node => node.Id == from) && Current.Nodes.Any(node => node.Id == to))
            await StageConnectionAsync(from, to);
        StateHasChanged();
    });

    private Task StageConnectionAsync(string from, string to)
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
        return Task.CompletedTask;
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
            var result = await PreviewMerge(current, new(_mergeFrom.Keys.ToArray(), _mergeTo.Keys.ToArray()));
            if (!ReferenceEquals(current, Current)) return;
            _chartBeforePreview = _chartId;
            _chartId = result.Charts.First(chart => chart.NodeIds.Any(id => !current.Nodes.Any(n => n.Id == id))).Id;
            _draft = result;
            _mode = EditMode.MergePreview;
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
            _current = graph;
            ResetEdit();
            Layout();
            _focusViewport = true;
        }
        catch (Exception ex) { _editError = ex.Message; }
        finally { _busy = false; }
    }

    private void ChooseAgain()
    {
        if (_mode == EditMode.MergePreview) _chartId = _chartBeforePreview;
        _mode = EditMode.MergeFrom;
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
        if (_mode == EditMode.MergePreview) _chartId = _chartBeforePreview;
        ResetEdit();
        Layout();
        _focusViewport = true;
    }

    private void ResetEdit()
    {
        _mode = EditMode.None;
        _fromId = _chartBeforePreview = _editError = null;
        _edge = null;
        _draft = null;
        _remove = false;
        _mergeFrom.Clear();
        _mergeTo.Clear();
    }

    private string? NodeSelection(string id) =>
        _mergeFrom.ContainsKey(id) || _fromId == id || _edge?.FromId == id ? "flow-node-from" :
        _mergeTo.ContainsKey(id) || _edge?.ToId == id ? "flow-node-to" : null;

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

    private void ChangeChart()
    {
        _zoomIndex = DefaultZoom;
        _fit = false;
        _overview = true;
        _viewportRevision++;
        Layout();
    }

    private void Fit() => _fit = true;
    private void ZoomOut()
    {
        _zoomIndex = Math.Max(0, _zoomIndex - 1);
        _overview = false;
    }
    private void ZoomIn()
    {
        _zoomIndex = _fit ? DefaultZoom : Math.Min(ZoomLevels.Length - 1, _zoomIndex + 1);
        _fit = false;
        _overview = false;
    }

    private void Layout()
    {
        _positions.Clear();
        _edges.Clear();
        _numbers.Clear();
        var diagram = Diagram;
        var chart = diagram.Charts.FirstOrDefault(c => c.Id == _chartId) ?? diagram.Charts.FirstOrDefault();
        _chartId = chart?.Id;
        var nodesById = diagram.Nodes.ToDictionary(node => node.Id);
        _nodes = chart?.NodeIds.Select(id => nodesById[id]).ToArray() ?? [];
        if (_nodes.Length == 0)
            return;

        // Show only the provided relationships within this chart, never infer edges from names or positions.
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

        foreach (var node in _nodes) _numbers[node.Id] = (levels[order[node.Id]] + 1).ToString();
        foreach (var (id, ends) in outgoing)
        {
            var branches = ends.Where(edge => !returns.Contains(edge)).ToArray();
            if (branches.Length < 2) continue;
            for (var i = 0; i < branches.Length; i++)
            {
                var target = branches[i].ToId;
                if (incoming[order[target]] == 1) _numbers[target] = $"{levels[order[id]] + 2}{BranchLetter(i)}";
            }
        }

        var rows = _nodes.GroupBy(node => levels[order[node.Id]]).ToArray();
        var columns = rows.Max(r => r.Count());
        _canvasWidth = Margin * 2 + (columns - 1) * ColumnStep + NodeWidth;
        _canvasHeight = Margin * 2 + levels.Max() * RowStep + NodeHeight;
        foreach (var row in rows)
        {
            var left = Margin + (columns - row.Count()) * ColumnStep / 2;
            foreach (var node in row)
            {
                _positions.Add(node.Id, (left, Margin + row.Key * RowStep));
                left += ColumnStep;
            }
        }
        _nodes = rows.OrderBy(row => row.Key).SelectMany(row => row).ToArray();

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
