using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MineraScope
{
    // 260924Codex: 学習型Unknown判定を、学習に使った保存済みSoftmax分類器と検知器そのものへ結び付ける。
    internal sealed record SoftmaxOcnHeadArtifact(
        int SchemaVersion,
        string Input,
        string[] ClassNames,
        string ClassifierSha256,
        string DetectorSha256,
        float[] Weights,
        int TrainingSeed,
        int BestEpoch,
        double BestScore,
        string SourceAttempt)
    {
        // 261001Codex: 旧成果物に幅がなければ、元の3距離入力headを意味する。
        public int InputCount { get; init; } = 3;
        // 261110Codex: nullの旧成果物は初期化と抽出で系列を共有し、整数の新成果物は独立した抽出Seedを持つ。
        public int? TrainingScheduleSeed { get; init; }
        // 261111Claude: 記録のない旧成果物はDropoutなしで学習したheadを意味する。推論はDropoutの有無によらず同じ。
        public double DropoutRate { get; init; }
        public int? DropoutSeed { get; init; }
        // 261111Codex: v2だけ学習仕様を必須にし、v1の省略項目を後付けで推測しない。
        public TensorFlowOcnTrainingSpec? TensorFlowTraining { get; init; }
        public const string FileName = "softmaxOcnHead.json";
        public const int CurrentSchemaVersion = 2;
        // 261001Codex: 保留中のSeed実験データセットを取り込まず、成果物のJSON名を保持する。
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        public static bool Exists(string modelRoot) => File.Exists(Path.Combine(ModelArtifactPaths.GetClassificationFolder(modelRoot), FileName));

        public static SoftmaxOcnHeadArtifact Load(string modelRoot)
        {
            string classification = ModelArtifactPaths.GetClassificationFolder(modelRoot);
            var artifact = JsonSerializer.Deserialize<SoftmaxOcnHeadArtifact>(File.ReadAllText(Path.Combine(classification, FileName)), JsonOptions)
                ?? throw new InvalidDataException("Softmax＋OCN判定器の保存情報が空です。");
            // 261203Codex: 公開版で使う保存契約は、非公開版のTensorFlow v2に揃える。
            if (artifact.SchemaVersion != CurrentSchemaVersion)
                throw new InvalidDataException("Softmax＋OCN判定器はTensorFlow形式（v2）の保存モデルを指定してください。");
            if (artifact.TensorFlowTraining is null || !artifact.TensorFlowTraining.IsValid(artifact.BestEpoch)
                || artifact.Input != "Raw" || artifact.ClassNames is not { Length: >= 2 }
                || artifact.InputCount is < 1 or > 3 || artifact.InputCount > artifact.ClassNames.Length
                || artifact.Weights is null || artifact.Weights.Length != SoftmaxOcnHead.GetWeightCount(artifact.InputCount) || !Array.TrueForAll(artifact.Weights, float.IsFinite)
                // 261110Codex: 旧成果物の省略は許容し、記録された抽出Seedの不正値は拒否する。
                || artifact.TrainingScheduleSeed < 0
                // 261111Claude: Dropoutを記録した成果物は、率とマスク用Seedの組が有効である必要がある。
                || !IsValidDropout(artifact.DropoutRate, artifact.DropoutSeed)
                || artifact.BestEpoch < 1 || !double.IsFinite(artifact.BestScore) || string.IsNullOrWhiteSpace(artifact.SourceAttempt))
                throw new InvalidDataException("Softmax＋OCN判定器の保存形式が不正です。");
            if (artifact.ClassifierSha256 != HashClassifier(classification)
                || artifact.DetectorSha256 != HashFile(Path.Combine(classification, MineralUnknownDetector.FileName)))
                throw new InvalidDataException("Softmax＋OCN判定器と分類モデルまたは距離検知器が一致しません。");

            var labels = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(Path.Combine(classification, ModelArtifactPaths.LabelEncoderFileName)))
                ?? throw new InvalidDataException("分類モデルのラベルを読み込めません。");
            if (labels.Count != artifact.ClassNames.Length || artifact.ClassNames.Where((name, index) => !labels.TryGetValue(name, out int id) || id != index).Any())
                throw new InvalidDataException("Softmax＋OCN判定器と分類モデルのラベル順が一致しません。");
            return artifact;
        }

        public static void Save(string modelRoot, IReadOnlyList<string> classNames, float[] weights,
            // 261203Codex: 公開版の新規学習では同じv2契約だけを書き出す。
            int trainingSeed, int bestEpoch, double bestScore, string sourceAttempt, int inputCount,
            double dropoutRate, int? dropoutSeed, TensorFlowOcnTrainingSpec tensorflowTraining)
        {
            string classification = ModelArtifactPaths.GetClassificationFolder(modelRoot);
            ArgumentNullException.ThrowIfNull(classNames);
            ArgumentNullException.ThrowIfNull(weights);
            if (classNames.Count < 2 || inputCount is < 1 or > 3 || inputCount > classNames.Count
                || weights.Length != SoftmaxOcnHead.GetWeightCount(inputCount) || !Array.TrueForAll(weights, float.IsFinite)
                || !IsValidDropout(dropoutRate, dropoutSeed)
                || !tensorflowTraining.IsValid(bestEpoch)
                || trainingSeed < 0 || bestEpoch < 1 || !double.IsFinite(bestScore) || string.IsNullOrWhiteSpace(sourceAttempt))
                throw new ArgumentException("Softmax＋OCN判定器のクラスまたは重みが不正です。");
            string path = Path.Combine(classification, FileName);
            if (File.Exists(path))
                throw new IOException($"Softmax＋OCN判定器は既に存在します: {path}");
            var artifact = new SoftmaxOcnHeadArtifact(CurrentSchemaVersion, "Raw", classNames.ToArray(),
                HashClassifier(classification), HashFile(Path.Combine(classification, MineralUnknownDetector.FileName)), (float[])weights.Clone(),
                trainingSeed, bestEpoch, bestScore, sourceAttempt)
            {
                InputCount = inputCount,
                // 261111Claude: Dropoutの条件を学習Seedと別に保存する。
                DropoutRate = dropoutRate, DropoutSeed = dropoutSeed,
                // 261111Codex: optimizer・停止条件は新形式の保存契約として記録する。
                TensorFlowTraining = tensorflowTraining
            };
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(artifact, JsonOptions), new UTF8Encoding(false));
                File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        // 261111Claude: 率0ならSeedなし、率が(0, 1)ならSeedが非負の組だけを許す。
        private static bool IsValidDropout(double rate, int? seed) => rate == 0
            ? seed is null
            : double.IsFinite(rate) && rate is > 0 and < 1 && seed is >= 0;

        private static string HashClassifier(string classification)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (string path in Directory.GetFiles(classification, "*", SearchOption.AllDirectories)
                .Where(path => Path.GetFileName(path) != FileName && !Path.GetFileName(path).StartsWith(FileName + ".", StringComparison.Ordinal))
                .OrderBy(path => Path.GetRelativePath(classification, path), StringComparer.Ordinal))
            {
                byte[] name = Encoding.UTF8.GetBytes(Path.GetRelativePath(classification, path).Replace('\\', '/'));
                hash.AppendData(BitConverter.GetBytes(name.Length));
                hash.AppendData(name);
                hash.AppendData(Convert.FromHexString(HashFile(path)));
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        private static string HashFile(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
    }

    // 261111Codex: v2の固定計算契約と実行時停止条件。前処理と距離統計は従来のSHA256対応付けを継承する。
    internal sealed record TensorFlowOcnTrainingSpec(int MaxEpochs, int Patience, int StoppedEpoch)
    {
        public string Backend { get; init; } = "TensorFlow.NET-0.150.0/graph-Adam";
        public string Network { get; init; } = "input-16-ReLU-dropout-8-ReLU-2-softmax;input-major;unknown=0;known=1";
        public string Features { get; init; } = "nearest-ascending-log1p-squared-mahalanobis";
        public string Loss { get; init; } = "mean-sparse-softmax-cross-entropy-with-logits";
        public string Selection { get; init; } = "balanced-validation-accuracy;strict-improvement;first-tie;restore-best";
        public float LearningRate { get; init; } = .001f;
        public float Beta1 { get; init; } = .9f;
        public float Beta2 { get; init; } = .999f;
        public float Epsilon { get; init; } = 1e-7f;
        public int EpisodesPerEpoch { get; init; } = 50;
        public string Update { get; init; } = "one-per-episode;zero-initial-moments;epsilon-outside-sqrt-v";

        // 261111Codex: 未対応構成を既定値に丸めて実行しない。
        internal bool IsValid(int bestEpoch) => MaxEpochs >= 1 && Patience >= 0 && StoppedEpoch >= bestEpoch && StoppedEpoch <= MaxEpochs
            && this == new TensorFlowOcnTrainingSpec(MaxEpochs, Patience, StoppedEpoch);
    }
}
