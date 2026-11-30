using PXReprise.Bundle;
using PXReprise.Runner;
using Row = PXReprise.Runner.PtmQtlDia.PrecursorRow;

namespace PXReprise.Data.Tests;

/// <summary>ptmQtl's DIA trial (D93 route B, G70): DIA precursor rows read as ptmQtl observations, with occupancy from
/// the engine itself.</summary>
public class PtmQtlDiaTests
{
    private const string PhS = "Common Biological:Phosphorylation on S", PhT = "Common Biological:Phosphorylation on T";

    // P1 = M K A A S P E P T I D E K L L L R: AASPEPTIDEK is residues 3-13, its S residue 5.
    // P2 = M R G G T V Q W Y S K N N N R: GGTVQWYSK is residues 3-11, its T residue 5.
    // P3 holds WWWK twice; P4 = M K S A S S P E K R: SASSPEK is residues 3-9.
    private static readonly Dictionary<string, string> Proteins = new(StringComparer.Ordinal)
    {
        ["P1"] = "MKAASPEPTIDEKLLLR", ["P2"] = "MRGGTVQWYSKNNNR", ["P3"] = "MKWWWKWWWK", ["P4"] = "MKSASSPEKR",
    };

    private const string A0 = "AASPEPTIDEK", A1 = "AAS[" + PhS + "]PEPTIDEK", B0 = "GGTVQWYSK", B1 = "GGT[" + PhT + "]VQWYSK";

    private static Row R(string run, string full, string protein, double? quantity, int charge = 2, string label = "T",
        double runQ = 0.001, double globalQ = 0.001) =>
        new($"{run}.raw", full, PtmQtlRules.Parse(full).Base, charge, protein, label, runQ, globalQ, quantity, null);

    private static (PtmQtlDataset Dataset, Dictionary<string, long> Counts) Read(IEnumerable<Row> rows,
        Dictionary<string, PtmQtlDia.AmbiguityCounts>? ambiguity = null, LibraryLocalization rule = LibraryLocalization.Unchecked,
        IReadOnlyDictionary<string, string>? proteins = null) =>
        PtmQtlDia.Read("DIA1", "Homo sapiens", rows.ToList(), proteins ?? Proteins, ambiguity, rule, "1.1.16");

    [Test]
    public void S2dBLeavesOutAnUndeclaredLabelsSitesOnCysContainingEntries()
    {
        // Crotonyl-K is NEM less carbamidomethyl (S2d): over-represented on Cys-containing entries, its sites go.
        const string Crot = "[Common Biological:Crotonylation on K]";
        var cys = "ADEFHILNQS".Select(x => $"PCK{x}R").ToList();
        var plain = Enumerable.Range(0, 30).Select(i => $"W{(char)('A' + i % 26)}{(char)('A' + i / 26)}WR").ToList();
        var proteins = new Dictionary<string, string>(StringComparer.Ordinal) { ["P5"] = "M" + string.Concat(cys) + string.Concat(plain) };
        var rows = cys.SelectMany(b => new[] { R("r1", b, "P5", 100), R("r1", b.Insert(3, Crot), "P5", 10) })
            .Concat(plain.Select(b => R("r1", b, "P5", 100))).ToList();
        var (data, counts) = Read(rows, proteins: proteins);

        Assert.That(counts.Keys, Has.Some.StartsWith("S2d (b) flagged: Common Biological:Crotonylation on K (NEM"));
        Assert.That(data.Excluded.Where(e => e.Rule == PtmQtlRules.S2dB).Select(e => (e.Position, e.Modification)),
            Is.EquivalentTo(Enumerable.Range(0, 10).Select(i => (2 + 5 * i + 2, (string?)"Crotonylation on K")))); // the K is each peptide's third residue
    }

