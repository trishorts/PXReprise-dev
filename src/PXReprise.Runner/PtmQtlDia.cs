using System.Globalization;
using MassSpectrometry;
using Omics.Modifications;
using Proteomics;
using PXReprise.Bundle;
using Quantification.PtmQtl;
using UsefulProteomicsDatabases;

namespace PXReprise.Runner;

/// <summary>Which library entries carrying a biological modification the DIA trial admits, from the DDA PSMs that
/// built the library (ptmQtl G70; D7's analogue: DIA does not localize an entry again).</summary>
public enum LibraryLocalization
{
    /// <summary>Some level-1 PSM, and none at 2A, 3, 4 or 5: the position was never in doubt.</summary>
    Strict,

    /// <summary>Some level-1 PSM, and none at 2A: levels 3 to 5 (two or more ambiguities at once) are admitted.</summary>
    Loose,

    /// <summary>Every entry, unchecked: for a search whose library has no ambiguity counts. Never for a reported result.</summary>
    Unchecked,
}

/// <summary>ptmQtl's DIA trial (D93, route B): one MetaMorpheus DIA search's precursor table read as the observations
/// the ptmQtl engines take, with occupancy computed by the engine itself, never stored.</summary>
/// <remarks>
/// <para><b>Rows (S7 for DIA, proposed in G70).</b> A target precursor (<c>T</c>) whose run and global q-values are both at
/// or below <see cref="QValue"/>, as the search applied them. Decoy, entrapment and contaminant rows never enter.</para>
/// <para><b>Depth (D40 for DIA, proposed in G70).</b> Each run's target precursor rows that pass, at any protein and any
/// localization.</para>
/// <para><b>Observations.</b> One per run and full sequence: its charges' quantities summed, as a peptidoform's charges
/// are summed in DDA. A charge without a quantity adds nothing; with none, the observation is identified, not
/// quantified. One protein accession only (as S7 reads PSMs), its base sequence found exactly once in that protein in
/// the search's databases, which give its start, end and previous residue.</para>
/// <para><b>Localization.</b> An entry carrying a biological modification enters under <see cref="LibraryLocalization"/>,
/// read from the library's ambiguity counts; an entry they do not list has no evidence and is left out. Entries of one
/// peptide whose modifications have the same chemical formulas, with the biological ones at other positions (positional
/// isomers, phosphorylation on S and on T included), are all left out: DIA may give one peak to both.</para>
/// <para><b>Occupancy (D93 B).</b> mzLib's <see cref="SiteOccupancyCalculator"/> over the observations, per run, written as
/// the stored cells the engines read: a site covered with its modified form never seen is a covered-zero, as
/// MetaMorpheus writes from 1.1.13 on.</para>
/// <para><b>Artefact rules.</b> S2c (trypsin's gate, never lifted: the library's peptides come from searches of several
/// releases), S2d (b) (the label's mass from mzLib's registry) and S2e, each reading every placed entry, admitted or not,
/// with an entry's passing rows as S2e's PSMs. S2d (a) needs a deposit's cysteine class from the operator's list, which
/// the trial does not take.</para>
/// </remarks>
public static class PtmQtlDia
{
    /// <summary>The run and global q-value a precursor row must reach (D82's comparison: at or below).</summary>
    public const double QValue = 0.01;

    /// <summary>The trial's identification filter, as the run record states it.</summary>
    public const string Filter = "DIA precursor: QValue_Precursor_Run <= 0.01 AND QValue_Precursor_Global <= 0.01, target rows";

    /// <summary>The ambiguity levels MetaMorpheus writes, in the counts file's column order.</summary>
    public static readonly IReadOnlyList<string> Levels = ["1", "2A", "2B", "2C", "2D", "3", "4", "5"];

    /// <summary>One library entry's DDA PSMs at 1 %, by ambiguity level.</summary>
    public sealed record AmbiguityCounts(IReadOnlyDictionary<string, long> ByLevel)
    {
        private long At(string level) => ByLevel.GetValueOrDefault(level);

        /// <summary>Whether the entry enters under the rule.</summary>
        public bool Admits(LibraryLocalization rule) => rule switch
        {
            LibraryLocalization.Strict => At("1") > 0 && At("2A") == 0 && At("3") == 0 && At("4") == 0 && At("5") == 0,
            LibraryLocalization.Loose => At("1") > 0 && At("2A") == 0,
            _ => true,
        };
    }

