namespace MineraScope.Tests
{
    // 261202Codex: Y / XY の並びの違い、従来の1列形式、破損入力を実際の読込経路で確認する。
    internal static class EmsaSpectrumTests
    {
        public static void Run()
        {
            using var fixture = new TestFixture();
            string y = Path.Combine(fixture.Root, "y.emsa");
            string xy = Path.Combine(fixture.Root, "xy.emsa");
            string legacy = Path.Combine(fixture.Root, "legacy.msa");
            File.WriteAllLines(y, ["#datatype : Y", "#NPOINTS: 3.", "#NCOLUMNS: 2.", "#XPERCHAN: 5", "#OFFSET: -1",
                "#SPECTRUM : DATA BEGINS HERE", "2.0, 0.0,", "8E0,", "#ENDOFDATA:"]);
            File.WriteAllLines(xy, ["#DATATYPE: XY", "#NPOINTS: 3", "#NCOLUMNS: 2", "#XPERCHAN: 100", "#OFFSET: 100",
                "#SPECTRUM:", "-1.0,2.0, 4.0,0.0,", "10.0,8E0", "#ENDOFDATA:"]);
            File.WriteAllLines(legacy, ["2.0,", "0.0", "8.0,"]);

            foreach (string path in new[] { y, xy, legacy })
                TestAssert.SequenceEqual([2f, 0f, 8f], EmsaSpectrumReader.Read<float>(path)!.Intensities,
                    "Y, XY and legacy inputs keep the same intensities in file order.");

            var plottedY = EmsaSpectrumReader.Read<double>(y, includeAxis: true)!;
            var plottedXy = EmsaSpectrumReader.Read<double>(xy, includeAxis: true)!;
            TestAssert.SequenceEqual([-1d, 4d, 9d], Enumerable.Range(0, 3).Select(plottedY.CoordinateAt), "Y uses the header axis.");
            TestAssert.SequenceEqual([-1d, 4d, 10d], Enumerable.Range(0, 3).Select(plottedXy.CoordinateAt), "XY uses the actual X values.");
            TestAssert.SequenceEqual([2d, 0d, 8d], plottedXy.Intensities, "The plot keeps all pairs in file order.");

            string invalid = Path.Combine(fixture.Root, "invalid.emsa");
            foreach (string[] lines in new string[][]
            {
                ["#SPECTRUM:", "10,25", "#ENDOFDATA:"],
                ["#DATATYPE: XY", "#SPECTRUM:", "10,25, 20", "#ENDOFDATA:"],
                ["#DATATYPE: Y", "#NCOLUMNS: 1", "#SPECTRUM:", "10,25", "#ENDOFDATA:"],
                ["#DATATYPE: Y", "#SPECTRUM:", "25", "invalid", "#ENDOFDATA:"],
                ["#DATATYPE: Y", "#SPECTRUM:", "25"]
            })
            {
                File.WriteAllLines(invalid, lines);
                TestAssert.True(EmsaSpectrumReader.Read<float>(invalid) is null, "Ambiguous or corrupt data cannot produce a partial spectrum.");
            }

            VerifyBatchInput(fixture.Root);
        }

        // 261203Codex: ドロップ対象の判定と、その後のファイルごとの結果表示を検証する。
        private static void VerifyBatchInput(string root)
        {
            int pointCount = SpectrumDataLoader.SpectrumLength;
            string source = Path.Combine(root, "measured");
            Directory.CreateDirectory(source);
            string spectrum = Path.Combine(source, "spectrum.txt");
            using (var writer = File.CreateText(spectrum))
            {
                writer.WriteLine("#FORMAT : EMSA/MAS Spectral Data File");
                writer.WriteLine("#DATATYPE: XY");
                writer.WriteLine("#NCOLUMNS: 2");
                writer.WriteLine("#SPECTRUM:");
                for (int channel = 0; channel < pointCount; channel += 2)
                    writer.WriteLine(FormattableString.Invariant($"{channel * 5},2, {(channel + 1) * 5},8"));
                writer.WriteLine("#ENDOFDATA:");
            }

            string notes = Path.Combine(source, "notes.txt");
            File.WriteAllLines(notes, Enumerable.Repeat("1", pointCount));
            TestAssert.SequenceEqual([spectrum], SpectrumFileCollector.Collect([source]), "A readable non-EMSA TXT is ignored.");
            TestAssert.True(SpectrumDataLoader.LoadNormalizedSpectrum(notes) is null, "The reader checks the TXT header even when called directly.");
            var predictionInput = SpectrumDataLoader.LoadNormalizedSpectrum(spectrum);
            TestAssert.True(predictionInput is not null && predictionInput.Length == pointCount, "The full packed XY file reaches prediction.");
            TestAssert.Equal(0.25f, predictionInput![0], "X does not enter the prediction input.");
            TestAssert.Equal(1f, predictionInput[1], "Prediction normalizes all intensities in file order.");

            string zero = Path.Combine(source, "zero.msa");
            File.WriteAllLines(zero, Enumerable.Repeat("0", pointCount));
            string model = Path.Combine(root, "Quartz_Regression");
            Directory.CreateDirectory(model);
            File.WriteAllText(Path.Combine(model, ModelArtifactPaths.ModelTypeFileName), "regression");
            using (File.Open(spectrum, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var drop = SpectrumFileCollector.Collect([source]);
                TestAssert.True(drop.Contains(spectrum) && drop.Contains(zero) && drop.Length == 2,
                    "A locked TXT remains in the list alongside readable spectra.");
                var batch = new SpectrumBatchPredictionWorkflow(AppContext.BaseDirectory, _ => { })
                    .RunAsync(model, "Quartz", [spectrum, zero]).GetAwaiter().GetResult();
                TestAssert.Equal(2, batch.Items.Count, "An input read error must not abort the remaining files.");
                TestAssert.True(batch.Items[0].Error?.Contains(spectrum, StringComparison.Ordinal) == true,
                    "The batch result identifies the locked input.");
                TestAssert.True(batch.Items[1].FilePath == zero && batch.Items[1].Error?.Contains("信号がありません", StringComparison.Ordinal) == true,
                    "The next input is processed even when the first file cannot be opened.");
            }
        }
    }
}
