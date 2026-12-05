namespace MineraScope.Tests
{
    // 261205Codex: 実際のCSV出力と見出しなしチャネルCSVを、通常分析の入口で確認する。
    internal static class SpectrumCsvTests
    {
        public static void Run()
        {
            using var fixture = new TestFixture();
            string source = Directory.CreateDirectory(Path.Combine(fixture.Root, "measured")).FullName;
            string channelCsv = Path.Combine(source, "channels.CSV");
            string exported = Path.Combine(source, "point.csv");
            string map = Path.Combine(source, "map.csv");
            string report = Path.Combine(source, "results.csv");
            File.WriteAllLines(channelCsv, ["1, 2", "2, 0", "3, 8"]);
            File.WriteAllLines(report, ["RelativePath,PredictedMineral,Confidence", "sample.msa,Quartz,0.8"]);
            SpectrumCsvExporter.Write(exported, "Energy (eV)", [(-1d, 2d), (4d, 0d), (9d, 8d)]);
            var pixel = new PtsPixelSpectrum(0, 0, 3, 0, 0.005, [2, 0, 8], 0, 0, 0, 0, 1);
            SpectrumCsvExporter.WriteDisplayedSpectrum(map, new(pixel, "test.pts", null, "test", false, false, null));

            string[] spectra = [channelCsv, map, exported];
            // 261205Codex: 読み取り共有された集計CSVは書き込み中でも通常分析から除外する。
            using (File.Open(report, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                TestAssert.SequenceEqual(spectra, SpectrumFileCollector.Collect([source]).Order(StringComparer.OrdinalIgnoreCase),
                    "Only supported spectra are collected from the dropped folder.");
            foreach (string path in spectra)
            {
                var normalized = SpectrumDataLoader.LoadNormalizedSpectrum(path, SpectrumPreprocessing.None, out bool hasSignal, 3);
                TestAssert.True(hasSignal && normalized is not null, "The file must reach the usual prediction input.");
                TestAssert.SequenceEqual([0.25f, 0f, 1f], normalized!, "CSV intensities retain file order and share normalization.");
            }

            TestAssert.True(SpectrumCsvReader.Read<double>(channelCsv, includeAxis: true)!.EnergiesEv is null,
                "A headerless channel CSV has no explicit energy axis.");
            TestAssert.SequenceEqual([-1d, 4d, 9d], SpectrumCsvReader.Read<double>(exported, includeAxis: true)!.EnergiesEv!,
                "The point spectrum retains the exported eV axis.");
            TestAssert.SequenceEqual([0d, 5d, 10d], SpectrumCsvReader.Read<double>(map, includeAxis: true)!.EnergiesEv!,
                "The map spectrum's keV axis is displayed in eV.");

            string model = Path.Combine(fixture.Root, "Quartz_Regression");
            var detector = fixture.Request.SemEdxCondition.GetDetectorProfile();
            detector.ChannelCount = 4;
            detector.WriteToModelFolder(model);
            File.WriteAllText(Path.Combine(model, ModelArtifactPaths.ModelTypeFileName), "regression");
            var batch = new SpectrumBatchPredictionWorkflow(AppContext.BaseDirectory, _ => { })
                .RunAsync(model, "test", spectra).GetAwaiter().GetResult();
            TestAssert.True(batch.Items.All(item => item.Error is string error
                && error.Contains("3 点", StringComparison.Ordinal) && error.Contains("4 点", StringComparison.Ordinal)),
                "Normal analysis reports actual and expected point counts before prediction for each format.");

            File.WriteAllLines(channelCsv, ["1, 2", "3, 8"]);
            TestAssert.True(SpectrumCsvReader.Read<float>(channelCsv) is null, "Missing channel rows are not filled.");
            File.WriteAllLines(exported, ["Energy (eV),Counts", "0,2", "5,NaN"]);
            TestAssert.True(SpectrumCsvReader.Read<float>(exported) is null, "A nonfinite count is rejected.");
            File.WriteAllLines(map, File.ReadLines(map).SkipLast(1).ToArray());
            TestAssert.True(SpectrumCsvReader.Read<float>(map) is null, "A truncated framed export is rejected.");
        }
    }
}
