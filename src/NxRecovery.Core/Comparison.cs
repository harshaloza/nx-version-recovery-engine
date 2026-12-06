using NxRecovery.Contracts;

namespace NxRecovery.Core;

public sealed record BodyPair(BodyRecord Source, BodyRecord? Recovered, double? RelVolume, double? RelArea, double? BboxMaxMm, bool Pass, string? Reason);

public sealed record GeometryComparison(GeometrySummary Summary, IReadOnlyList<BodyPair> Pairs, IReadOnlyList<BodyRecord> UnmatchedRecovered);

/// <summary>
/// Geometric acceptance: live bodies only, matched by geometry (never by index: Parasolid
/// import does not preserve body order), then volume / area / bounding box within tolerance.
/// </summary>
public static class GeometryComparer
{
    public static GeometryComparison Compare(PartSnapshot source, PartSnapshot recovered, Tolerances tol, string against)
    {
        var src = source.LiveBodies.ToList();
        var rec = recovered.LiveBodies.ToList();

        // Globally greedy matching on bbox-centre distance (+ relative volume difference as tie-breaker):
        // all candidate pairs sorted by cost, each body used once.
        var candidates = new List<(int s, int r, double cost)>();
        for (int i = 0; i < src.Count; i++)
            for (int j = 0; j < rec.Count; j++)
                candidates.Add((i, j, Cost(src[i], rec[j])));
        var sUsed = new bool[src.Count]; var rUsed = new bool[rec.Count];
        var match = new int?[src.Count];
        foreach (var c in candidates.OrderBy(c => c.cost))
        {
            if (sUsed[c.s] || rUsed[c.r]) continue;
            sUsed[c.s] = rUsed[c.r] = true; match[c.s] = c.r;
        }

        var pairs = new List<BodyPair>();
        for (int i = 0; i < src.Count; i++)
        {
            var s = src[i];
            if (match[i] is not int j) { pairs.Add(new BodyPair(s, null, null, null, null, false, "no recovered body")); continue; }
            var r = rec[j];
            double? rv = Rel(s.VolumeMm3, r.VolumeMm3), ra = Rel(s.AreaMm2, r.AreaMm2);
            double? bb = (s.BboxMm is { } a && r.BboxMm is { } b) ? Enumerable.Range(0, 6).Max(k => Math.Abs(a[k] - b[k])) : null;
            var why = new List<string>();
            if (s.VolumeMm3 is not null && rv is null) why.Add("recovered volume missing");
            if (rv > tol.RelVolume) why.Add($"volume rel diff {rv:G3}");
            if (ra > tol.RelArea) why.Add($"area rel diff {ra:G3}");
            if (bb is null) why.Add("bbox missing");
            else if (bb > tol.BboxMm) why.Add($"bbox diff {bb:G3} mm");
            if (s.Solid != r.Solid || s.Sheet != r.Sheet) why.Add("body type differs");
            pairs.Add(new BodyPair(s, r, rv, ra, bb, why.Count == 0, why.Count == 0 ? null : string.Join("; ", why)));
        }
        var unmatched = rec.Where((_, j) => !rUsed[j]).ToList();
        return new GeometryComparison(Summarize(pairs, unmatched, against, source.Bodies.Count - src.Count, new List<string>()), pairs, unmatched);
    }

    static GeometrySummary Summarize(IReadOnlyList<BodyPair> pairs, IReadOnlyList<BodyRecord> unmatched, string against, int excluded, List<string> passedOnControl)
    {
        var src = pairs.Select(p => p.Source).ToList();
        var rec = pairs.Where(p => p.Recovered is not null).Select(p => p.Recovered!).Concat(unmatched).ToList();
        var failures = new List<string>();
        if (src.Count != rec.Count) failures.Add($"body count {src.Count} -> {rec.Count}");
        failures.AddRange(pairs.Where(p => !p.Pass).Select(p => $"{p.Source.JournalId} #{p.Source.Index}: {p.Reason}"));
        if (unmatched.Count > 0) failures.Add($"{unmatched.Count} recovered bodies have no source body");
        return new GeometrySummary
        {
            Against = against, Pass = failures.Count == 0 && src.Count > 0,
            SourceBodies = src.Count, RecoveredBodies = rec.Count, ExcludedNonLiveSource = excluded,
            SourceVolumeMm3 = src.Sum(b => b.VolumeMm3 ?? 0), RecoveredVolumeMm3 = rec.Sum(b => b.VolumeMm3 ?? 0),
            SourceAreaMm2 = src.Sum(b => b.AreaMm2 ?? 0), RecoveredAreaMm2 = rec.Sum(b => b.AreaMm2 ?? 0),
            MaxRelVolumeDiff = pairs.Max(p => p.RelVolume), MaxRelAreaDiff = pairs.Max(p => p.RelArea), MaxBboxDiffMm = pairs.Max(p => p.BboxMaxMm),
            Failures = src.Count == 0 ? new List<string> { "source has no live bodies" } : failures,
            PassedOnControl = passedOnControl
        };
    }

