using Tensorflow;
using Tensorflow.NumPy;
using static Tensorflow.Binding;

namespace MineraScope
{
    // 261111Codex: 固定MLPとは独立したgraph/sessionにheadとAdamだけを所有する。呼出しは既存executorへ集約する。
    internal sealed class SoftmaxOcnHead : IDisposable
    {
        // 261203Codex: v2の入力順、重み配置と出力ラベルを学習・推論・保存で共有する。
        private const int FirstHiddenWidth = 16, SecondHiddenWidth = 8, OutputWidth = 2;
        public const int UnknownOutput = 0, KnownOutput = 1;
        public const double DropoutRate = 0.4;

        private readonly Graph _graph;
        private readonly Session _session;
        private readonly Tensor _input, _targets, _mask, _probabilities, _loss;
        private readonly IVariableV1 _weights;
        private readonly Operation _update;
        private readonly Random? _dropout;
        private bool _disposed;
        public int InputCount { get; }

        // 261203Codex: 通常学習は非公開版と同じ乱数・配置で初期重みを作り、推論は保存した重みから直接構築する。
        public SoftmaxOcnHead(Random random, int inputCount, Random dropout)
            : this(CreateInitialWeights(random, inputCount), inputCount, dropout) { }

        public static SoftmaxOcnHead FromArtifact(SoftmaxOcnHeadArtifact artifact) =>
            new(artifact.Weights, artifact.InputCount, null);

        public static int GetWeightCount(int inputCount) => inputCount is >= 1 and <= 3
            ? (inputCount + 1) * FirstHiddenWidth + (FirstHiddenWidth + 1) * SecondHiddenWidth + (SecondHiddenWidth + 1) * OutputWidth
            : throw new ArgumentOutOfRangeException(nameof(inputCount));

        private static float[] CreateInitialWeights(Random random, int inputCount)
        {
            var weights = new float[GetWeightCount(inputCount)];
            int offset = 0;
            foreach ((int fanIn, int fanOut) in new[] { (inputCount, FirstHiddenWidth), (FirstHiddenWidth, SecondHiddenWidth), (SecondHiddenWidth, OutputWidth) })
            {
                float limit = MathF.Sqrt(6f / (fanIn + fanOut));
                for (int i = 0; i < fanIn * fanOut; i++) weights[offset + i] = (float)(random.NextDouble() * 2 - 1) * limit;
                offset += fanIn * fanOut + fanOut;
            }
            return weights;
        }

        private SoftmaxOcnHead(float[] weights, int inputCount, Random? dropout)
        {
            if (weights.Length != GetWeightCount(inputCount) || !weights.All(float.IsFinite))
                throw new ArgumentException("OCN weights are invalid.", nameof(weights));
            InputCount = inputCount;
            _dropout = dropout;
            (_graph, _session, _input, _targets, _mask, _probabilities, _loss, _weights, _update) = TensorFlowExecutor.Run(() =>
            {
                lock (TensorFlowRuntimeGate.SyncRoot)
                {
                    var graph = tf.Graph();
                    Session? ownedSession = null;
                    graph.as_default();
                    try
                    {
                        var x = tf.placeholder(tf.float32, new Shape(-1, inputCount));
                        var y = tf.placeholder(tf.int32, new Shape(-1));
                        var mask = tf.placeholder(tf.float32, new Shape(-1, FirstHiddenWidth));
                        var w = tf.Variable(weights, name: "ocn_weights");
                        int offset = 0;
                        // 261111Codex: 切出し個数を形状から求め、重み数とreshapeの寸法を二重指定しない。
                        Tensor Part(params int[] shape)
                        {
                            int count = shape.Aggregate(1, (size, dimension) => size * dimension);
                            Tensor part = tf.reshape(tf.slice(w.AsTensor(), new[] { offset }, new[] { count }), shape);
                            offset += count;
                            return part;
                        }
                        var k1 = Part(inputCount, FirstHiddenWidth);
                        var b1 = Part(FirstHiddenWidth);
                        var k2 = Part(FirstHiddenWidth, SecondHiddenWidth);
                        var b2 = Part(SecondHiddenWidth);
                        var k3 = Part(SecondHiddenWidth, OutputWidth);
                        var b3 = Part(OutputWidth);
                        var h1 = tf.nn.relu(tf.matmul(x, k1) + b1);
                        var h2 = tf.nn.relu(tf.matmul(h1 * mask, k2) + b2);
                        var logits = tf.matmul(h2, k3) + b3;
                        var probabilities = tf.nn.softmax(logits);
                        var loss = tf.reduce_mean(tf.nn.sparse_softmax_cross_entropy_with_logits(labels: y, logits: logits));
                        var optimizer = new Tensorflow.Train.AdamOptimizer(learning_rate: 1e-3f, beta1: .9f, beta2: .999f, epsilon: 1e-7f);
                        var gradients = optimizer.compute_gradients(loss, new List<IVariableV1> { w });
                        var update = optimizer.apply_gradients(gradients);
                        var session = ownedSession = tf.Session(graph);
                        session.run(tf.global_variables_initializer());
                        return (graph, session, x, y, mask, probabilities, loss, (IVariableV1)w, update);
                    }
                    // 261111Codex: 初期化途中の例外でも、このheadが所有したnative資源を回収する。
                    catch
                    {
                        ownedSession?.Dispose();
                        graph.c_graph.Dispose();
                        throw;
                    }
                    finally { graph.Exit(); }
                }
            });
        }

