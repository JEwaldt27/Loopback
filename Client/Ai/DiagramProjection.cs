// The drawing as the AI sees it.
//
// A .lf file is mostly geometry — vertices, tag offsets, colours, positions — none of which
// bears on "is this label spelled right" or "what feeds AMP-1". Sending the file raw would
// also simply not fit: a real four-sheet set is over half a megabyte. This projection keeps
// what carries meaning (devices, ports, connections, annotations, cable types) and throws
// away everything that only affects where things sit, which measures at about 14% of the
// file — roughly 20k tokens for a 200-device drawing, well inside every provider's window.
//
// HANDLES
// Each thing gets a handle the model quotes back in an edit: s0.n4, s0.c9, s0.t1. They are
// POSITIONAL — the index within that sheet's nodes/links/texts array — and not the node's
// Id, deliberately. Ids do not survive a sheet switch: LoadDiagramJson builds a new
// LineFlowNode per entry and the JSON id is used only to wire links, so every park/activate
// round-trip renumbers them. Position does survive, because both the serializer and the
// loader walk the arrays in order. The applier therefore resolves a handle by the same
// OfType<>().ElementAt() walk this builder uses, and the two must stay in step.
//
// VALUES
// Build also returns every addressable value it described, keyed by handle. That is what
// makes an edit checkable: the model is asked to quote the current value in "from", and an
// edit whose "from" disagrees with this map is refused before the user is ever shown a
// checkbox for it. Deriving both from one walk means the check can't drift from the text.
//
// The ACTIVE sheet is read live and the others from their parked JSON, the same split
// ScheduleSource makes and for the same reason: an inactive sheet cannot have changed since
// it was parked, and parking the active one here would be a side effect in a read path.
using System.Text;
using System.Text.Json;
using Blazor.Diagrams;
using Blazor.Diagrams.Core.Models;
using Blazor.Diagrams.Core.Models.Base;
using Client.Diagrams;

namespace Client.Ai;

/// <param name="Text">What gets sent to the provider.</param>
/// <param name="Values">Handle key (see DiagramProjection.Key*) to the value as it stands.</param>
public sealed record Projection(string Text, Dictionary<string, string> Values);

public static class DiagramProjection
{
    // Key builders, shared by the writer and the validator so one spelling can't drift.
    public static string KeySheet(int s) => $"s{s}";
    public static string KeyDeviceLabel(int s, int n) => $"s{s}.n{n}";
    public static string KeyDeviceCategory(int s, int n) => $"s{s}.n{n}#cat";
    public static string KeyPortName(int s, int n, int p) => $"s{s}.n{n}#p{p}name";
    public static string KeyPortType(int s, int n, int p) => $"s{s}.n{n}#p{p}type";
    public static string KeyCableLabel(int s, int c) => $"s{s}.c{c}";
    public static string KeyCableType(int s, int c) => $"s{s}.c{c}#type";
    public static string KeyText(int s, int t) => $"s{s}.t{t}";

    /// <summary>
    /// The same predicate BuildDiagramData uses to decide what lands in "links", so a link's
    /// index here matches its index in the saved file. Links still being dragged have no
    /// port on one end and are excluded by both.
    /// </summary>
    public static bool IsSerializedLink(BaseLinkModel l) =>
        l.Source.Model is PortModel && l.Target?.Model is PortModel;

    public static Projection Build(
        BlazorDiagram diagram,
        IReadOnlyList<Sheet> sheets,
        int activeIndex,
        IReadOnlyList<CableType> cableTypes)
    {
        var sb = new StringBuilder();
        var values = new Dictionary<string, string>();

        if (cableTypes.Count > 0)
        {
            sb.AppendLine("CABLETYPES (name|prefix|part number|jacket colour)");
            foreach (var c in cableTypes)
                sb.AppendLine($"  {c.Name}|{c.Prefix}|{c.PartNumber}|{c.CableColor}");
        }

        for (int i = 0; i < sheets.Count; i++)
        {
            sb.AppendLine();
            sb.AppendLine($"SHEET s{i} \"{sheets[i].Name}\"{(i == activeIndex ? "   <- active" : "")}");
            values[KeySheet(i)] = sheets[i].Name;

            if (i == activeIndex) AppendLive(sb, values, diagram, i);
            else AppendParked(sb, values, sheets[i].Json, i);
        }

        return new Projection(sb.ToString(), values);
    }