    /// <summary>
    /// True when a pair fails on volume and/or area and on nothing else: the body was matched, both are measured, the
    /// bounding box is within tolerance and the body type is the same. Only such a pair can pass on a control measurement.
    /// </summary>
    public static bool FailsOnMeasureOnly(BodyPair p, Tolerances tol) =>
        !p.Pass && p.Recovered is { } r && (p.Source.VolumeMm3 is null || p.RelVolume is not null) && p.RelArea is not null
        && p.BboxMaxMm is { } bb && bb <= tol.BboxMm && p.Source.Solid == r.Solid && p.Source.Sheet == r.Sheet
        && (p.RelVolume > tol.RelVolume || p.RelArea > tol.RelArea);

    /// <summary>
    /// A comparison whose failing pairs can all be decided by control measurements: every failure is a pair that fails on
    /// volume/area alone (no missing, extra or otherwise different bodies).
    /// </summary>
    public static bool OnlyMeasureFailures(GeometryComparison g, Tolerances tol) =>
        !g.Summary.Pass && g.UnmatchedRecovered.Count == 0 && g.Pairs.Count > 0 && g.Pairs.All(p => p.Pass || FailsOnMeasureOnly(p, tol));

    /// <summary>
    /// The comparison again, with each pair that fails on volume/area alone marked as passing when <paramref name="control"/>
    /// gives a passing control measurement for its recovered body. Nothing else changes: other failures stay failures, and
    /// the Max* differences stay the direct ones. Each pair passed this way is listed in <see cref="GeometrySummary.PassedOnControl"/>.
    /// </summary>
    public static GeometryComparison ApplyControl(GeometryComparison g, Func<BodyRecord, ControlMeasurement?> control, Tolerances tol)
    {
        var notes = new List<string>();
        var pairs = g.Pairs.Select(p =>
        {
            if (!FailsOnMeasureOnly(p, tol) || control(p.Recovered!) is not { Pass: true } cm) return p;
            string note = $"{(p.Source.JournalId + " #" + p.Source.Index).Trim()}: {p.Reason} directly; passed on the control measurement ({cm.Note})";
            notes.Add(note);
            return p with { Pass = true, Reason = "passed on the control measurement: " + p.Reason + " directly; " + cm.Note };
        }).ToList();
        if (notes.Count == 0) return g;
        return new GeometryComparison(Summarize(pairs, g.UnmatchedRecovered, g.Summary.Against, g.Summary.ExcludedNonLiveSource, notes), pairs, g.UnmatchedRecovered);
    }

    static double Cost(BodyRecord a, BodyRecord b)
    {
        if (a.BboxMm is not { } x || b.BboxMm is not { } y) return double.MaxValue / 4;
        double d = 0;
        for (int k = 0; k < 3; k++) { double c = (x[k] + x[k + 3]) / 2 - (y[k] + y[k + 3]) / 2; d += c * c; }
        double size = 0;
        for (int k = 0; k < 6; k++) size += Math.Abs(x[k] - y[k]);
        return Math.Sqrt(d) + size + (Rel(a.VolumeMm3, b.VolumeMm3) ?? 0);
    }

    internal static double? Rel(double? a, double? b)
    {
        if (a is null || b is null) return null;
        if (Math.Abs(a.Value) < 1e-12) return Math.Abs(b.Value);
        return Math.Abs(b.Value - a.Value) / Math.Abs(a.Value);
    }
}

