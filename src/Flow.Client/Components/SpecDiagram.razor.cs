using System.Text;
using System.Xml;
using System.Xml.Linq;
using Flow.Shared.Contracts.Ai;
using Microsoft.AspNetCore.Components;

namespace Flow.Client.Components;

public partial class SpecDiagram
{
    [Parameter, EditorRequired] public AiDiagramResponse Diagram { get; set; } = default!;
    [Parameter] public EventCallback OnClose { get; set; }

    private sealed record Route(int From, int To, string? Label, int Lane)
    {
        public int Start => Math.Min(From, To);
        public int End => Math.Max(From, To);
        public bool Direct => Lane == 0;
        public bool Returns => To <= From;
    }

    private readonly List<Route> _routes = [];
    private int _left;
    private int _right;
    private string _download = "";
    private AiDiagramResponse? _rendered;

    protected override void OnParametersSet()
    {
        if (ReferenceEquals(Diagram, _rendered)) return;
        _rendered = Diagram;
        _routes.Clear();
        _left = _right = 0;
        var index = Diagram.Nodes.Select((node, i) => (node.Id, i)).ToDictionary(n => n.Id, n => n.i);
        // Порядок шагов задан ТЗ. Для обходов и возвратов переиспользуем полосы без пересечений.
        foreach (var edge in Diagram.Edges)
        {
            var route = new Route(index[edge.From], index[edge.To], edge.Label, 0);
            if (route.To != route.From + 1)
            {
                var lane = 1;
                while (_routes.Any(r => r.Returns == route.Returns && r.Lane == lane &&
                                        r.Start <= route.End && route.Start <= r.End))
                    lane++;
                route = route with { Lane = lane };
                if (route.Returns) _left = Math.Max(_left, lane);
                else _right = Math.Max(_right, lane);
            }
            _routes.Add(route);
        }
        _download = Export();
    }

    private string GridStyle => $"--left:{_left * 18}px;--right:{_right * 18}px";

    private string RouteStyle(Route edge)
    {
        var lanes = edge.Returns ? _left : _right;
        return $"grid-row:{edge.Start + 1} / {Math.Max(edge.Start + 2, edge.End + 1)};" +
               $"width:calc(10px + (100% - 10px) * {edge.Lane} / {lanes})";
    }

    private string Export()
    {
        var root = new XElement("root",
            new XElement("mxCell", new XAttribute("id", "0")),
            new XElement("mxCell", new XAttribute("id", "1"), new XAttribute("parent", "0")));
        var x = 48 + _left * 40;
        const int width = 320;
        var y = 40;
        var centers = new List<int>();
        for (var i = 0; i < Diagram.Nodes.Count; i++)
        {
            var text = Diagram.Nodes[i].Label;
            var height = 60 + 20 * (text.Length / 36);
            centers.Add(y + height / 2);
            root.Add(new XElement("mxCell", new XAttribute("id", $"n{i}"), new XAttribute("parent", "1"),
                new XAttribute("vertex", "1"), new XAttribute("value", PlainText(text)),
                new XAttribute("style", "rounded=1;whiteSpace=wrap;html=0;fontSize=14;spacing=8;"),
                new XElement("mxGeometry", new XAttribute("as", "geometry"), new XAttribute("x", x),
                    new XAttribute("y", y), new XAttribute("width", width), new XAttribute("height", height))));
            y += height + 72;
        }

        for (var i = 0; i < _routes.Count; i++)
        {
            var edge = _routes[i];
            var geometry = new XElement("mxGeometry", new XAttribute("as", "geometry"), new XAttribute("relative", "1"));
            const string line = "edgeStyle=orthogonalEdgeStyle;rounded=1;html=0;endArrow=block;endFill=1;";
            var anchors = "exitX=0.5;exitY=1;entryX=0.5;entryY=0;";
            if (!edge.Direct)
            {
                var side = edge.Returns ? 0 : 1;
                var rail = edge.Returns ? x - edge.Lane * 40 : x + width + edge.Lane * 40;
                var loop = edge.From == edge.To;
                anchors = $"exitX={side};entryX={side};" + (loop ? "exitY=0.3;entryY=0.7;" : "exitY=0.5;entryY=0.5;");
                geometry.Add(new XElement("Array", new XAttribute("as", "points"),
                    Point(rail, centers[edge.From] - (loop ? 12 : 0)), Point(rail, centers[edge.To] + (loop ? 12 : 0))));
            }
            root.Add(new XElement("mxCell", new XAttribute("id", $"e{i}"), new XAttribute("parent", "1"),
                new XAttribute("edge", "1"), new XAttribute("value", PlainText(edge.Label ?? "")),
                new XAttribute("source", $"n{edge.From}"), new XAttribute("target", $"n{edge.To}"),
                new XAttribute("style", line + anchors), geometry));
        }

        var file = new XElement("mxfile", new XElement("diagram", new XAttribute("name", "Процесс"),
            new XElement("mxGraphModel", new XAttribute("page", "0"), root)));
        return "data:application/xml;base64," +
               Convert.ToBase64String(Encoding.UTF8.GetBytes(file.ToString(SaveOptions.DisableFormatting)));
    }

    private static XElement Point(int x, int y) => new("mxPoint", new XAttribute("x", x), new XAttribute("y", y));

    private static string PlainText(string text) => string.Concat(text.EnumerateRunes()
        .Where(r => r.Value > char.MaxValue || XmlConvert.IsXmlChar((char)r.Value)));
}
