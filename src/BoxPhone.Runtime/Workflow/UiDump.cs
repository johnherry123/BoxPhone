// ===========================================================================
// BoxPhone.Runtime.Workflow — UiDump (uiautomator XML → nodes)
// ===========================================================================
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BoxPhone.Runtime.Workflow;

public sealed record UiNode(
    string Text, string ContentDesc, string ResourceId, string ClassName, bool Clickable,
    int Left, int Top, int Right, int Bottom)
{
    public int  Width   => Right - Left;
    public int  Height  => Bottom - Top;
    public int  Area    => Math.Max(0, Width) * Math.Max(0, Height);
    public bool HasArea => Width > 0 && Height > 0;
}

public static partial class UiDump
{
    [GeneratedRegex(@"\[(-?\d+),(-?\d+)\]\[(-?\d+),(-?\d+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex BoundsRegex();

    /// <summary>Parses `uiautomator dump` output (tolerates leading "UI hierchary dumped to" noise).</summary>
    public static IReadOnlyList<UiNode> Parse(string? xml)
    {
        var nodes = new List<UiNode>();
        if (string.IsNullOrWhiteSpace(xml)) return nodes;

        int start = xml.IndexOf("<hierarchy", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return nodes;
        int end = xml.LastIndexOf("</hierarchy>", StringComparison.OrdinalIgnoreCase);
        string body = end > start ? xml[start..(end + "</hierarchy>".Length)] : xml[start..];

        XDocument doc;
        try { doc = XDocument.Parse(body); }
        catch { return nodes; }

        foreach (var el in doc.Descendants("node"))
        {
            var m = BoundsRegex().Match((string?)el.Attribute("bounds") ?? string.Empty);
            if (!m.Success) continue;

            nodes.Add(new UiNode(
                Text:        ((string?)el.Attribute("text")         ?? string.Empty).Trim(),
                ContentDesc: ((string?)el.Attribute("content-desc") ?? string.Empty).Trim(),
                ResourceId:  ((string?)el.Attribute("resource-id")  ?? string.Empty).Trim(),
                ClassName:   ((string?)el.Attribute("class")        ?? string.Empty).Trim(),
                Clickable:   string.Equals((string?)el.Attribute("clickable"), "true", StringComparison.OrdinalIgnoreCase),
                Left:   int.Parse(m.Groups[1].Value), Top:    int.Parse(m.Groups[2].Value),
                Right:  int.Parse(m.Groups[3].Value), Bottom: int.Parse(m.Groups[4].Value)));
        }
        return nodes;
    }

    /// <summary>
    /// Finds the best node for <paramref name="query"/>. "id:foo" matches a resource-id suffix; otherwise
    /// text / content-desc are compared (case-insensitive; substring when <paramref name="contains"/>).
    /// Preference: exact match, then clickable, then the smallest visible area.
    /// </summary>
    public static UiNode? Find(IReadOnlyList<UiNode> nodes, string query, bool contains, int deviceWidth, int deviceHeight)
    {
        if (nodes.Count == 0 || string.IsNullOrWhiteSpace(query)) return null;
        query = query.Trim();

        bool byId = query.StartsWith("id:", StringComparison.OrdinalIgnoreCase);
        string q  = byId ? query[3..].Trim() : query;

        bool OnScreen(UiNode n) =>
            n.HasArea &&
            n.CenterX() >= 0 && n.CenterX() < Math.Max(1, deviceWidth) &&
            n.CenterY() >= 0 && n.CenterY() < Math.Max(1, deviceHeight);

        (bool match, bool exact) Match(UiNode n)
        {
            if (byId) return (n.ResourceId.EndsWith(q, StringComparison.OrdinalIgnoreCase), true);

            bool exactHit = string.Equals(n.Text, q, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(n.ContentDesc, q, StringComparison.OrdinalIgnoreCase);
            if (exactHit) return (true, true);
            if (!contains) return (false, false);

            bool sub = n.Text.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                       n.ContentDesc.Contains(q, StringComparison.OrdinalIgnoreCase);
            return (sub, false);
        }

        return nodes
            .Where(OnScreen)
            .Select(n => (Node: n, M: Match(n)))
            .Where(x => x.M.match)
            .OrderByDescending(x => x.M.exact)
            .ThenByDescending(x => x.Node.Clickable)
            .ThenBy(x => x.Node.Area)
            .Select(x => x.Node)
            .FirstOrDefault();
    }

    /// <summary>True when any node's text / content-desc contains <paramref name="text"/> (case-insensitive).</summary>
    public static bool ContainsText(IReadOnlyList<UiNode> nodes, string text)
        => nodes.Any(n => n.Text.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                          n.ContentDesc.Contains(text, StringComparison.OrdinalIgnoreCase));

    public static int CenterX(this UiNode n) => (n.Left + n.Right) / 2;
    public static int CenterY(this UiNode n) => (n.Top + n.Bottom) / 2;
}