    [Test]
    public void S2eLeavesOutAMethylSiteWhoseEntriesMostlyCarryACarbamyl()
    {
        // P6 = M K G K L K E R: GKLKER is residues 3-8, its first K residue 4.
        const string Me = "[Common Biological:Methylation on K]", Cb = "[Common Artifact:Carbamyl on K]";
        var proteins = new Dictionary<string, string>(StringComparer.Ordinal) { ["P6"] = "MKGKLKER" };
        var rows = new List<Row>();
        foreach (var run in new[] { "r1", "r2", "r3" })
            rows.AddRange([R(run, "GKLKER", "P6", 100), R(run, $"GK{Me}LK{Cb}ER", "P6", 10)]);
        rows.Add(R("r1", $"GK{Me}LKER", "P6", 10));
        var (data, counts) = Read(rows, proteins: proteins);

        // Three of the four rows placing the methyl also carry a carbamyl.
        Assert.That(counts["S2e methyl-K/R sites carbamyl-carried"], Is.EqualTo(1));
        Assert.That(data.Excluded.Where(e => e.Rule == PtmQtlRules.S2e).Select(e => (e.Protein, e.Position, e.Modification)),
            Is.EqualTo(new[] { ("P6", 4, (string?)"Methylation on K") }));
        Assert.That(data.Excluded.Single(e => e.Rule == PtmQtlRules.S2e).Reason, Does.Contain("75 % of 4"));
    }

    private static PtmQtlDia.AmbiguityCounts Levels(long l1 = 0, long l2A = 0, long l3 = 0, long l2B = 0) =>
        new(new Dictionary<string, long>(StringComparer.Ordinal) { ["1"] = l1, ["2A"] = l2A, ["2B"] = l2B, ["3"] = l3 });

    [Test]
    public void ChargesAreSummedAndOnlyPassingTargetRowsEnterOrCountTowardDepth()
    {
        var (data, counts) = Read([
            R("r1", A0, "P1", 100, charge: 2), R("r1", A0, "P1", 50, charge: 3),
            R("r1", A0, "P1", 999, charge: 4, runQ: 0.02),
            R("r1", B0, "P2", 70, label: "D"),
            R("r2", A0, "P1", null),
        ]);

        Assert.That(data.Observations.Select(o => (o.Run, o.FullSequence, o.StartResidue, o.EndResidue)),
            Is.EquivalentTo(new[] { ("r1", A0, 3, 13), ("r2", A0, 3, 13) }));
        Assert.That(data.Observations.Single(o => o.Run == "r1").Intensity, Is.EqualTo(150));
        // A row without a quantity is identified, not quantified.
        Assert.That(double.IsNaN(data.Observations.Single(o => o.Run == "r2").Intensity), Is.True);
        Assert.That(data.TargetPsms, Is.EquivalentTo(new Dictionary<string, long> { ["r1"] = 2, ["r2"] = 1 }));
        Assert.That(counts["rows left out: run or global q-value above 0.01"], Is.EqualTo(1));
        Assert.That(counts["rows left out: label D"], Is.EqualTo(1));
        Assert.That(data.IdentificationFilter, Is.EqualTo(PtmQtlDia.Filter));
    }

    [Test]
    public void SharedRepeatedAndUnknownPeptidesAreLeftOutButCountTowardDepth()
    {
        var (data, counts) = Read([
            R("r1", A0, "P1|P9", 10),
            R("r1", "WWWK", "P3", 10),
            R("r1", B0, "P8", 10),
            R("r1", "QQQQ", "P1", 10),
        ]);

        Assert.That(data.Observations, Is.Empty);
        Assert.That(data.TargetPsms["r1"], Is.EqualTo(4));
        Assert.That(counts["entries left out: several protein accessions"], Is.EqualTo(1));
        Assert.That(counts["entries left out: base sequence twice in its protein"], Is.EqualTo(1));
        Assert.That(counts["entries left out: accession not in the search's databases"], Is.EqualTo(1));
        Assert.That(counts["entries left out: base sequence not in its protein"], Is.EqualTo(1));
    }

