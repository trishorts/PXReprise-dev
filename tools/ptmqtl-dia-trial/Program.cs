// ptmQtl's DIA trial (ptmQtl D93, route B; G70). One MetaMorpheus DiaLibrarySearch, read as ptmQtl observations by
// PXReprise.Runner's PtmQtlDia; the engine computes occupancy itself (mzLib's SiteOccupancyCalculator), and
// ptmqtl.site_pairs' rules run on it unchanged (PtmQtlCore.SitePairs: S2, S2c, S5's duplicate merge, type A with bounds
// and depth, D78's null, type P). Nothing is written to a store or a catalog: the output is a folder of tables, labelled
// a trial and library-localized. One deposit alone: nothing it gives is an age effect.
//
// usage: dotnet run -c Release --project tools/ptmqtl-dia-trial -- --dataset <id> --precursors <AllDiaPrecursors.tsv>
//          --out <dir> [--results <results.txt>] [--database <file>]... [--ambiguity <tsv>] [--rule strict|loose|unchecked]
//          [--species <name>] [--engine-version <x.y.z>] [--protease trypsin] [--pairs tested|all]
// --results gives the MetaMorpheus release and the databases the search loaded; --database and --engine-version
// override them. --ambiguity is required unless --rule unchecked (which is never for a reported result).
// --pairs tested (the default) writes every type P row and every tested type A row, and counts the untested type A
// pairs in left_out.tsv by reason (PtmQtlDia.TestedPairs); q-values are the same either way. --pairs all writes every
// candidate pair (1.72 M rows, 439 MB, for PXD050610's 2-run smoke search).
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using PXReprise.Bundle;
using PXReprise.Runner;

var options = new Dictionary<string, List<string>>(StringComparer.Ordinal);
for (var i = 0; i < args.Length; i++)
{
    if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
        return Fail($"argument '{args[i]}' is not --name value");
    if (!options.TryGetValue(args[i], out var values)) options[args[i]] = values = [];
    values.Add(args[++i]);
}
string? One(string name) => options.TryGetValue(name, out var v) ? v[^1] : null;

var dataset = One("--dataset");
var precursorsPath = One("--precursors");
var outDir = One("--out");
if (dataset is null || precursorsPath is null || outDir is null) return Fail("--dataset, --precursors and --out are required");
var resultsTxt = One("--results");
var rule = (One("--rule") ?? "strict") switch
{
    "strict" => LibraryLocalization.Strict,
    "loose" => LibraryLocalization.Loose,
    "unchecked" => LibraryLocalization.Unchecked,
    var other => (LibraryLocalization?)null,
};
if (rule is null) return Fail("--rule is strict, loose or unchecked");
var databases = options.TryGetValue("--database", out var d) ? d : resultsTxt is null ? [] : PtmQtlDia.Databases(resultsTxt);
if (databases.Count == 0) return Fail("no database: give --database, or --results naming the search's databases");
var engineVersion = One("--engine-version") ?? (resultsTxt is null ? null : PtmQtlDia.EngineVersion(resultsTxt));
if (engineVersion is null) return Fail("the search's MetaMorpheus release is unknown: give --engine-version, or --results naming a release");
var ambiguityPath = One("--ambiguity");
if (ambiguityPath is null && rule != LibraryLocalization.Unchecked) return Fail($"--rule {rule.ToString()!.ToLowerInvariant()} needs --ambiguity");
var pairsWritten = One("--pairs") ?? "tested";
if (pairsWritten is not ("tested" or "all")) return Fail("--pairs is tested or all");

