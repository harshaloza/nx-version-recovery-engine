using System.Text.Json.Nodes;

namespace NxRecovery.Core;

public sealed record AttrRecord(string Title, string Category, string Type, string Value, string Unit, bool Array, int Index, bool System, bool Inherited)
{
    public string Key => $"{Title}[{Index}]";
    public string Signature => $"{Type}|{Value}|{Unit}";
}

public sealed record BodyRecord
{
    public int Index { get; init; }
    public string JournalId { get; init; } = "";
    /// <summary>Live = real geometry NX could measure (bodies consumed by later features are not live).</summary>
    public bool Live { get; init; }
    public bool Solid { get; init; }
    public bool Sheet { get; init; }
    public bool Convergent { get; init; }
    public double? VolumeMm3 { get; init; }
    public double? AreaMm2 { get; init; }
    public double[]? BboxMm { get; init; }
    public string Name { get; init; } = "";
    public int Layer { get; init; }
    public int Color { get; init; }
    public bool Blanked { get; init; }
    public IReadOnlyList<AttrRecord> Attributes { get; init; } = Array.Empty<AttrRecord>();
    public string? Error { get; init; }
}

public sealed record CurveRecord
{
    public int Index { get; init; }
    public string JournalId { get; init; } = "";
    public string Class { get; init; } = "";
    public string Name { get; init; } = "";
    public int Layer { get; init; }
    public int Color { get; init; }
    public bool Blanked { get; init; }
    public double? LengthMm { get; init; }
    public double[]? BboxMm { get; init; }
    public IReadOnlyList<AttrRecord> Attributes { get; init; } = Array.Empty<AttrRecord>();
}

public sealed record LayerCategoryRecord(string Name, IReadOnlyList<int> Layers);

public sealed record LayerSnapshot(int WorkLayer, IReadOnlyList<string> States, IReadOnlyList<LayerCategoryRecord> Categories);

/// <summary>One part as seen by a journal: NX 12 inspection (source) or NX 10 verification (recovered).</summary>
public sealed record PartSnapshot
{
    public string Kind { get; init; } = "";          // "inspection" | "verify" | "probe"
    public string Status { get; init; } = "";
    public string? Error { get; init; }
    public string Units { get; init; } = "";
    public IReadOnlyList<BodyRecord> Bodies { get; init; } = Array.Empty<BodyRecord>();
    public IReadOnlyList<CurveRecord> Curves { get; init; } = Array.Empty<CurveRecord>();
    public IReadOnlyList<AttrRecord> PartAttributes { get; init; } = Array.Empty<AttrRecord>();
    public LayerSnapshot? Layers { get; init; }
    public JsonNode? Raw { get; init; }

    public IEnumerable<BodyRecord> LiveBodies => Bodies.Where(b => b.Live);

    public static PartSnapshot Load(string jsonPath) => Parse(JsonNode.Parse(File.ReadAllText(jsonPath)) ?? throw new InvalidDataException("empty json: " + jsonPath));

    public static PartSnapshot Parse(JsonNode root)
    {
        // Nx12Inspect: bodies.items ; Nx10Verify: metrics.bodies ; Nx12ProbeExport: source.bodies
        string kind; JsonArray? bodies;
        if (root["bodies"] is JsonObject bo && bo["items"] is JsonArray bi) { kind = "inspection"; bodies = bi; }
        else if (root["metrics"]?["bodies"] is JsonArray vb) { kind = "verify"; bodies = vb; }
        else if (root["source"]?["bodies"] is JsonArray pb) { kind = "probe"; bodies = pb; }
        else { kind = "unknown"; bodies = null; }

        var list = new List<BodyRecord>();
        if (bodies is not null)
            foreach (var b in bodies.OfType<JsonObject>())
            {
                double? vol = Num(b["volume_mm3"]), area = Num(b["area_mm2"]);
                // live: explicit "live" (inspection v1.1) > "measured" (verify) > has a volume
                bool live = Bool(b["live"]) ?? Bool(b["measured"]) ?? (vol is not null);
                list.Add(new BodyRecord
                {
                    Index = Int(b["index"]) ?? list.Count, JournalId = Str(b["journalId"]), Live = live,
                    Solid = Bool(b["solid"]) ?? false, Sheet = Bool(b["sheet"]) ?? false, Convergent = Bool(b["convergent"]) ?? false,
                    VolumeMm3 = vol, AreaMm2 = area, BboxMm = Arr(b["bbox_mm"]),
                    Name = Str(b["name"]), Layer = Int(b["layer"]) ?? 0, Color = Int(b["color"]) ?? 0, Blanked = Bool(b["blanked"]) ?? false,
                    Attributes = Attrs(b["attributes"]), Error = b["error"] is JsonValue ? Str(b["error"]) : Str(b["massPropsError"]) is { Length: > 0 } m ? m : null
                });
            }

        var curves = new List<CurveRecord>();
        if (root["curves"]?["items"] is JsonArray ca)
            foreach (var c in ca.OfType<JsonObject>())
                curves.Add(new CurveRecord
                {
                    Index = Int(c["index"]) ?? curves.Count, JournalId = Str(c["journalId"]), Class = Str(c["class"]), Name = Str(c["name"]),
                    Layer = Int(c["layer"]) ?? 0, Color = Int(c["color"]) ?? 0, Blanked = Bool(c["blanked"]) ?? false,
                    LengthMm = Num(c["length_mm"]), BboxMm = Arr(c["bbox_mm"]), Attributes = Attrs(c["attributes"])
                });

        LayerSnapshot? layers = null;
        if (root["layers"] is JsonObject lo && lo["states"] is JsonArray st)
        {
            var cats = new List<LayerCategoryRecord>();
            if (lo["categories"] is JsonArray cl)
                foreach (var c in cl.OfType<JsonObject>())
                    cats.Add(new LayerCategoryRecord(Str(c["name"]), (c["layers"] as JsonArray)?.Select(x => (int)x!.GetValue<double>()).ToList() ?? new List<int>()));
            layers = new LayerSnapshot(Int(lo["workLayer"]) ?? 0, st.Select(x => x?.GetValue<string>() ?? "").ToList(), cats);
        }

        return new PartSnapshot
        {
            Kind = kind, Status = Str(root["status"]), Error = root["error"] is JsonValue ? Str(root["error"]) : null,
            Units = Str(root["units"]), Bodies = list, Curves = curves, PartAttributes = Attrs(root["partAttributes"]), Layers = layers, Raw = root
        };
    }

    static IReadOnlyList<AttrRecord> Attrs(JsonNode? n)
    {
        if (n is not JsonArray a) return Array.Empty<AttrRecord>();
        return a.OfType<JsonObject>().Select(x => new AttrRecord(Str(x["title"]), Str(x["category"]), Str(x["type"]), Str(x["value"]), Str(x["unit"]),
            Bool(x["array"]) ?? false, Int(x["index"]) ?? 0, Bool(x["system"]) ?? false, Bool(x["inherited"]) ?? false)).ToList();
    }

    internal static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    internal static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
    internal static int? Int(JsonNode? n) => Num(n) is { } d ? (int)d : null;
    internal static bool? Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
    internal static double[]? Arr(JsonNode? n) => n is JsonArray a && a.Count == 6 && a.All(x => x is JsonValue) ? a.Select(x => x!.GetValue<double>()).ToArray() : null;
}