    [TestCase(LibraryLocalization.Strict, new[] { A0, A1 })]
    [TestCase(LibraryLocalization.Loose, new[] { A0, A1, B1 })]
    public void TheLocalizationRuleReadsTheLibrarysDdaLevels(LibraryLocalization rule, string[] kept)
    {
        const string D1 = "S[" + PhS + "]ASSPEK";
        var ambiguity = new Dictionary<string, PtmQtlDia.AmbiguityCounts>(StringComparer.Ordinal)
        {
            [A1] = Levels(l1: 5, l2B: 2), // only the modification's identity was ever in doubt: admitted by both rules
            [B1] = Levels(l1: 5, l3: 1),  // levels 3-5: the strict rule leaves it out
            [D1] = Levels(l1: 5, l2A: 1), // its position was in doubt: left out by both
        };
        var (data, counts) = Read([R("r1", A0, "P1", 10), R("r1", A1, "P1", 10), R("r1", B1, "P2", 10), R("r1", D1, "P4", 10)], ambiguity, rule);

        Assert.That(data.Observations.Select(o => o.FullSequence), Is.EquivalentTo(kept));
        Assert.That(counts[$"entries left out: the {rule.ToString().ToLowerInvariant()} localization rule"], Is.EqualTo(rule == LibraryLocalization.Strict ? 2 : 1));
    }

    [Test]
    public void AnEntryTheAmbiguityCountsDoNotListHasNoEvidence()
    {
        var ambiguity = new Dictionary<string, PtmQtlDia.AmbiguityCounts>(StringComparer.Ordinal) { [B1] = Levels() };
        var (data, counts) = Read([R("r1", A0, "P1", 10), R("r1", A1, "P1", 10), R("r1", B1, "P2", 10)], ambiguity, LibraryLocalization.Strict);

        // An unmodified entry needs none; a listed entry with no PSM at any level (unseen) is the same as unlisted.
        Assert.That(data.Observations.Select(o => o.FullSequence), Is.EquivalentTo(new[] { A0 }));
        Assert.That(counts["entries left out: no DDA ambiguity evidence"], Is.EqualTo(2));
        Assert.Throws<RunnerException>(() => PtmQtlDia.Read("DIA1", "Homo sapiens", [], Proteins, null, LibraryLocalization.Strict, "1.1.16"));
    }

    [Test]
    public void PositionalIsomersAreAllLeftOut()
    {
        const string S1 = "S[" + PhS + "]ASSPEK", S3 = "SAS[" + PhS + "]SPEK", S13 = "S[" + PhS + "]AS[" + PhS + "]SPEK";
        const string C1 = "AASPEPT[" + PhT + "]IDEK";
        var (data, counts) = Read([
            R("r1", "SASSPEK", "P4", 10), R("r1", S1, "P4", 10), R("r1", S3, "P4", 10), R("r1", S13, "P4", 10),
            R("r1", A0, "P1", 10), R("r1", A1, "P1", 10), R("r1", C1, "P1", 10),
        ]);

        // S1 and S3 carry one phosphorylation each at different places; S13 carries two, so it is no isomer of either.
        // A1 (on S) and C1 (on T) have different names and one formula: isomers too.
        Assert.That(counts["positional isomer groups (left out)"], Is.EqualTo(2));
        Assert.That(counts["entries left out: a positional isomer of another entry"], Is.EqualTo(4));
        Assert.That(data.Observations.Select(o => o.FullSequence), Is.EquivalentTo(new[] { "SASSPEK", S13, A0 }));
    }