    /// <summary>The library's ambiguity counts (<c>full_sequence</c>, then one column per level, as
    /// <c>level_1</c> ... <c>level_5</c>), by full sequence.</summary>
    public static Dictionary<string, AmbiguityCounts> ReadAmbiguity(string path)
    {
        using var reader = new StreamReader(path);
        var header = (reader.ReadLine() ?? throw new RunnerException($"{path} is empty")).TrimStart('﻿').Split('\t');
        var full = Array.IndexOf(header, "full_sequence");
        if (full < 0) throw new RunnerException($"{path} has no full_sequence column");
        var columns = Levels.Select(l => (Level: l, Index: Array.IndexOf(header, $"level_{l}"))).ToList();
        if (columns.FirstOrDefault(c => c.Index < 0) is { Level: { } missing })
            throw new RunnerException($"{path} has no level_{missing} column");
        var result = new Dictionary<string, AmbiguityCounts>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            var f = line.Split('\t');
            result[f[full]] = new AmbiguityCounts(columns.ToDictionary(c => c.Level,
                c => long.Parse(f[c.Index], NumberStyles.Integer, CultureInfo.InvariantCulture), StringComparer.Ordinal));
        }
        return result;
    }

    /// <summary>Each target protein's sequence by accession, from the search's databases (FASTA or UniProt XML). An
    /// accession two entries give different sequences (a human keratin also in the contaminant panel) has no sequence
    /// here and is named in <paramref name="conflicting"/>: its peptides' positions cannot be told.</summary>
    public static Dictionary<string, string> ReadProteins(IEnumerable<string> databases, out HashSet<string> conflicting)
    {
        conflicting = new HashSet<string>(StringComparer.Ordinal);
        var sequences = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in databases)
        {
            var lower = path.ToLowerInvariant();
            // maxHeterozygousVariants: 0 applies no sequence variant, so each entry is one protein under its own accession.
            List<Protein> proteins = lower.EndsWith(".xml") || lower.EndsWith(".xml.gz")
                ? ProteinDbLoader.LoadProteinXML(path, generateTargets: true, DecoyType.None, Array.Empty<Modification>(), false,
                    modTypesToExclude: null, out _, maxThreads: 1, maxHeterozygousVariants: 0)
                : ProteinDbLoader.LoadProteinFasta(path, generateTargets: true, DecoyType.None, false, out _, maxThreads: 1);
            foreach (var p in proteins)
            {
                if (conflicting.Contains(p.Accession)) continue;
                if (sequences.TryGetValue(p.Accession, out var known) && known != p.BaseSequence)
                {
                    conflicting.Add(p.Accession);
                    sequences.Remove(p.Accession);
                    continue;
                }
                sequences[p.Accession] = p.BaseSequence;
            }
        }
        return sequences;
    }

    /// <summary>The MetaMorpheus release a search's <c>results.txt</c> names on its first line, or null when it names none.</summary>
    public static string? EngineVersion(string resultsTxt)
    {
        var first = File.ReadLines(resultsTxt).FirstOrDefault() ?? "";
        const string prefix = "MetaMorpheus: version ";
        return first.StartsWith(prefix, StringComparison.Ordinal) && Version.TryParse(first[prefix.Length..].Trim(), out var v) ? v.ToString() : null;
    }

    /// <summary>The databases a search's <c>results.txt</c> says it loaded (their <c>Path:</c> lines), in order.</summary>
    public static List<string> Databases(string resultsTxt) =>
        File.ReadLines(resultsTxt).Select(l => l.Trim()).Where(l => l.StartsWith("Path: ", StringComparison.Ordinal))
            .Select(l => l["Path: ".Length..].Trim()).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>One precursor row as the trial reads it: the reader's own record, reduced to what is used.</summary>
    public sealed record PrecursorRow(string FileName, string FullSequence, string BaseSequence, int Charge, string ProteinAccession,
        string Label, double RunQValue, double GlobalQValue, double? Quantity, PrecursorQuantityKind? Kind);

    /// <summary>A search's precursor table, through mzLib's reader (the released contract for MetaMorpheus 1.1.16's table).</summary>
    public static List<PrecursorRow> ReadPrecursors(string path)
    {
        var file = new global::Readers.DiaPrecursorFile(path);
        file.LoadResults();
        return file.Results.Select(r => new PrecursorRow(r.FileName, r.FullSequence, r.BaseSequence, r.PrecursorCharge, r.ProteinAccession,
            r.Label, r.QValuePrecursorRun, r.QValuePrecursorGlobal, r.PrecursorQuantity, r.QuantityState)).ToList();
    }

    private static void Count(Dictionary<string, long> counts, string reason, long n = 1) => counts[reason] = counts.GetValueOrDefault(reason) + n;

    /// <summary>A run's key: its file name without the extension.</summary>
    public static string RunOf(string fileName) => Path.GetFileNameWithoutExtension(fileName);

    /// <summary>The <c>ptm_pairs</c> rows the trial writes by default: every type P row and every tested type A row,
    /// overlapping ones included (flagged, as in the full table). An untested type A pair carries no statistic and
    /// enters no q-value (mzLib's Benjamini-Hochberg counts finite p-values only), so leaving it out changes no number
    /// in the rows kept; it is counted instead, by mzLib's reason and by same or different protein.</summary>
    public static (List<Row> Rows, Dictionary<string, long> Untested) TestedPairs(SitePairsResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Rows.Count != result.Pairs.Count)
            throw new RunnerException($"site_pairs gave {result.Rows.Count} rows for {result.Pairs.Count} pairs");
        var rows = new List<Row>();
        var untested = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < result.Rows.Count; i++)
        {
            var p = result.Pairs[i].Pair;
            if (p.ResultType != PairResultType.A || p.TestStatus == PairTestStatus.Tested)
            {
                rows.Add(result.Rows[i]);
                continue;
            }
            var reason = p.TestStatus switch
            {
                PairTestStatus.TooFewSharedRuns => $"fewer than {PtmPairEngine.MinRunsForRunLevel} shared runs",
                PairTestStatus.BothSitesMostlyBounds => "both sites a bound in most shared runs",
                PairTestStatus.NotEstimable => "not estimable (too few complete runs, a constant site, or depth carrying a site)",
                var other => other?.ToString() ?? "no test status",
            };
            Count(untested, $"type A untested, {(p.SiteA.ProteinAccession == p.SiteB.ProteinAccession ? "same protein" : "different proteins")}: {reason}");
        }
        return (rows, untested);
    }

    /// <summary>The trial's dataset (see the class remarks), and what each step left out.</summary>
    /// <param name="ambiguity">The library's ambiguity counts; required unless <paramref name="rule"/> is
    /// <see cref="LibraryLocalization.Unchecked"/>.</param>
    /// <param name="engineVersion">The search's MetaMorpheus release.</param>
    /// <param name="protease">The protease the library's peptides were cut with, for S2c (D60).</param>
    public static (PtmQtlDataset Dataset, Dictionary<string, long> Counts) Read(string datasetId, string species, IReadOnlyList<PrecursorRow> rows,
        IReadOnlyDictionary<string, string> proteins, IReadOnlyDictionary<string, AmbiguityCounts>? ambiguity, LibraryLocalization rule,
        string engineVersion, string protease = "trypsin", IReadOnlySet<string>? conflicting = null)
    {
        if (rule != LibraryLocalization.Unchecked && ambiguity is null)
            throw new RunnerException($"{datasetId}: the {rule} localization rule needs the library's ambiguity counts");
        if (!Version.TryParse(engineVersion, out _))
            throw new RunnerException($"{datasetId}: '{engineVersion}' is not a MetaMorpheus release");
        if (!PtmQtlRules.S2cProteases.TryGetValue(protease, out var cuts))
            throw new RunnerException($"{datasetId}: S2c is defined only for a protease that cuts after K or R; '{protease}' is not one (D60)");

        var counts = new Dictionary<string, long>(StringComparer.Ordinal) { ["precursor rows"] = rows.Count };
        // QuantProject's DEF-DIA-KIND (DATA-DEFINITIONS v3.38). A file with no quantity states (MetaMorpheus 1.1.16):
        // a blank quantity is NotLooked, an identification without a quantity, never a zero, and the rows are counted.
        // A file with states on some rows is refused where a blank quantity has a blank state (the writer is broken,
        // not old), and any file where a quantity is not finite and above 0, or carries a state that has no value.
        var hasKinds = rows.Any(r => r.Kind is not null);
        foreach (var r in rows)
        {
            if (r.Quantity is { } q)
            {
                if (r.Kind is not (null or PrecursorQuantityKind.Value))
                    throw new RunnerException($"{datasetId}: '{r.FullSequence}' in {r.FileName} has quantity {q} with state {r.Kind} (DEF-DIA-KIND)");
                if (!(double.IsFinite(q) && q > 0))
                    throw new RunnerException($"{datasetId}: '{r.FullSequence}' in {r.FileName} has quantity {q}, which is not finite and above 0 (DEF-DIA-KIND)");
            }
            else if (hasKinds && r.Kind is null)
                throw new RunnerException($"{datasetId}: '{r.FullSequence}' in {r.FileName} has a blank quantity and a blank state in a file that carries states (DEF-DIA-KIND)");
        }
        if (!hasKinds)
            counts["precursor rows with a blank quantity, read as NotLooked (the file carries no quantity states, DEF-DIA-KIND)"] = rows.Count(r => r.Quantity is null);
        var depth = new Dictionary<string, long>(StringComparer.Ordinal);
        var passing = new List<PrecursorRow>();
        foreach (var r in rows)
        {
            if (r.Label != "T") { Count(counts, $"rows left out: label {r.Label}"); continue; }
            if (!(r.RunQValue <= QValue && r.GlobalQValue <= QValue)) { Count(counts, "rows left out: run or global q-value above 0.01"); continue; }
            var run = RunOf(r.FileName);
            depth[run] = depth.GetValueOrDefault(run) + 1;
            passing.Add(r);
        }
        counts["rows passing (depth)"] = passing.Count;

        // Positional isomers: entries of one base sequence whose modifications have the same chemical formulas, with the
        // biological ones at other places. By formula, not name: phosphorylation on S and on T are one mass, so one peak.
        // A modification whose formula does not resolve keys by its name.
        string Isomers(string full)
        {
            var (bases, mods) = PtmQtlRules.Parse(full);
            var formulas = PtmQtlRules.FormulaForm(full)?.Split(';').Skip(1).Select(p => p[(p.IndexOf(':') + 1)..]);
            if (formulas is null) Count(counts, "positional isomer check: a formula does not resolve (keyed by name)");
            return bases + "|" + string.Join(";", (formulas ?? mods.Select(m => m.Name)).Order(StringComparer.Ordinal));
        }
        string Places(string full) => string.Join(";", PtmQtlRules.Parse(full).Modifications.Where(m => PtmQtlCore.IsBiological(m.Name))
            .Select(m => m.Position).Order());
        bool Biological(string full) => PtmQtlRules.Parse(full).Modifications.Any(m => PtmQtlCore.IsBiological(m.Name));
        var fulls = passing.Select(r => r.FullSequence).Distinct(StringComparer.Ordinal).ToList();
        var isomeric = fulls.Where(Biological).GroupBy(Isomers, StringComparer.Ordinal)
            .Where(g => g.Select(Places).Distinct(StringComparer.Ordinal).Count() > 1).ToList();
        var isomer = isomeric.SelectMany(g => g).ToHashSet(StringComparer.Ordinal);
        counts["positional isomer groups (left out)"] = isomeric.Count;

        // One decision per full sequence, so that every run of an entry enters or none does. Every entry is placed on its
        // protein first: the artefact rules read every placed entry as evidence, admitted or not (more evidence only
        // leaves more out, the safer error).
        var placeOf = new Dictionary<string, (string Protein, int Start, int End, char? Previous)?>(StringComparer.Ordinal);
        var admitted = new Dictionary<string, (string Protein, int Start, int End, char? Previous)?>(StringComparer.Ordinal);
        foreach (var g in passing.GroupBy(r => r.FullSequence, StringComparer.Ordinal))
        {
            var full = g.Key;
            string? reason = null;
            if (Biological(full))
            {
                if (isomer.Contains(full)) reason = "a positional isomer of another entry";
                else if (ambiguity is not null && rule != LibraryLocalization.Unchecked)
                {
                    if (!ambiguity.TryGetValue(full, out var a) || a.ByLevel.Values.Sum() == 0) reason = "no DDA ambiguity evidence";
                    else if (!a.Admits(rule)) reason = $"the {rule.ToString().ToLowerInvariant()} localization rule";
                }
            }
            var accessions = g.SelectMany(r => r.ProteinAccession.Split('|', StringSplitOptions.RemoveEmptyEntries)).Distinct(StringComparer.Ordinal).ToList();
            var baseSequence = g.First().BaseSequence;
            string? unplaced = null;
            (string, int, int, char?)? place = null;
            if (accessions.Count != 1) unplaced = "several protein accessions";
            else if (conflicting?.Contains(accessions[0]) == true) unplaced = "accession with two sequences in the search's databases";
            else if (!proteins.TryGetValue(accessions[0], out var sequence)) unplaced = "accession not in the search's databases";
            else
            {
                var at = sequence.IndexOf(baseSequence, StringComparison.Ordinal);
                if (at < 0) unplaced = "base sequence not in its protein";
                else if (sequence.IndexOf(baseSequence, at + 1, StringComparison.Ordinal) >= 0) unplaced = "base sequence twice in its protein";
                else place = (accessions[0], at + 1, at + baseSequence.Length, at > 0 ? (char?)sequence[at - 1] : null);
            }
            placeOf[full] = place;
            reason ??= unplaced;
            if (reason is not null) Count(counts, $"entries left out: {reason}");
            admitted[full] = reason is null ? place : null;
        }
        counts["entries admitted"] = admitted.Values.Count(v => v is not null);

        var observations = new List<PeptidoformObservation>();
        foreach (var g in passing.GroupBy(r => (Run: RunOf(r.FileName), r.FullSequence)).OrderBy(g => g.Key.Run, StringComparer.Ordinal)
                     .ThenBy(g => g.Key.FullSequence, StringComparer.Ordinal))
        {
            if (admitted[g.Key.FullSequence] is not { } p) continue;
            var quantified = g.Where(r => r.Quantity is > 0 && double.IsFinite(r.Quantity.Value) && r.Kind is null or PrecursorQuantityKind.Value).ToList();
            var intensity = quantified.Count > 0 ? quantified.Sum(r => r.Quantity!.Value) : double.NaN;
            if (g.Select(r => r.Charge).Distinct().Count() < g.Count())
                throw new RunnerException($"{datasetId}: '{g.Key.FullSequence}' has one charge twice in run {g.Key.Run}");
            observations.Add(new PeptidoformObservation(g.Key.Run, g.Key.FullSequence, p.Protein, p.Start, p.End, intensity, p.Previous));
        }
        counts["observations"] = observations.Count;
        counts["observations not quantified"] = observations.Count(o => double.IsNaN(o.Intensity));

        // D93 B: the engine's own cells, as the stored cells the engines read. A protein N-terminal site is one whose
        // modification sits before a peptide's first residue (mzLib takes such a site only at the protein N-terminus).
        var nterms = new HashSet<(string, int, string)>();
        foreach (var o in observations)
            foreach (var m in PtmQtlRules.Parse(o.FullSequence).Modifications.Where(m => m.Position == 0))
                nterms.Add((o.ProteinAccession, o.StartResidue, PtmQtlCore.IdWithMotif(m.Name)));
        var cells = SiteOccupancyCalculator.Calculate(observations, PtmQtlCore.IsBiological);
        var stored = cells.Select(c =>
        {
            var idm = PtmQtlCore.IdWithMotif(c.Site.Modification);
            var state = c.State switch
            {
                OccupancyState.Quantified => "quantified",
                OccupancyState.Floor => "floor",
                OccupancyState.CountOnly => "count_only",
                OccupancyState.NotDetected => "covered_zero",
                _ => throw new RunnerException($"occupancy state {c.State} is not one ptmQtl S1 knows"),
            };
            return new StoredOccupancyCell(c.Run, c.Site.ProteinAccession, c.Site.Position, c.Site.Residue,
                nterms.Contains((c.Site.ProteinAccession, c.Site.Position, idm)) ? "protein_n_term" : "residue", idm, state,
                c.Fraction, c.ModifiedIntensity, c.CoveringIntensity, c.UnmodifiedQuantified);
        }).ToList();
        foreach (var s in stored.GroupBy(c => c.State)) counts[$"occupancy cells: {s.Key}"] = s.LongCount();

        // S2c (D60): trypsin's gate, never lifted, since the library's peptides come from searches of several releases.
        // Read over every placed entry, as S2c reads every observation.
        var evidence = placeOf.Where(kv => kv.Value is not null)
            .Select(kv => (Full: kv.Key, kv.Value!.Value.Protein, kv.Value!.Value.Start, kv.Value!.Value.End)).ToList();
        var gate = new PtmQtlRules.S2cGate(protease, "Full", null, Lifted: false, cuts);
        var excluded = PtmQtlRules.BlockedSites(evidence.Select(e => new PeptidoformObservation("any", e.Full, e.Protein, e.Start, e.End, double.NaN)), gate);

        // S2d (b): a biological modification over-represented on Cys-containing entries whose mass is a cysteine label's
        // less carbamidomethyl; its sites that a Cys-containing entry carries it on are left out. The mass is mzLib's.
        var sites = stored.Select(c => (c.Protein, c.Position, c.Modification)).ToHashSet();
        foreach (var s in PtmQtlRules.Screen(fulls.Select(f => (PtmQtlRules.Parse(f).Base, f))).Where(s => s.Flag))
        {
            if (Mods.GetModification(s.Name)?.MonoisotopicMass is not double mass)
            {
                Count(counts, $"S2d (b) flagged, no mass in mzLib (not matched): {s.Name}");
                continue;
            }
            var label = PtmQtlRules.LabelOf(mass);
            Count(counts, $"S2d (b) flagged: {s.Name} ({(label is null ? "no cysteine label's mass" : label)})");
            if (label is null) continue;
            excluded.AddRange(PtmQtlRules.CarriedSites(evidence.Where(e => PtmQtlRules.Parse(e.Full).Base.Contains('C')).Select(e => (e.Protein, e.Start, e.Full)),
                s.Name, label, sites));
        }

        // S2e: a methyl-K/R site whose entries mostly also carry a carbamyl is carbamidomethyl. No search in the library's
        // chain offers carbamidomethyl on Met, Lys and the N-terminus, so it applies. Each entry counts its passing rows.
        var rowsOf = passing.GroupBy(r => r.FullSequence, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.Ordinal);
        var methylInput = new List<(string, string, int, long)>();
        var unimodOf = new Dictionary<(string, int, string), string>();
        foreach (var e in evidence)
        {
            if (PtmQtlRules.UnimodForm(e.Full) is not { } proforma)
            {
                Count(counts, "S2e: entries with no Unimod form (not read)");
                continue;
            }
            methylInput.Add((proforma, e.Protein, e.Start, rowsOf[e.Full]));
            var byIndex = PtmQtlRules.ParseProforma(proforma).Modifications.GroupBy(m => m.Index).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single().Accession);
            foreach (var m in PtmQtlRules.Parse(e.Full).Modifications)
                if (byIndex.TryGetValue(m.Position - 1 < 0 ? -1 : m.Position - 1, out var accession))
                    unimodOf[(e.Protein, e.Start + Math.Max(m.Position, 1) - 1, PtmQtlCore.IdWithMotif(m.Name))] = accession;
        }
        var methylSites = PtmQtlRules.MethylSites(methylInput);
        counts["S2e methyl-K/R sites"] = methylSites.Count;
        counts["S2e methyl-K/R sites carbamyl-carried"] = methylSites.Count(s => s.Share >= PtmQtlRules.S2eShare);
        excluded.AddRange(PtmQtlRules.CarbamylSites(methylSites, stored.Select(c => (c.Protein, c.Position, c.Residue, c.Modification))
            .Distinct().Where(c => unimodOf.ContainsKey((c.Protein, c.Position, c.Modification)))
            .Select(c => (c.Protein, c.Position, c.Residue, c.Modification, unimodOf[(c.Protein, c.Position, c.Modification)]))));
        foreach (var r in excluded.GroupBy(e => e.Rule)) counts[$"{r.Key} sites"] = r.LongCount();

        var runToSample = depth.Keys.ToDictionary(r => r, r => r, StringComparer.Ordinal);
        var dataset = new PtmQtlDataset(datasetId, species, observations, stored, runToSample, new Dictionary<string, string>(), Enriched: false)
        {
            IdentificationFilter = Filter,
            TargetPsms = depth,
            SearchEngineVersion = engineVersion,
            Excluded = excluded,
        };
        return (dataset, counts);
    }
}