try
{
    var started = DateTime.UtcNow;
    var rows = PtmQtlDia.ReadPrecursors(precursorsPath);
    var proteins = PtmQtlDia.ReadProteins(databases, out var conflicting);
    var ambiguity = ambiguityPath is null ? null : PtmQtlDia.ReadAmbiguity(ambiguityPath);
    var (data, counts) = PtmQtlDia.Read(dataset, One("--species") ?? "Homo sapiens", rows, proteins, ambiguity, rule.Value, engineVersion,
        One("--protease") ?? "trypsin", conflicting);
    counts["accessions with two sequences in the databases"] = conflicting.Count;
    var result = PtmQtlCore.SitePairs(data);

    Directory.CreateDirectory(outDir);
    var inv = CultureInfo.InvariantCulture;
    string Cell(object? v) => v switch
    {
        null => "",
        double x => double.IsFinite(x) ? x.ToString("R", inv) : "",
        bool b => b ? "true" : "false",
        IEnumerable<object?> list => string.Join(";", list.Select(Cell)),
        IFormattable f => f.ToString(null, inv),
        _ => v.ToString() ?? "",
    };
    void Write(string name, IReadOnlyList<string> header, IEnumerable<IEnumerable<object?>> lines)
    {
        using var w = new StreamWriter(Path.Combine(outDir, name));
        w.WriteLine(string.Join('\t', header));
        foreach (var line in lines) w.WriteLine(string.Join('\t', line.Select(Cell)));
    }

    var (tested, untested) = PtmQtlDia.TestedPairs(result);
    var written = pairsWritten == "all" ? result.Rows : tested;
    var columns = result.Rows.FirstOrDefault()?.Keys.ToList() ?? [];
    Write("ptm_pairs.tsv", columns, written.Select(r => columns.Select(c => r[c])));
    Write("left_out.tsv", ["step", "reason", "n"],
        counts.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new object?[] { "read", kv.Key, kv.Value })
            .Concat(result.LeftOut.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new object?[] { "site_pairs", kv.Key, kv.Value }))
            .Concat(untested.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new object?[]
                { pairsWritten == "all" ? "site_pairs (written)" : "site_pairs (not written)", kv.Key, kv.Value })));
    Write("occupancy.tsv", ["run", "protein", "position", "residue", "site_type", "modification", "state", "fraction", "intensity_modified", "intensity_total", "unmodified_quantified"],
        data.Occupancy.Select(c => new object?[] { c.Run, c.Protein, c.Position, c.Residue.ToString(), c.SiteType, c.Modification, c.State,
            c.State == "quantified" ? c.Fraction : null, c.IntensityModified, c.IntensityTotal, c.UnmodifiedQuantified }));
    Write("depth.tsv", ["run", "target_precursor_rows", "log2"],
        data.TargetPsms.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new object?[] { kv.Key, kv.Value, Math.Log2(kv.Value) }));

    string Sha(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }
    var record = new Dictionary<string, object?>
    {
        ["what"] = "ptmQtl DIA trial (D93 route B): occupancy computed by the engine from DIA precursors, library-localized; not stored, not an age effect",
        ["dataset"] = dataset,
        ["definition"] = PtmQtlCore.PairDefinition,
        ["identification_filter"] = data.IdentificationFilter,
        ["localization_rule"] = rule.ToString()!.ToLowerInvariant(),
        ["metamorpheus"] = engineVersion,
        ["inputs"] = new Dictionary<string, object?>
        {
            ["precursors"] = new { path = Path.GetFullPath(precursorsPath), sha256 = Sha(precursorsPath) },
            ["results_txt"] = resultsTxt is null ? null : new { path = Path.GetFullPath(resultsTxt), sha256 = Sha(resultsTxt) },
            ["ambiguity"] = ambiguityPath is null ? null : new { path = Path.GetFullPath(ambiguityPath), sha256 = Sha(ambiguityPath) },
            ["databases"] = databases.Select(p => new { path = Path.GetFullPath(p), sha256 = Sha(p) }).ToList(),
        },
        ["mzlib"] = typeof(Quantification.PtmQtl.SiteOccupancyCalculator).Assembly.GetName().Version?.ToString(),
        ["runs"] = data.RunToSample.Count,
        ["pairs_written"] = pairsWritten == "all"
            ? "all: every type A candidate pair, tested or not, and every type P row"
            : "tested: every tested type A pair and every type P row; untested type A pairs are counted in left_out.tsv",
        ["type_a_tested"] = tested.Count(r => (string?)r["result_type"] == "A"),
        ["type_a_untested"] = untested.Values.Sum(),
        ["type_p_rows"] = result.Rows.Count(r => (string?)r["result_type"] == "P"),
        ["ptm_pairs_rows"] = written.Count,
        ["depth_null"] = result.DepthNull is { } n ? new { real_calls = n.RealCalls, null_calls = n.NullCalls, share = double.IsFinite(n.Share) ? n.Share : (double?)null, depth_like = n.DepthLike } : null,
        ["started_utc"] = started.ToString("O", inv),
        ["seconds"] = (DateTime.UtcNow - started).TotalSeconds,
    };
    File.WriteAllText(Path.Combine(outDir, "run.json"), JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"{dataset}: {data.RunToSample.Count} runs, {data.Observations.Count} observations, {data.Occupancy.Count} occupancy cells; "
        + $"type A {record["type_a_tested"]} tested and {record["type_a_untested"]} untested, {record["type_p_rows"]} type P; "
        + $"{written.Count} rows written ({pairsWritten}) -> {outDir}");
    return 0;
}
catch (RunnerException e)
{
    return Fail(e.Message);
}

static int Fail(string message)
{
    Console.Error.WriteLine($"pxr-ptmqtl-dia-trial: {message}");
    return 2;
}