    [Test]
    public void TheEnginesCellsAreQuantifiedCeilingsAndCoveredZeros()
    {
        var (data, _) = Read([
            R("r1", A0, "P1", 300), R("r1", A1, "P1", 100),
            R("r2", A0, "P1", 300),
            R("r3", A1, "P1", 100),
        ]);

        var byRun = data.Occupancy.ToDictionary(c => c.Run);
        Assert.That(byRun.Keys, Is.EquivalentTo(new[] { "r1", "r2", "r3" }));
        Assert.That(byRun.Values.Select(c => (c.Protein, c.Position, c.Residue, c.Modification, c.SiteType)).Distinct(),
            Is.EqualTo(new[] { ("P1", 5, 'S', "Phosphorylation on S", "residue") }));
        Assert.That((byRun["r1"].State, byRun["r1"].Fraction, byRun["r1"].UnmodifiedQuantified), Is.EqualTo(("quantified", 0.25, true)));
        // Only the unmodified form: a bound below (D41's NotDetected, as MetaMorpheus 1.1.13 on stores covered_zero).
        Assert.That(byRun["r2"].State, Is.EqualTo("covered_zero"));
        // Only the modified form: occupancy 1, a ceiling.
        Assert.That((byRun["r3"].State, byRun["r3"].Fraction, byRun["r3"].UnmodifiedQuantified), Is.EqualTo(("quantified", 1.0, false)));
    }

    [Test]
    public void TwoSitesThatRiseTogetherAreACoVaryingPair()
    {
        int[] fillers = [3, 7, 2, 9, 4, 8, 1, 6, 5, 10, 3, 7];
        var rows = new List<Row>();
        for (var i = 0; i < 12; i++)
        {
            var run = $"r{i:00}";
            double fa = 0.10 + 0.05 * i, fb = 0.20 + 0.04 * i;
            rows.AddRange([R(run, A0, "P1", (1 - fa) * 1000), R(run, A1, "P1", fa * 1000), R(run, B0, "P2", (1 - fb) * 1000), R(run, B1, "P2", fb * 1000)]);
            // Depth varies, unrelated to occupancy; rows that map to no protein still count toward it.
            for (var k = 0; k < fillers[i]; k++) rows.Add(R(run, $"FILLER{k}K", "P7", 10));
        }
        var (data, _) = Read(rows);
        var result = PtmQtlCore.SitePairs(data);

        var a = result.Rows.Where(r => (string?)r["result_type"] == "A").ToList();
        Assert.That(a, Has.Count.EqualTo(1));
        Assert.That(((string?)a[0]["feature_key_a"], (string?)a[0]["feature_key_b"]),
            Is.EqualTo(("P1:S5:Common Biological:Phosphorylation on S", "P2:T5:Common Biological:Phosphorylation on T")));
        Assert.That(a[0]["value"], Is.TypeOf<double>());
        Assert.That((double)a[0]["value"]!, Is.GreaterThan(0.9));
        Assert.That((double)a[0]["p"]!, Is.LessThan(0.01));
        Assert.That(result.DepthNull, Is.Not.Null);
    }

    [Test]
    public void OnlyTestedPairsAreWrittenAndTheUntestedAreCountedByReason()
    {
        // A (P1 S5) and B (P2 T5) in all 12 runs; C (P4 S5, SASSPEK is residues 3-9) in 9 of them, which is 70 % of 12
        // rounded up, so C enters, but its pairs share 9 runs, under the 10 a partial correlation needs.
        const string C0 = "SASSPEK", C1 = "SAS[" + PhS + "]SPEK";
        int[] fillers = [3, 7, 2, 9, 4, 8, 1, 6, 5, 10, 3, 7];
        var rows = new List<Row>();
        for (var i = 0; i < 12; i++)
        {
            var run = $"r{i:00}";
            double fa = 0.10 + 0.05 * i, fb = 0.20 + 0.04 * i, fc = 0.15 + 0.07 * (i % 4);
            rows.AddRange([R(run, A0, "P1", (1 - fa) * 1000), R(run, A1, "P1", fa * 1000), R(run, B0, "P2", (1 - fb) * 1000), R(run, B1, "P2", fb * 1000)]);
            if (i < 9) rows.AddRange([R(run, C0, "P4", (1 - fc) * 1000), R(run, C1, "P4", fc * 1000)]);
            for (var k = 0; k < fillers[i]; k++) rows.Add(R(run, $"FILLER{k}K", "P7", 10));
        }
        var (data, _) = Read(rows);
        var result = PtmQtlCore.SitePairs(data);
        Assert.That(result.Rows.Count(r => (string?)r["result_type"] == "A"), Is.EqualTo(3));

        var (tested, untested) = PtmQtlDia.TestedPairs(result);

        Assert.That(tested, Has.Count.EqualTo(1));
        Assert.That(((string?)tested[0]["feature_key_a"], (string?)tested[0]["feature_key_b"]),
            Is.EqualTo(("P1:S5:Common Biological:Phosphorylation on S", "P2:T5:Common Biological:Phosphorylation on T")));
        Assert.That(untested, Is.EqualTo(new Dictionary<string, long> { ["type A untested, different proteins: fewer than 10 shared runs"] = 2 }));
        // The untested pairs never entered the q-value: with them counted, q would be 3 p.
        var (p, q) = ((double)tested[0]["p"]!, (double)tested[0]["q"]!);
        Assert.That(double.IsFinite(p) && double.IsFinite(q), Is.True);
        Assert.That(q, Is.EqualTo(p));
    }