public sealed record PropertyRow(string Kind, string Source, bool Pass, IReadOnlyList<string> Issues);

public sealed record PropertyComparison(PropertySummary Summary, IReadOnlyList<PropertyRow> Rows);

/// <summary>
/// Non-geometric data: per body (paired by the geometric comparison) name/layer/colour/blank/
/// attributes; free curves (paired by length + position); part attributes; work layer; the 256
/// layer states; layer categories.
/// </summary>
public static class PropertyComparer
{
    /// <summary>NX 10 stores these reserved attribute titles under its own (system) name. Accepted only with identical type/value/unit, and always listed.</summary>
    public static readonly IReadOnlyDictionary<string, string> KnownNx10Aliases = new Dictionary<string, string> { ["MATERIAL"] = "NX_Material" };

    public static PropertyComparison Compare(PartSnapshot source, PartSnapshot recovered, GeometryComparison geometry, Tolerances tol)
    {
        var rows = new List<PropertyRow>();
        var renamed = new List<string>();
        var issuesAll = new List<string>();

        foreach (var p in geometry.Pairs.Where(p => p.Recovered is not null))
        {
            var s = p.Source; var r = p.Recovered!;
            var iss = new List<string>();
            if (s.Name != r.Name) iss.Add($"name '{s.Name}' -> '{r.Name}'");
            if (s.Layer != r.Layer) iss.Add($"layer {s.Layer} -> {r.Layer}");
            if (s.Color != r.Color) iss.Add($"color {s.Color} -> {r.Color}");
            if (s.Blanked != r.Blanked) iss.Add($"blanked {s.Blanked} -> {r.Blanked}");
            iss.AddRange(DiffAttrs(s.Attributes, r.Attributes, renamed));
            rows.Add(new PropertyRow("body", $"{s.JournalId} #{s.Index}", iss.Count == 0, iss));
        }

        // curves
        var sc = source.Curves; var rc = recovered.Curves.ToList(); var used = new HashSet<int>();
        int curvesPass = 0;
        foreach (var c in sc)
        {
            CurveRecord? best = null; double bd = double.MaxValue;
            foreach (var r in rc)
            {
                if (used.Contains(r.Index) || c.BboxMm is null || r.BboxMm is null) continue;
                double d = Dist(Centre(c.BboxMm), Centre(r.BboxMm)) + Math.Abs((c.LengthMm ?? 0) - (r.LengthMm ?? 0));
                if (d < bd) { bd = d; best = r; }
            }
            var iss = new List<string>();
            if (best is null) iss.Add("no recovered curve");
            else
            {
                used.Add(best.Index);
                double lr = GeometryComparer.Rel(c.LengthMm, best.LengthMm) ?? double.NaN;
                if (!(lr <= tol.CurveLengthRel)) iss.Add($"length rel diff {lr:G3}");
                double pd = Enumerable.Range(0, 6).Max(k => Math.Abs(c.BboxMm![k] - best.BboxMm![k]));
                if (pd > tol.CurvePositionMm) iss.Add($"bbox diff {pd:G3} mm");
                if (c.Name != best.Name) iss.Add($"name '{c.Name}' -> '{best.Name}'");
                if (c.Layer != best.Layer) iss.Add($"layer {c.Layer} -> {best.Layer}");
                if (c.Color != best.Color) iss.Add($"color {c.Color} -> {best.Color}");
                if (c.Blanked != best.Blanked) iss.Add($"blanked {c.Blanked} -> {best.Blanked}");
                if (c.Class != best.Class) iss.Add($"class {c.Class} -> {best.Class}");
                iss.AddRange(DiffAttrs(c.Attributes, best.Attributes, renamed));
            }
            if (iss.Count == 0) curvesPass++;
            rows.Add(new PropertyRow("curve", c.JournalId, iss.Count == 0, iss));
        }
        int extraCurves = rc.Count(r => !used.Contains(r.Index));

        var partIssues = DiffAttrs(source.PartAttributes, recovered.PartAttributes, renamed);
        rows.Add(new PropertyRow("part attributes", "part", partIssues.Count == 0, partIssues));

        var layerIssues = new List<string>();
        bool workMatch = true;
        int stateMismatch = 0, catIssues = 0;
        if (source.Layers is { } sl && recovered.Layers is { } rl)
        {
            workMatch = sl.WorkLayer == rl.WorkLayer;
            if (!workMatch) layerIssues.Add($"work layer {sl.WorkLayer} -> {rl.WorkLayer}");
            for (int i = 0; i < Math.Min(sl.States.Count, rl.States.Count); i++)
                if (sl.States[i] != rl.States[i]) { stateMismatch++; layerIssues.Add($"layer {i + 1}: {sl.States[i]} -> {rl.States[i]}"); }
            foreach (var c in sl.Categories)
            {
                var r = rl.Categories.FirstOrDefault(x => x.Name == c.Name);
                if (r is null) { catIssues++; layerIssues.Add($"missing category '{c.Name}'"); }
                else if (!c.Layers.SequenceEqual(r.Layers)) { catIssues++; layerIssues.Add($"category '{c.Name}' layers differ"); }
            }
        }
        else { layerIssues.Add("layer data missing on one side"); workMatch = false; }
        rows.Add(new PropertyRow("layers", "part", layerIssues.Count == 0, layerIssues));

        foreach (var r in rows.Where(r => !r.Pass)) issuesAll.AddRange(r.Issues.Select(i => $"{r.Kind} {r.Source}: {i}"));
        var bodyRows = rows.Where(r => r.Kind == "body").ToList();
        var summary = new PropertySummary
        {
            Pass = rows.All(r => r.Pass) && extraCurves == 0,
            BodiesCompared = bodyRows.Count, BodiesPass = bodyRows.Count(r => r.Pass),
            CurvesSource = sc.Count, CurvesPass = curvesPass, CurvesExtra = extraCurves,
            PartAttributeIssues = partIssues.Count, LayerStateMismatches = stateMismatch, WorkLayerMatch = workMatch,
            CategoryIssues = catIssues, RenamedAttributes = renamed, Issues = issuesAll
        };
        if (extraCurves > 0) summary.Issues.Add($"{extraCurves} recovered curves have no source curve");
        return new PropertyComparison(summary, rows);
    }

