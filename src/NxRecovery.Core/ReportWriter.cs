using System.Globalization;
using System.Net;
using System.Text;
using NxRecovery.Contracts;

namespace NxRecovery.Core;

/// <summary>Everything the report needs, gathered by the pipeline.</summary>
public sealed record ReportInput
{
    public required JobSpec Spec { get; init; }
    public required JobResult Result { get; init; }
    public FileFingerprint? Source { get; init; }
    public FileFingerprint? Reference { get; init; }
    public IReadOnlyDictionary<NxVersion, NxInstallation> Installations { get; init; } = new Dictionary<NxVersion, NxInstallation>();
    public IReadOnlyList<GeometryComparison> GeometryComparisons { get; init; } = Array.Empty<GeometryComparison>();
    public PropertyComparison? Properties { get; init; }
    public IReadOnlyList<(string Program, string Utc, string Note)> SaveHistory { get; init; } = Array.Empty<(string, string, string)>();
    public IReadOnlyList<(string Item, string Value)> SourceContent { get; init; } = Array.Empty<(string, string)>();
}

/// <summary>
/// Writes the recovery report as Markdown and as a self-contained HTML page. The report states the
/// recovery scope (geometry) at the top and never describes the output as parametric.
/// </summary>
public static class ReportWriter
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static (string md, string html) Write(ReportInput input, string directory)
    {
        Directory.CreateDirectory(directory);
        string mdPath = Path.Combine(directory, "recovery_report.md");
        string htmlPath = Path.Combine(directory, "recovery_report.html");
        var blocks = Build(input);
        File.WriteAllText(mdPath, ToMarkdown(blocks), Encoding.UTF8);
        File.WriteAllText(htmlPath, ToHtml(blocks, input), Encoding.UTF8);
        return (mdPath, htmlPath);
    }

    // ---- a tiny document model so Markdown and HTML come from the same content ----
    internal abstract record Block;
    internal sealed record Heading(int Level, string Text) : Block;
    internal sealed record Para(string Text, string? Css = null) : Block;
    internal sealed record Table(string[] Header, List<string[]> Rows, int[]? StatusColumns = null) : Block;
    internal sealed record Bullets(List<string> Items) : Block;

    /// <summary>Writes blocks as &lt;baseName&gt;.md and &lt;baseName&gt;.html (used by the batch report).</summary>
    internal static (string md, string html) Render(List<Block> blocks, string directory, string baseName, string title)
    {
        Directory.CreateDirectory(directory);
        string md = Path.Combine(directory, baseName + ".md"), html = Path.Combine(directory, baseName + ".html");
        File.WriteAllText(md + ".tmp", ToMarkdown(blocks), Encoding.UTF8);
        File.Move(md + ".tmp", md, true);
        File.WriteAllText(html + ".tmp", ToHtml(blocks, title), Encoding.UTF8);
        File.Move(html + ".tmp", html, true);
        return (md, html);
    }

    static List<Block> Build(ReportInput i)
    {
        var r = i.Result; var s = i.Spec;
        var b = new List<Block>();
        b.Add(new Heading(1, "NX version recovery report"));
        b.Add(new Para($"Job `{r.JobId}`, started {r.StartedUtc:yyyy-MM-dd HH:mm:ss} UTC" +
                       (r.EndedUtc is { } e ? $", finished {e:yyyy-MM-dd HH:mm:ss} UTC ({(e - r.StartedUtc).TotalSeconds:0} s)" : "") +
                       $", machine {s.Machine}, tool {s.ToolVersion}."));

        string verdictCss = r.Verdict switch
        {
            Verdict.GeometryRecovered => "ok", Verdict.GeometryRecoveredWithWarnings => "warn",
            Verdict.NoRecoveryNeeded => "ok", _ => "fail"
        };
        b.Add(new Heading(2, "Result"));
        b.Add(new Para($"**Verdict: {VerdictText(r.Verdict)}**", "verdict " + verdictCss));
        b.Add(new Para(r.Summary));
        b.Add(new Table(new[] { "Item", "Value" }, new List<string[]>
        {
            new[] { "Recovery scope", r.Verdict == Verdict.NoRecoveryNeeded ? "none needed" : "Geometry only (bodies, free lines/arcs, names, layers, colours, attributes)" },
            new[] { "Parametric recovery", "No. Feature history, expressions, sketches and datums are not carried; the NX 10 part holds unparameterised geometry." +
                    (r.Hybrid is { Accepted: true } ha ? $" Partial feature recovery is in the separate hybrid part: {ha.FeaturesRecreated} of {ha.SourceFeatures} source features re-created (see below)." : "") },
            new[] { "Output part", r.OutputPart ?? "(none)" },
            new[] { "Hybrid part (Phase 4)", r.Hybrid is null ? "not attempted" : r.Hybrid.Accepted ? r.Hybrid.OutputPart ?? "" : r.Hybrid.Status },
            new[] { "Original file unchanged", r.SourceUnchanged ? "yes (SHA-256 identical before and after)" : "NO - see warnings" },
        }));

        b.Add(new Heading(2, "Source"));
        var src = new List<string[]>
        {
            new[] { "File", s.SourcePath },
            new[] { "Size", i.Source is { } f ? $"{f.Bytes:N0} bytes" : "" },
            new[] { "SHA-256", r.SourceSha256 },
            new[] { "Container", r.SourceContainer + (i.Source is { } f2 ? $" (first bytes {f2.First8Hex})" : "") },
            new[] { "Last saved by", r.SourceLastSavedBy ?? "(unknown)" },
        };
        if (s.ReferenceNx10Path is { } rp)
            src.Add(new[] { "NX 10 reference", rp + (i.Reference is { } rf ? $" ({rf.Bytes:N0} bytes, SHA-256 {rf.Sha256})" : "") });
        b.Add(new Table(new[] { "Item", "Value" }, src));
        if (i.SaveHistory.Count > 0)
        {
            b.Add(new Para("Most recent save history entries (read by NX 12):"));
            b.Add(new Table(new[] { "Program", "UTC", "Entry" }, i.SaveHistory.Take(6).Select(h => new[] { h.Program, h.Utc, h.Note }).ToList()));
        }
        if (i.SourceContent.Count > 0)
        {
            b.Add(new Para("Content found in the source by the NX 12 inspector:"));
            b.Add(new Table(new[] { "Item", "Count" }, i.SourceContent.Select(c => new[] { c.Item, c.Value }).ToList()));
        }

        b.Add(new Heading(2, "Steps"));
        b.Add(new Table(new[] { "Step", "Status", "Seconds", "Message" },
            r.Steps.Select(x => new[] { x.Name.ToString(), x.Status.ToString(), x.Seconds is { } sec ? sec.ToString("0.0", Inv) : "", x.Message }).ToList(), new[] { 1 }));

        foreach (var g in i.GeometryComparisons)
        {
            var gs = g.Summary;
            b.Add(new Heading(2, $"Geometry: recovered NX 10 part vs {gs.Against}"));
            b.Add(new Para($"**{(gs.Pass ? (gs.PassedOnControl.Count > 0 ? "PASS on control measurement" : "PASS") : "FAIL")}**: live bodies {gs.SourceBodies} -> {gs.RecoveredBodies}" +
                           (gs.ExcludedNonLiveSource > 0 ? $" ({gs.ExcludedNonLiveSource} non-live source bodies excluded: consumed by later features, no geometry of their own)" : "") +
                           $". Tolerances: volume and area {s.Tolerances.RelVolume:G2} relative, bounding box {s.Tolerances.BboxMm:G2} mm.", gs.Pass ? "ok" : "fail"));
            b.Add(new Table(new[] { "Measure", "Source", "Recovered", "Difference" }, new List<string[]>
            {
                new[] { "Total volume (mm³)", F(gs.SourceVolumeMm3), F(gs.RecoveredVolumeMm3), Rel(gs.SourceVolumeMm3, gs.RecoveredVolumeMm3) },
                new[] { "Total area (mm²)", F(gs.SourceAreaMm2), F(gs.RecoveredAreaMm2), Rel(gs.SourceAreaMm2, gs.RecoveredAreaMm2) },
                new[] { "Largest body volume difference", "", "", G(gs.MaxRelVolumeDiff) + " relative" },
                new[] { "Largest body area difference", "", "", G(gs.MaxRelAreaDiff) + " relative" },
                new[] { "Largest bounding-box difference", "", "", G(gs.MaxBboxDiffMm) + " mm" },
            }));
            b.Add(new Table(new[] { "Source body", "Volume (mm³)", "Area (mm²)", "Vol rel diff", "Area rel diff", "BBox diff (mm)", "Result" },
                g.Pairs.Select(p => new[]
                {
                    $"{p.Source.JournalId} #{p.Source.Index}", F(p.Source.VolumeMm3), F(p.Source.AreaMm2),
                    G(p.RelVolume), G(p.RelArea), G(p.BboxMaxMm), p.Pass ? (p.Reason is { } why ? "pass: " + why : "pass") : "FAIL: " + p.Reason
                }).ToList(), new[] { 6 }));
            if (gs.Failures.Count > 0) b.Add(new Bullets(gs.Failures));
            if (gs.PassedOnControl.Count > 0)
            {
                b.Add(new Para("These bodies failed the direct comparison on volume or area alone and passed only on the control measurement (next section). " +
                               "The differences in the tables above are the direct ones.", "warn"));
                b.Add(new Bullets(gs.PassedOnControl));
            }
        }

        if (r.ControlMeasurements.Count > 0)
        {
            b.Add(new Heading(2, "Control measurement"));
            b.Add(new Para("NX measures a body inside its own part slightly differently from the same body after a Parasolid transfer. A body that failed " +
                           "on volume or area alone was therefore measured again: the body of the original NX 10 part and the recovered body were each exported " +
                           "by NX 10 from their own part and imported into one empty part, then measured the same way. The body passes only if both then agree " +
                           $"within the normal tolerances (volume and area {s.Tolerances.RelVolume:G2} relative) and have the same faces, edges and face types. " +
                           "This needs the original NX 10 file; without it the failure stands."));
            b.Add(new Table(new[] { "Recovered body", "Direct failure", "Original in its part (mm³)", "Recovered in its part (mm³)", "Original after transfer (mm³)", "Recovered after transfer (mm³)", "Rel diff after transfer", "Faces / edges", "Result" },
                r.ControlMeasurements.Select(m => new[]
                {
                    $"#{m.RecoveredIndex} (original {m.ReferenceBody})", m.DirectFailure, F(m.ReferenceInPartVolumeMm3), F(m.RecoveredInPartVolumeMm3),
                    F(m.ReferenceVolumeMm3), F(m.RecoveredVolumeMm3), $"volume {G(m.RelVolume)}, area {G(m.RelArea)}",
                    $"{m.ReferenceFaces}/{m.ReferenceEdges} vs {m.RecoveredFaces}/{m.RecoveredEdges}{(m.SameFaceTypes ? ", same face types" : ", FACE TYPES DIFFER")}",
                    m.Pass ? "pass" : "FAIL: " + m.Note
                }).ToList(), new[] { 8 }));
        }

        if (i.Properties is { } pc)
        {
            var ps = pc.Summary;
            b.Add(new Heading(2, "Non-geometric data: recovered NX 10 part vs NX 12 source"));
            b.Add(new Para($"**{(ps.Pass ? "PASS" : "DIFFERENCES")}**: bodies {ps.BodiesPass}/{ps.BodiesCompared} (name, layer, colour, blank state, attributes); " +
                           $"free curves {ps.CurvesPass}/{ps.CurvesSource}{(ps.CurvesExtra > 0 ? $" (+{ps.CurvesExtra} extra)" : "")}; part attribute issues {ps.PartAttributeIssues}; " +
                           $"work layer {(ps.WorkLayerMatch ? "same" : "differs")}; layer state mismatches {ps.LayerStateMismatches}; category issues {ps.CategoryIssues}.", ps.Pass ? "ok" : "warn"));
            if (ps.RenamedAttributes.Count > 0)
            {
                b.Add(new Para("Attributes NX 10 stores under its own reserved title (value, type and unit identical):"));
                b.Add(new Bullets(ps.RenamedAttributes.Distinct().ToList()));
            }
            if (ps.Issues.Count > 0) b.Add(new Bullets(ps.Issues.Take(200).ToList()));
        }

        if (r.Hybrid is { } h) Hybrid(b, h, s);

        b.Add(new Heading(2, "Not recovered / not carried"));
        if (r.NotRecovered.Count == 0) b.Add(new Para("Nothing reported."));
        else b.Add(new Table(new[] { "Category", "Count", "Detail" }, r.NotRecovered.Select(m => new[] { m.Category, m.Count.ToString(Inv), m.Detail }).ToList()));

        if (r.Warnings.Count > 0) { b.Add(new Heading(2, "Warnings")); b.Add(new Bullets(r.Warnings)); }

        b.Add(new Heading(2, "Environment"));
        b.Add(new Table(new[] { "NX", "Install", "run_journal", "Parasolid kernel", "NXOpen" },
            i.Installations.Values.OrderBy(x => x.Version).Select(x => new[] { x.DisplayName + " " + x.DisplayVersion, x.BaseDir, x.RunJournal, x.ParasolidKernel ?? "", x.NxOpenVersion ?? "" }).ToList()));
        b.Add(new Para($"Job folder: {s.JobDirectory}. Every operation is logged in logs/operations.jsonl; each NX process has its adapter_job/adapter_result JSON and stdout/stderr next to its output. Failed attempts are kept."));
        return b;
    }

    static void Hybrid(List<Block> b, HybridResult h, JobSpec s)
    {
        b.Add(new Heading(2, "Hybrid part: partial feature recovery (Phase 4)"));
        b.Add(new Para(h.Accepted ? $"**ACCEPTED**: {StripPrefix(h.Status, "accepted: ")}." : $"**NOT PRODUCED**: {StripPrefix(h.Status, "not produced: ")}.", h.Accepted ? "ok" : "warn"));
        b.Add(new Para("Each live body is either rebuilt from its exact geometry just before its last features (exported from NX 12 with the model rolled back) " +
                       "plus those features re-created as real NX 10 features, or imported as its final geometry, as in the geometry part. A body keeps its re-created " +
                       "features only if NX 10's result matches the source body (volume and area 1e-6 relative, bounding box 1e-4 mm); otherwise everything done " +
                       "for it is undone. The part is accepted only if it passes the same comparison as the geometry part. Re-created extrudes get a new sketch holding " +
                       "the exact profile, without the original dimensions and constraints. Feature expressions keep the source values and formulas under new names. " +
                       "Everything before each body's replayed features is not carried: **this is not full parametric recovery.**"));
        var rows = new List<string[]>
        {
            new[] { "Source features (all)", h.SourceFeatures.ToString(Inv) },
            new[] { "Live bodies", h.LiveBodies.ToString(Inv) },
            new[] { "Bodies with re-created features", h.BodiesWithFeatures.ToString(Inv) },
            new[] { "Features re-created in NX 10", h.FeaturesRecreated.ToString(Inv) },
            new[] { "New sketches (profiles of re-created extrudes)", h.SketchesCreated.ToString(Inv) },
            new[] { "Feature types in the saved part (fresh NX 10 open)", string.Join(", ", h.Nx10FeatureTypes.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}")) },
        };
        foreach (var g in h.Geometry) rows.Add(new[] { "Geometry vs " + g.Against, $"{(g.Pass ? "PASS" : "FAIL")}: {g.RecoveredBodies}/{g.SourceBodies} bodies, max volume diff {G(g.MaxRelVolumeDiff)}, max bbox diff {G(g.MaxBboxDiffMm)} mm" });
        if (h.Properties is { } p) rows.Add(new[] { "Non-geometric data vs NX 12 source", $"{(p.Pass ? "PASS" : "DIFFERENCES")}: bodies {p.BodiesPass}/{p.BodiesCompared}, free curves {p.CurvesPass}/{p.CurvesSource}" });
        b.Add(new Table(new[] { "Item", "Value" }, rows));
        if (h.Groups.Count > 0)
            b.Add(new Table(new[] { "Source body", "Planned features", "Result", "Re-created", "Detail" },
                h.Groups.Select(g => new[]
                {
                    g.SourceBody, string.Join(", ", g.Features), g.Kept ? "pass: features kept" : g.Scripted ? "FAIL: final geometry imported" : "Skipped: final geometry imported",
                    g.Kept ? $"{g.FeaturesCreated} features, {g.SketchesCreated} sketches" : "0", g.Reason
                }).ToList(), new[] { 2 }));
    }

    static string StripPrefix(string s, string p) => s.StartsWith(p, StringComparison.Ordinal) ? s[p.Length..] : s;

    public static string VerdictText(Verdict v) => v switch
    {
        Verdict.GeometryRecovered => "Geometry recovered (not parametric)",
        Verdict.GeometryRecoveredWithWarnings => "Geometry recovered with warnings (not parametric)",
        Verdict.NoRecoveryNeeded => "No recovery needed: the file already opens in NX 10",
        _ => "Recovery failed"
    };

    static string F(double? v) => v is { } d ? d.ToString("N3", Inv) : "";
    static string G(double? v) => v is { } d ? d.ToString("G3", Inv) : "";
    static string Rel(double a, double b) => GeometryComparer.Rel(a, b) is { } d ? d.ToString("G3", Inv) + " relative" : "";

    // ---- Markdown ----
    static string ToMarkdown(List<Block> blocks)
    {
        var sb = new StringBuilder();
        foreach (var bl in blocks)
        {
            switch (bl)
            {
                case Heading h: sb.Append('#', h.Level).Append(' ').AppendLine(h.Text).AppendLine(); break;
                case Para p: sb.AppendLine(p.Text).AppendLine(); break;
                case Bullets l: foreach (var x in l.Items) sb.Append("- ").AppendLine(x); sb.AppendLine(); break;
                case Table t:
                    sb.Append("| ").Append(string.Join(" | ", t.Header)).AppendLine(" |");
                    sb.Append('|').Append(string.Concat(t.Header.Select(_ => "---|"))).AppendLine();
                    foreach (var row in t.Rows) sb.Append("| ").Append(string.Join(" | ", row.Select(MdCell))).AppendLine(" |");
                    sb.AppendLine(); break;
            }
        }
        return sb.ToString();
    }

    static string MdCell(string s) => s.Replace("|", "\\|").Replace("\r", "").Replace("\n", "<br>");

    // ---- HTML ----
    static string ToHtml(List<Block> blocks, ReportInput input) => ToHtml(blocks, "Recovery report " + input.Result.JobId);

    static string ToHtml(List<Block> blocks, string title)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>")
          .Append(H(title)).Append("</title><style>")
          .Append("body{font:14px/1.45 'Segoe UI',system-ui,sans-serif;margin:24px auto;max-width:1200px;padding:0 16px;color:#1f2328;background:#fff}")
          .Append("h1{font-size:22px;margin:0 0 6px}h2{font-size:17px;margin:28px 0 8px;border-bottom:1px solid #d0d7de;padding-bottom:4px}")
          .Append("table{border-collapse:collapse;margin:6px 0 12px;width:100%}th,td{border:1px solid #d0d7de;padding:4px 8px;text-align:left;vertical-align:top}")
          .Append("th{background:#f6f8fa}td{font-variant-numeric:tabular-nums}code{background:#f6f8fa;padding:1px 4px;border-radius:3px}")
          .Append(".verdict{font-size:17px;padding:10px 14px;border-radius:6px}.verdict.ok{background:#dafbe1}.verdict.warn{background:#fff8c5}.verdict.fail{background:#ffebe9}")
          .Append("p.ok strong{color:#1a7f37}p.warn strong{color:#9a6700}p.fail strong{color:#cf222e}")
          .Append("td.s-pass,td.s-Succeeded,td.s-PASS,td.s-IMPROVED{color:#1a7f37}td.s-Warning{color:#9a6700}td.s-FAIL,td.s-Failed,td.s-REGRESSION,td.s-Error,td.s-ERROR{color:#cf222e;font-weight:600}td.s-Skipped{color:#6e7781}")
          .Append("</style></head><body>");
        foreach (var bl in blocks)
        {
            switch (bl)
            {
                case Heading h: sb.Append($"<h{h.Level}>").Append(H(h.Text)).Append($"</h{h.Level}>"); break;
                case Para p: sb.Append(p.Css is null ? "<p>" : $"<p class=\"{p.Css}\">").Append(Inline(p.Text)).Append("</p>"); break;
                case Bullets l: sb.Append("<ul>"); foreach (var x in l.Items) sb.Append("<li>").Append(Inline(x)).Append("</li>"); sb.Append("</ul>"); break;
                case Table t:
                    sb.Append("<table><thead><tr>");
                    foreach (var c in t.Header) sb.Append("<th>").Append(H(c)).Append("</th>");
                    sb.Append("</tr></thead><tbody>");
                    foreach (var row in t.Rows)
                    {
                        sb.Append("<tr>");
                        for (int k = 0; k < row.Length; k++)
                        {
                            bool status = t.StatusColumns?.Contains(k) == true;
                            string cls = status ? " class=\"s-" + H(row[k].Split(':')[0].Trim()) + "\"" : "";
                            sb.Append("<td").Append(cls).Append('>').Append(Inline(row[k])).Append("</td>");
                        }
                        sb.Append("</tr>");
                    }
                    sb.Append("</tbody></table>"); break;
            }
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    static string H(string s) => WebUtility.HtmlEncode(s);

    /// <summary>HTML-encodes, then renders **bold** and `code` (the only Markdown used in report text).</summary>
    static string Inline(string s)
    {
        string e = H(s);
        e = System.Text.RegularExpressions.Regex.Replace(e, @"\*\*(.+?)\*\*", "<strong>$1</strong>");
        e = System.Text.RegularExpressions.Regex.Replace(e, @"`(.+?)`", "<code>$1</code>");
        return e;
    }
}