        // 261203Codex: 単発予測でもバッチと同じグラフを使う。
        public float Predict(float[] input) => PredictBatch([input])[0];

        // 261111Codex: 推論と検証は全保持マスクで一括実行し、行ごとのexecutor往復を避ける。
        public float[] PredictBatch(IReadOnlyList<float[]> inputs) => Execute(() =>
        {
            var values = WithFeeds(inputs, null, null, feeds => Read(_probabilities, feeds));
            return Enumerable.Range(0, inputs.Count).Select(i => values[i * OutputWidth + UnknownOutput]).ToArray();
        });

        // 261111Codex: feedの所有境界内で更新前の損失を記録する。
        public double TrainStep(List<float[]> inputs, List<int> targets) => Execute(() =>
            WithFeeds(inputs, targets, DrawMask(inputs.Count), feeds =>
            {
                double loss = Read(_loss, feeds)[0];
                _session.run(_update, feeds);
                return loss;
            }));

        public float[] Snapshot() => Execute(() => Read(_weights.AsTensor(), []));

        // 261111Codex: sessionの戻り値とfeedのnative bufferを成功・失敗とも解放する。
        private float[] Read(Tensor tensor, FeedItem[] feeds)
        {
            using var result = _session.run(tensor, feeds);
            return result.ToArray<float>();
        }

        // 261111Codex: 同じfeedで損失と更新を別fetchし、更新前の損失を確実に記録する。
        private T WithFeeds<T>(IReadOnlyList<float[]> inputs, IReadOnlyList<int>? targets, float[,]? mask, Func<FeedItem[], T> action)
        {
            FeedItem[] feeds = Feeds(inputs, targets, mask);
            try { return action(feeds); }
            finally
            {
                foreach (FeedItem feed in feeds) TensorFlowRuntimeGate.DisposeIfPossible(feed.Value);
            }
        }

        // 261111Codex: C#版と同じサンプル→ユニット順、保持倍率を使う。
        private float[,]? DrawMask(int rows)
        {
            if (_dropout is null) return null;
            var mask = new float[rows, FirstHiddenWidth];
            for (int row = 0; row < rows; row++)
                for (int j = 0; j < FirstHiddenWidth; j++)
                    mask[row, j] = _dropout.NextDouble() >= DropoutRate
                        ? (float)(1 / (1 - DropoutRate)) : 0;
            return mask;
        }

        // 261111Codex: 動的batch幅と有限値を入口で検査する。
        private FeedItem[] Feeds(IReadOnlyList<float[]> inputs, IReadOnlyList<int>? targets, float[,]? mask)
        {
            if (inputs.Count == 0 || inputs.Any(x => x.Length != InputCount || !x.All(float.IsFinite))
                || targets is not null && (targets.Count != inputs.Count || targets.Any(t => t is < 0 or >= OutputWidth))
                || mask is not null && (mask.GetLength(0) != inputs.Count || mask.GetLength(1) != FirstHiddenWidth || !mask.Cast<float>().All(float.IsFinite)))
                throw new ArgumentException("OCN batch is invalid.");
            var x = new float[inputs.Count, InputCount];
            var m = mask ?? new float[inputs.Count, FirstHiddenWidth];
            for (int row = 0; row < inputs.Count; row++)
            {
                for (int j = 0; j < InputCount; j++) x[row, j] = inputs[row][j];
                if (mask is null)
                    for (int j = 0; j < FirstHiddenWidth; j++) m[row, j] = 1;
            }
            return targets is null
                ? [new(_input, np.array(x)), new(_mask, np.array(m))]
                : [new(_input, np.array(x)), new(_mask, np.array(m)), new(_targets, np.array(targets.ToArray()))];
        }

        // 261111Codex: TFの構築・実行・破棄を同じ専用threadとgateで直列化する。
        private T Execute<T>(Func<T> action) => TensorFlowExecutor.Run(() =>
        {
            lock (TensorFlowRuntimeGate.SyncRoot)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return action();
            }
        });

        public void Dispose() => TensorFlowExecutor.Run(() =>
        {
            lock (TensorFlowRuntimeGate.SyncRoot)
            {
                if (_disposed) return 0;
                _disposed = true;
                _session.Dispose();
                _graph.c_graph.Dispose();
                return 0;
            }
        });
    }
}