    // ------------------------------------------------------------------ active sheet

    private static void AppendLive(
        StringBuilder sb, Dictionary<string, string> values, BlazorDiagram diagram, int s)
    {
        var nodes = diagram.Nodes.OfType<LineFlowNode>().ToList();

        for (int k = 0; k < nodes.Count; k++)
        {
            var n = nodes[k];
            AppendDevice(sb, values, s, k, n.Label, n.Device.Manufacturer, n.Device.Model, n.Device.Category);
            for (int p = 0; p < n.Device.Ports.Count; p++)
                AppendPort(sb, values, s, k, p,
                    n.Device.Ports[p].Name, n.Device.Ports[p].Type, n.Device.Ports[p].Direction);
        }

        // Index per node id, so a link can name its ends by handle rather than by id.
        var nodeIndex = nodes.Select((n, k) => (n, k)).ToDictionary(x => x.n.Id, x => x.k);

        var links = diagram.Links.Where(IsSerializedLink).ToList();
        for (int k = 0; k < links.Count; k++)
        {
            var l = links[k];
            if (l.Source.Model is not LineFlowPort sp || l.Target?.Model is not LineFlowPort tp) continue;
            if (sp.Parent is not LineFlowNode src || tp.Parent is not LineFlowNode tgt) continue;
            if (!nodeIndex.TryGetValue(src.Id, out var si) || !nodeIndex.TryGetValue(tgt.Id, out var ti)) continue;

            var elbow = l as ElbowLinkModel;
            AppendCable(sb, values, s, k,
                elbow?.LabelText ?? "", elbow?.CableTypeName ?? "",
                si, src.Ports.ToList().IndexOf(sp),
                ti, tgt.Ports.ToList().IndexOf(tp),
                elbow?.IsBroken ?? false);
        }

        var texts = diagram.Nodes.OfType<TextNode>().ToList();
        for (int k = 0; k < texts.Count; k++)
            AppendText(sb, values, s, k, texts[k].Text);
    }

    // ------------------------------------------------------------------ parked sheets

    private static void AppendParked(
        StringBuilder sb, Dictionary<string, string> values, string? json, int s)
    {
        if (string.IsNullOrWhiteSpace(json)) return;

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return; }   // a sheet we can't read is simply not described