    /// <summary>Compares copyable attributes (not system-owned, not inherited) by title[index] -> type|value|unit.</summary>
    internal static List<string> DiffAttrs(IReadOnlyList<AttrRecord> s, IReadOnlyList<AttrRecord> r, List<string> renamed)
    {
        var hs = s.Where(a => !a.System && !a.Inherited).GroupBy(a => a.Key).ToDictionary(g => g.Key, g => g.First().Signature);
        var hr = r.Where(a => !a.System && !a.Inherited).GroupBy(a => a.Key).ToDictionary(g => g.Key, g => g.First().Signature);
        var hrAll = r.GroupBy(a => a.Key).ToDictionary(g => g.Key, g => g.First().Signature);
        var d = new List<string>(); var consumed = new HashSet<string>();
        foreach (var a in s.Where(a => !a.System && !a.Inherited))
        {
            if (hr.TryGetValue(a.Key, out var rv)) { if (!string.Equals(rv, hs[a.Key], StringComparison.Ordinal)) d.Add($"attribute {a.Key} changed '{hs[a.Key]}' -> '{rv}'"); continue; }
            if (KnownNx10Aliases.TryGetValue(a.Title.ToUpperInvariant(), out var alias))
            {
                string ak = $"{alias}[{a.Index}]";
                if (hrAll.TryGetValue(ak, out var av) && string.Equals(av, a.Signature, StringComparison.Ordinal))
                { consumed.Add(ak); renamed.Add($"{a.Key} -> {ak} (NX 10 reserved title; value identical)"); continue; }
            }
            d.Add($"attribute {a.Key} missing");
        }
        foreach (var k in hr.Keys) if (!hs.ContainsKey(k) && !consumed.Contains(k)) d.Add($"attribute {k} extra");
        return d;
    }

    static double[] Centre(double[] b) => new[] { (b[0] + b[3]) / 2, (b[1] + b[4]) / 2, (b[2] + b[5]) / 2 };
    static double Dist(double[] a, double[] b) => Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]) + (a[2] - b[2]) * (a[2] - b[2]));
}
