namespace MineraScope.Tests
{
    // 261202Codex: 2048以外の軸を設定の登録から生成物・学習成果物まで追跡する。
    internal static class DetectorAxisTests
    {
        private static readonly SpectrumAxis TestAxis = new(4096, -1, 5);

        internal static void Run()
        {
            using var fixture = new TestFixture();
            var request = WithDetectorAxis(fixture.Request);
            var detector = request.SemEdxCondition.GetDetectorProfile();
            var plan = fixture.Workflow.CreateMissingSimulationPlan(request, out _);
            var job = plan.Batches[0].Jobs[0];
            string script = new SimulationScriptGenerator().Generate(job.Property);
            TestAssert.True(script.Contains("createSDDDetector(4096, 5, -1,", StringComparison.Ordinal),
                "The generated script forwards the detector channel count, gain and offset to DTSA-II.");

            var reservation = job.Reservations[0];
            string spectrum = Path.Combine(reservation.PoolFolder, reservation.FileName);
            fixture.WriteValidSpectrum(spectrum, reservation.SemEdxCondition);
            TestAssert.True(!EmsaSpectrumIntegrityValidator.TryValidate(spectrum, fixture.Request.SemEdxCondition, out _),
                "A 4096-channel spectrum cannot belong to a 2048-channel pool.");

            TestAssert.Equal(71, SpectrumPreprocessing.ForTraining(TestAxis).MaskChannelCount,
                "The 350 eV low-energy mask ends at channel 70 on the test axis.");

            // 261205Codex: 付随ファイルのない旧モデルを、入れ替えで一時的に存在しないモデルと区別する。
            string legacyModelFolder = Directory.CreateDirectory(Path.Combine(fixture.Root, "legacy-model")).FullName;
            TestAssert.Equal(SpectrumAxis.Default, DetectorProfile.LoadModelAxis(legacyModelFolder),
                "A legacy model uses the historical axis.");

            // 261205Codex: 旧モデルの退避から新モデルの配置まで、2048点の既定軸を返さないことを確認する。
            string modelFolder = Path.Combine(fixture.Root, "axis-model");
            detector.WriteToModelFolder(modelFolder);
            TestAssert.Equal(TestAxis, DetectorProfile.LoadModelAxis(modelFolder),
                "The saved model preserves the complete detector axis.");

            string replacementFolder = Path.Combine(fixture.Root, "axis-replacement");
            detector.ChannelCount = SpectrumAxis.Default.ChannelCount;
            detector.WriteToModelFolder(replacementFolder);
            Directory.Move(modelFolder, Path.Combine(fixture.Root, "axis-previous"));
            TestAssert.Throws<InvalidDataException>(() => DetectorProfile.LoadModelAxis(modelFolder),
                "A model folder temporarily absent during replacement has no usable axis.");
            Directory.Move(replacementFolder, modelFolder);
            TestAssert.Equal(detector.GetSpectrumAxis(), DetectorProfile.LoadModelAxis(modelFolder),
                "The new detector axis is available after the model folder is replaced.");
        }

        internal static void RunNativeSmoke()
        {
            var database = new MineralDatabaseRepository(AppContext.BaseDirectory).Load();
            var solutions = new[] { "Olivine", "Pyroxene" }.Select(name => database.Single(solution => solution.Name == name)).ToArray();
            using var fixture = new TestFixture(new SpectrumTimeSchedule(16, [new(10, 1)]), solutions);
            var request = WithDetectorAxis(fixture.Request) with
            {
                ModelName = "M",
                Paths = fixture.Request.Paths with { DtsaFolder = DtsaInstallation.ResolveFolder(null) }
            };
            string? installationError = DtsaInstallation.GetValidationError(request.Paths.DtsaFolder);
            if (installationError is not null)
                throw new InvalidOperationException(installationError);

            var generationPlan = fixture.Workflow.CreateMissingSimulationPlan(request, out _);
            var results = new SimulationExecutionService(new SimulationScriptGenerator()).RunAsync(generationPlan, null, default,
                (_, completed) =>
                {
                    fixture.Workflow.ApplySimulationResults(completed);
                    return Task.CompletedTask;
                }).GetAwaiter().GetResult();
            foreach (var result in results)
                TestAssert.True(result.ExitCode == 0 && result.ExceptionMessage is null,
                    $"DTSA-II generation failed: {result.ExceptionMessage}\n{result.StandardError}");
            var pools = fixture.Workflow.CreateTrainingPools(request, out var shortages);
            TestAssert.Equal(0, shortages.Count, "All actual DTSA-II files must pass the pool validator.");
            TestAssert.Equal(32, pools.Sum(pool => pool.Samples.Count), "Both minerals supply all planned samples.");

            var training = new ModelTrainingWorkflow(new DeepLearning(Console.WriteLine), Console.WriteLine);
            var trainingPlan = training.CreatePlan(request, pools, softmaxOcnSeed: 42);
            var trained = training.RunAsync(trainingPlan).GetAwaiter().GetResult();
            TestAssert.Equal(ModelTrainingStatus.Promoted, trained.Status, trained.FailureReason ?? "A model must be saved.");
            string model = trainingPlan.ModelOutputFolder;
            string classification = ModelArtifactPaths.GetClassificationFolder(model);
            TestAssert.Equal(TestAxis, DetectorProfile.LoadModelAxis(classification), "The saved classifier must have the generated axis.");
            TestAssert.True(File.Exists(Path.Combine(classification, SoftmaxOcnHeadArtifact.FileName)),
                trained.CompletionMessage ?? "The OCN detector must be saved.");

            var prediction = new SpectrumBatchPredictionWorkflow(AppContext.BaseDirectory, Console.WriteLine);
            var files = pools.Select(pool => pool.Samples[0].FilePath).ToArray();
            var classified = prediction.RunAsync(model, "M", files).GetAwaiter().GetResult();
            TestAssert.True(classified.Items.All(item => item.IsSuccess), "The saved model must classify generated 4096-channel EMSA files.");
            string regression = Path.Combine(model, ModelArtifactPaths.GetRegressionFolderName(pools[0].MineralName));
            TestAssert.Equal(TestAxis, DetectorProfile.LoadModelAxis(regression), "A quantification model shares the saved axis.");
            var quantified = prediction.RunAsync(regression, "M", [files[0]]).GetAwaiter().GetResult();
            TestAssert.True(quantified.Items.Single().IsSuccess, "The saved quantification model must accept its generated spectrum.");
        }

        private static ModelCreationRequest WithDetectorAxis(ModelCreationRequest request)
        {
            var detector = request.SemEdxCondition.GetDetectorProfile();
            detector.Name = "SDD-4096";
            detector.ChannelCount = TestAxis.ChannelCount;
            detector.ChannelWidth = TestAxis.ChannelWidth;
            detector.ZeroOffset = TestAxis.ZeroOffset;
            return request with { SemEdxCondition = request.SemEdxCondition with { DetectorName = detector.Name, DetectorProfile = detector } };
        }
    }
}