    [Test]
    public void AFileWithNoQuantityStatesReadsABlankQuantityAsNotLooked()
    {
        var (data, counts) = Read([R("r1", A0, "P1", 300), R("r1", A1, "P1", null), R("r2", A0, "P1", null)]);

        Assert.That(counts["precursor rows with a blank quantity, read as NotLooked (the file carries no quantity states, DEF-DIA-KIND)"], Is.EqualTo(2));
        // Identified, not quantified: the modified form beside a quantified covering form is a floor, never a zero.
        Assert.That(data.Occupancy.Single(c => c.Run == "r1").State, Is.EqualTo("floor"));
    }

    [Test]
    public void AFileWithQuantityStatesNeedsAStateOnEveryBlankQuantity()
    {
        var (_, counts) = Read([R("r1", A0, "P1", 300) with { Kind = MassSpectrometry.PrecursorQuantityKind.Value },
            R("r1", A1, "P1", null) with { Kind = MassSpectrometry.PrecursorQuantityKind.NotLooked }]);
        Assert.That(counts.Keys, Has.None.Contains("NotLooked"));

        Assert.That(() => Read([R("r1", A0, "P1", 300) with { Kind = MassSpectrometry.PrecursorQuantityKind.Value }, R("r1", A1, "P1", null)]),
            Throws.TypeOf<RunnerException>().With.Message.Contains("a blank quantity and a blank state"));
    }

    [TestCase(0.0, null, "not finite and above 0")]
    [TestCase(double.NaN, null, "not finite and above 0")]
    [TestCase(-5.0, MassSpectrometry.PrecursorQuantityKind.Value, "not finite and above 0")]
    [TestCase(40.0, MassSpectrometry.PrecursorQuantityKind.BelowFloor, "with state BelowFloor")]
    [TestCase(40.0, MassSpectrometry.PrecursorQuantityKind.NotLooked, "with state NotLooked")]
    public void AQuantityMustBeAValue(double quantity, MassSpectrometry.PrecursorQuantityKind? kind, string message)
    {
        Assert.That(() => Read([R("r1", A0, "P1", 300), R("r1", A1, "P1", quantity) with { Kind = kind }]),
            Throws.TypeOf<RunnerException>().With.Message.Contains(message));
    }

    [Test]
    public void TestedPairsRefusesRowsThatDoNotMatchThePairs()
    {
        var result = new SitePairsResult([new PXReprise.Bundle.Row()], [], new Dictionary<string, long>());
        Assert.That(() => PtmQtlDia.TestedPairs(result), Throws.TypeOf<RunnerException>());
    }

