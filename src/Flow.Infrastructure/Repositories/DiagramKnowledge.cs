using System.Text;
using System.Xml;

namespace Flow.Infrastructure.Repositories;

/// <summary>Одна несжатая страница draw.io. В контекст попадают только подписи и идентификаторы переходов.</summary>
internal static class DiagramKnowledge
{
    private const int MaxBytes = 1024 * 1024;
    private const int MaxCells = 2000;
    private const int MaxSections = 250;

    public static IReadOnlyList<string> Sections(string xml)
    {
        if (string.IsNullOrEmpty(xml) || xml.Length > MaxBytes || Encoding.UTF8.GetByteCount(xml) > MaxBytes ||
            xml.Contains('\uFFFD')) return [];

        using var input = new StringReader(xml[0] == '\uFEFF' ? xml[1..] : xml);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxBytes,
            IgnoreComments = true,
            IgnoreWhitespace = true
        });
        try { return ReadGraph(reader); }
        catch (XmlException) { return []; }
    }

    private static IReadOnlyList<string> ReadGraph(XmlReader reader)
    {
        var path = new Stack<string>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var nodes = new Dictionary<string, string?>(StringComparer.Ordinal);
        var edges = new List<(string Id, string From, string To, string Label)>();
        string? page = null;
        var title = "";
        var modelSeen = false;
        var rootSeen = false;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.XmlDeclaration) continue;
            if (reader.NodeType == XmlNodeType.EndElement)
            {
                path.Pop();
                continue;
            }
            if (reader.NodeType != XmlNodeType.Element || reader.NamespaceURI.Length != 0) return [];

            path.TryPeek(out var parent);
            switch (parent, reader.Name)
            {
                case (null, "mxfile"):
                    break;
                case (null or "mxfile", "diagram") when page is null:
                    page = reader.GetAttribute("id") ?? "1";
                    if (!IsId(page) || Label(reader.GetAttribute("name")) is not { } name) return [];
                    title = name;
                    break;
                case (null or "diagram", "mxGraphModel") when !modelSeen:
                    modelSeen = true;
                    break;
                case ("mxGraphModel", "root") when !rootSeen:
                    rootSeen = true;
                    break;
                case ("root", "mxCell"):
                    var id = reader.GetAttribute("id");
                    if (id is null || !IsId(id) || !ids.Add(id) || ids.Count > MaxCells) return [];
                    var label = Label(reader.GetAttribute("value"));
                    var vertex = reader.GetAttribute("vertex") == "1";
                    if (reader.GetAttribute("edge") == "1")
                    {
                        if (vertex || label is null || reader.GetAttribute("source") is not { } from ||
                            reader.GetAttribute("target") is not { } to) return [];
                        edges.Add((id, from, to, label));
                    }
                    else if (vertex)
                    {
                        // Дорожка тоже может быть концом явного ребра. Само вложение в неё не создаёт связи.
                        // Длинная отдельная аннотация не мешает графу. Ссылка на такой узел недопустима.
                        nodes.Add(id, label);
                    }
                    break;
                case ("mxCell", "mxGeometry"):
                case ("mxGeometry", "mxPoint" or "Array" or "mxRectangle"):
                case ("Array", "mxPoint"):
                    break;
                default:
                    return [];
            }
            if (!reader.IsEmptyElement) path.Push(reader.Name);
        }

        var sections = new List<string>();
        foreach (var edge in edges)
        {
            // Проверяем все ссылки, включая рёбра после границы выборки и ссылки вперёд.
            if (!nodes.TryGetValue(edge.From, out var from) || from is null ||
                !nodes.TryGetValue(edge.To, out var to) || to is null) return [];
            if (sections.Count == MaxSections) continue;
            var heading = $"Страница [{page ?? "1"}], ребро [{edge.Id}]";
            if (title.Length > 0) heading += $" · {title}";
            var transition = $"{from} [{edge.From}] → {to} [{edge.To}]";
            if (edge.Label.Length > 0) transition += $" ({edge.Label})";
            sections.Add($"{heading}\n{transition}");
        }
        return sections;
    }

    private static bool IsId(string id) =>
        id.Length is > 0 and <= 120 && id.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ':');

    private static string? Label(string? value) =>
        value is null ? "" : value.Length > 120 || value.IndexOfAny(['<', '>', '\uFFFD']) >= 0
            ? null
            : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
