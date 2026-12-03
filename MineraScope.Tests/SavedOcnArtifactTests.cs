using System.Text.Json;
namespace MineraScope.Tests
{
    // 261001Codex: Seedや独立OCNのワークフローを使わず、保存した通常機能のheadを検証する。
    internal static class SavedOcnArtifactTests
    {
        internal static void Run()
        {
            var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            using var fixture = new TestFixture();
            foreach (int count in Enumerable.Range(2, 7))
            {
                int hidden = count >= 7 ? 3 : count / 2;
                TestAssert.Equal(count >= 7 ? 3 : count / 2, hidden, "Large sets keep three hidden classes.");
                int width = Math.Min(3, count - hidden);
                // 261203Codex: v2の保存契約はTensorFlowを初期化せず検証する。
                float[] weights = Enumerable.Range(0, SoftmaxOcnHead.GetWeightCount(width)).Select(index => index * .001f).ToArray();
                string model = Path.Combine(fixture.Root, "model" + count);
                string classification = ModelArtifactPaths.GetClassificationFolder(model);
                Directory.CreateDirectory(classification);
                string[] names = Enumerable.Range(0, count).Select(index => "Mineral" + index).ToArray();
                File.WriteAllText(Path.Combine(classification, ModelArtifactPaths.LabelEncoderFileName),
                    JsonSerializer.Serialize(names.Select((name, index) => (name, index)).ToDictionary(item => item.name, item => item.index)));
                File.WriteAllText(Path.Combine(classification, MineralUnknownDetector.FileName), "synthetic detector");
                File.WriteAllText(Path.Combine(classification, "saved_model.pb"), "synthetic classifier");
                var spec = new TensorFlowOcnTrainingSpec(2, 1, 2);
                SoftmaxOcnHeadArtifact.Save(model, names, weights, 42, 1, .5, "product test", width,
                    SoftmaxOcnHead.DropoutRate, 20261153, spec);
                var artifact = SoftmaxOcnHeadArtifact.Load(model);
                TestAssert.Equal(2, artifact.SchemaVersion, "The private and public artifact formats agree.");
                TestAssert.Equal(spec, artifact.TensorFlowTraining!, "TensorFlow training metadata round-trips.");
                TestAssert.SequenceEqual(weights, artifact.Weights, "The saved weights retain the same layout.");
                string artifactPath = Path.Combine(classification, SoftmaxOcnHeadArtifact.FileName);
                File.WriteAllText(artifactPath, JsonSerializer.Serialize(artifact with { InputCount = 0 }, jsonOptions));
                TestAssert.Throws<InvalidDataException>(() => SoftmaxOcnHeadArtifact.Load(model), "Malformed widths are rejected.");
                File.WriteAllText(artifactPath, JsonSerializer.Serialize(artifact, jsonOptions));
                // 261109Codex: 撤去した規格化headをRawとして誤読せず拒否し、Raw保存物の互換性を維持する。
                File.WriteAllText(artifactPath, JsonSerializer.Serialize(artifact with { Input = "Normalized" }, jsonOptions));
                TestAssert.Throws<InvalidDataException>(() => SoftmaxOcnHeadArtifact.Load(model), "Unsupported head input is rejected.");
                File.WriteAllText(artifactPath, JsonSerializer.Serialize(artifact, jsonOptions));
                File.WriteAllText(artifactPath, JsonSerializer.Serialize(artifact with { SchemaVersion = 1 }, jsonOptions));
                TestAssert.Throws<InvalidDataException>(() => SoftmaxOcnHeadArtifact.Load(model), "Unsupported v1 heads fail visibly.");
                File.WriteAllText(artifactPath, JsonSerializer.Serialize(artifact with { TensorFlowTraining = null }, jsonOptions));
                TestAssert.Throws<InvalidDataException>(() => SoftmaxOcnHeadArtifact.Load(model), "TensorFlow training metadata is required.");
            }
        }
    }
}