    [Test]
    public void TheFilesAreReadThroughMzLibsReaderAndTheSearchsOwnRecord()
    {
        var dir = Directory.CreateTempSubdirectory("ptmqtl-dia-");
        try
        {
            var precursors = Path.Combine(dir.FullName, "AllDiaPrecursors.tsv");
            File.WriteAllLines(precursors, [
                "# contaminants: not assessed",
                "File Name\tFull Sequence\tBase Sequence\tPrecursor Charge\tPrecursor MZ\tProtein Accession\tDecoy/Contaminant/Target\tScore\tQValue_Precursor_Run\tQValue_Precursor_Global\tLibraryIrt\tApexIrt\tApexRtMin\tApexScanNumber\tPrecursor Quantity",
                $"run_1.raw\t{A1}\tAASPEPTIDEK\t2\t600.5\tP1\tT\t0.9\t0.001\t0.002\t10\t10.5\t20.1\t512\t1234.5",
            ]);
            var row = PtmQtlDia.ReadPrecursors(precursors).Single();
            Assert.That((row.FileName, row.FullSequence, row.Charge, row.ProteinAccession, row.Label, row.RunQValue, row.GlobalQValue, row.Quantity),
                Is.EqualTo(("run_1.raw", A1, 2, "P1", "T", 0.001, 0.002, (double?)1234.5)));
            Assert.That(PtmQtlDia.RunOf(row.FileName), Is.EqualTo("run_1"));

            var ambiguity = Path.Combine(dir.FullName, "ambiguity.tsv");
            File.WriteAllLines(ambiguity, [
                "﻿full_sequence\tlevel_1\tlevel_2A\tlevel_2B\tlevel_2C\tlevel_2D\tlevel_3\tlevel_4\tlevel_5\tlevel_1_only",
                $"{A1}\t4\t1\t0\t0\t0\t0\t0\t0\tno",
            ]);
            var counts = PtmQtlDia.ReadAmbiguity(ambiguity)[A1];
            Assert.That((counts.ByLevel["1"], counts.ByLevel["2A"], counts.Admits(LibraryLocalization.Loose)), Is.EqualTo((4L, 1L, false)));

            var fasta = Path.Combine(dir.FullName, "db.fasta");
            File.WriteAllLines(fasta, [">sp|P1|ONE_HUMAN One", Proteins["P1"]]);
            var results = Path.Combine(dir.FullName, "results.txt");
            File.WriteAllLines(results, ["MetaMorpheus: version 1.1.16", "Databases loaded:", $"\t\tPath: {fasta}"]);
            Assert.That(PtmQtlDia.EngineVersion(results), Is.EqualTo("1.1.16"));
            Assert.That(PtmQtlDia.Databases(results), Is.EqualTo(new[] { fasta }));
            Assert.That(PtmQtlDia.ReadProteins(PtmQtlDia.Databases(results), out var conflicting), Is.EquivalentTo(new Dictionary<string, string> { ["P1"] = Proteins["P1"] }));
            Assert.That(conflicting, Is.Empty);

            // An accession two databases give different sequences (a keratin in the human and contaminant databases) has none.
            var contaminants = Path.Combine(dir.FullName, "contaminants.fasta");
            File.WriteAllLines(contaminants, [">sp|P1|ONE_CONT One", "MKWWWK", ">sp|P2|TWO_HUMAN Two", Proteins["P2"]]);
            Assert.That(PtmQtlDia.ReadProteins([fasta, contaminants], out conflicting).Keys, Is.EquivalentTo(new[] { "P2" }));
            Assert.That(conflicting, Is.EquivalentTo(new[] { "P1" }));
            var (twoSequences, leftOut) = PtmQtlDia.Read("DIA1", "Homo sapiens", [R("r1", A0, "P1", 10)], new Dictionary<string, string>(), null,
                LibraryLocalization.Unchecked, "1.1.16", conflicting: conflicting);
            Assert.That(twoSequences.Observations, Is.Empty);
            Assert.That(leftOut["entries left out: accession with two sequences in the search's databases"], Is.EqualTo(1));

            File.WriteAllLines(results, ["MetaMorpheus: version Not a release version."]);
            Assert.That(PtmQtlDia.EngineVersion(results), Is.Null);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