        using (doc)
        {
            var root = doc.RootElement;

            // id -> (index, ports), so links can be written with handles and port names.
            var byId = new Dictionary<string, (int Index, List<PortDefinition> Ports)>();

            if (root.TryGetProperty("nodes", out var nodesEl) && nodesEl.ValueKind == JsonValueKind.Array)
            {
                int k = 0;
                foreach (var n in nodesEl.EnumerateArray())
                {
                    var ports = n.TryGetProperty("ports", out var pEl)
                        ? pEl.Deserialize<List<PortDefinition>>() ?? new()
                        : new();

                    AppendDevice(sb, values, s, k, Str(n, "label"),
                        Str(n, "manufacturer"), Str(n, "model"), Str(n, "category"));
                    for (int p = 0; p < ports.Count; p++)
                        AppendPort(sb, values, s, k, p, ports[p].Name, ports[p].Type, ports[p].Direction);

                    if (n.TryGetProperty("id", out var idEl) && idEl.GetString() is { } id)
                        byId[id] = (k, ports);
                    k++;
                }
            }

            if (root.TryGetProperty("links", out var linksEl) && linksEl.ValueKind == JsonValueKind.Array)
            {
                int k = 0;
                foreach (var l in linksEl.EnumerateArray())
                {
                    // k counts every entry, matched or not, so an unreadable link doesn't
                    // shift the handles of the ones after it.
                    int here = k++;
                    if (!byId.TryGetValue(Str(l, "sourceNodeId"), out var src)) continue;
                    if (!byId.TryGetValue(Str(l, "targetNodeId"), out var tgt)) continue;
                    if (!l.TryGetProperty("sourcePortIndex", out var spEl)) continue;
                    if (!l.TryGetProperty("targetPortIndex", out var tpEl)) continue;

                    AppendCable(sb, values, s, here,
                        Str(l, "label"), Str(l, "cableType"),
                        src.Index, spEl.GetInt32(), tgt.Index, tpEl.GetInt32(),
                        l.TryGetProperty("broken", out var bEl) && bEl.ValueKind == JsonValueKind.True);
                }
            }

            if (root.TryGetProperty("texts", out var textsEl) && textsEl.ValueKind == JsonValueKind.Array)
            {
                int k = 0;
                foreach (var t in textsEl.EnumerateArray())
                    AppendText(sb, values, s, k++, Str(t, "text"));
            }
        }
    }

    private static string Str(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // ------------------------------------------------------------------ line writers
    // One place per line shape, so the live and parked paths cannot drift apart in either
    // the text they produce or the values they record.

    private static void AppendDevice(StringBuilder sb, Dictionary<string, string> values,
        int s, int k, string label, string mfr, string model, string category)
    {
        sb.AppendLine($"D s{s}.n{k} \"{label}\" {mfr}|{model} [{category}]");
        values[KeyDeviceLabel(s, k)] = label;
        values[KeyDeviceCategory(s, k)] = category;
    }

    private static void AppendPort(StringBuilder sb, Dictionary<string, string> values,
        int s, int k, int p, string name, string type, string direction)
    {
        sb.AppendLine($"  p{p} \"{name}\" {type}/{direction}");
        values[KeyPortName(s, k, p)] = name;
        values[KeyPortType(s, k, p)] = type;
    }

    private static void AppendCable(StringBuilder sb, Dictionary<string, string> values,
        int s, int k, string label, string cableType,
        int srcNode, int srcPort, int tgtNode, int tgtPort, bool broken)
    {
        sb.AppendLine($"C s{s}.c{k} \"{label}\" {cableType} " +
                      $"n{srcNode}.p{srcPort}->n{tgtNode}.p{tgtPort}{(broken ? " BROKEN" : "")}");
        values[KeyCableLabel(s, k)] = label;
        values[KeyCableType(s, k)] = cableType;
    }

    private static void AppendText(StringBuilder sb, Dictionary<string, string> values,
        int s, int k, string text)
    {
        sb.AppendLine($"T s{s}.t{k} \"{text}\"");
        values[KeyText(s, k)] = text;
    }

    // ------------------------------------------------------------------ handle parsing

    /// <summary>
    /// Pulls the numeric part out of a handle like "s0", "n12", "c7", "t1". Returns false for
    /// anything else, which is how a hallucinated handle gets rejected instead of resolving
    /// to item zero. Tolerates a fully-qualified handle ("s0.n4") for either part, because
    /// the models mix the two forms however firmly the prompt asks for one.
    /// </summary>
    public static bool TryIndex(string? handle, char prefix, out int index)
    {
        index = -1;
        if (string.IsNullOrEmpty(handle)) return false;

        var h = handle.Trim();
        var dot = h.LastIndexOf('.');
        if (dot >= 0) h = prefix == 's' ? h[..dot] : h[(dot + 1)..];

        if (h.Length < 2 || char.ToLowerInvariant(h[0]) != prefix) return false;
        return int.TryParse(h[1..], out index) && index >= 0;
    }
}
