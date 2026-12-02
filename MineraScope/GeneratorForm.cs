// 261106Codex: 公開版の通常UIを保ち、登録した検出器の値を生成と学習へ渡す。
// 260727Claude: 手書きの Form 本体なので、誤って付いていた「生成コード」マーカーのコメントを外す
//   (付いたままだとアナライザーがこのファイルを生成コード扱いで素通しし、未使用 using や死んだメンバーを
//    検出できず、nullable 注釈コンテキストも無効になって CS8669 が出る)。
//   ★このコメントにマーカーの文字列そのものを書かないこと。Roslyn は先頭コメント内の文字列だけで
//    生成コードと判定するため、説明文に引用しただけでも同じ扱いに戻ってしまう。
//   併せて、ここで宣言されていた `global using global::System;` (ImplicitUsings と重複) と、
//   OpenTK / Windows.UI / xFunc / Tensorflow などこのファイルが使っていない using を削除した。
using Crystallography;
using MemoryPack;
using System.Collections.Generic;
using System.Diagnostics;
// 260902Codex: Windowsの表示カルチャにかかわらず、測定時間の進捗文字列を一定にする。
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
namespace MineraScope
{
    [MemoryPackable]
    public partial struct SimulationProperty
    {
        public string MineralGroupName;
        public string Atoms;
        //public (string Name, double Mol)[]               Atoms1;
        public (string ElementName, double Weight)[][] Atoms1;
        public (string Name, double Mol)[] Atoms2;
        [MemoryPackIgnore]
        public DetectorProfile DetectorProfile;
        //　カーボン蒸着厚　（nm）
        public double CarbonCoatThickness;
        // 加速電圧（kV）
        public double BeamEnergy;
        //シミュレーション回数
        public double Count;
        //ステップ
        public double Division;
        //測定時間
        public double LiveTime;
        //照射電流
        public double ProbeCurrent;
        //並列回数
        public int ParallelCount;
        //msaファイル出力先
        public string OutputFolder;
        [MemoryPackIgnore]
        public string[] OutputFiles;
    }



    public partial class GeneratorForm : Form
    {
        public FormMain FormMain;

        private readonly List<EndmemberControl> endmemberControls = [];
        private readonly DeepLearning _deepLearning;
        // 260416Codex: 鉱物 DB の入出力を repository に寄せ、Form の責務を UI 側へ戻していきます。
        private readonly MineralDatabaseRepository _mineralDatabaseRepository;
        // 260416Codex: 学習開始処理を workflow 化し、ボタンイベントから直接 DeepLearning を叩かない形へ寄せます。
        private readonly ModelTrainingWorkflow _modelTrainingWorkflow;
        // 260416Codex: シミュレーション実行計画の組み立てを service 化し、完成 UI へ向けた差し替え点を明確にします。
        private readonly SimulationPlanBuilder _simulationPlanBuilder;
        // 260507Codex: manifest/pool を正本にした不足確認・予約・学習入力作成を担当します。
        private readonly SpectrumPoolWorkflow _spectrumPoolWorkflow;
        // 260416Codex: 計算済み plan の出力と実行を Form から分離し、UI は起動トリガーだけを担当します。
        private readonly SimulationExecutionService _simulationExecutionService;
        // 260511Codex: キャリブレーション画面は閉じても破棄せず、入力値を保持するため 1 インスタンスだけ持ちます。
        private readonly EdxCalibrationForm _edxCalibrationForm;
        // 261103Claude: 検出器の値は名前欄の名前で一覧 (DetectorProfiles.json) から引く。旧設定の値は一覧への移行にだけ使い、
        //   一覧へ移せていない間は保存時にそのまま書き残して失わないようにする。
        private DetectorProfileRegistry _detectorProfileRegistry = null!;
        // 261202Codex: 保存済みの検出器が一時的に一覧から消えても、選択名を保持する。
        private string _preferredDetectorName = string.Empty;
        private UserSettingsLoad<GeneratorFormUserSettings> _userSettingsLoad;
        // 260513Codex: DTSA-II spectrum 生成だけを中止するため、学習処理とは別の CTS を持ちます。
        // 260514Codex: DTSA-II spectrum 生成とモデル作成は別々の CTS を持ち、同じ中止ボタンから現在の処理だけ止めます。
        private CancellationTokenSource _simulationCancellationTokenSource;
        private CancellationTokenSource _modelTrainingCancellationTokenSource;
        // 260528Claude: 鉱物選択や分解能変更で再計算する組成リストを Task.Run に逃がすため、最新の計算だけを残せる CTS を持ちます。
        private CancellationTokenSource _solutionUpdateCts;

        // 260508Codex: GeneratorForm の設定ファイル名を保存・復元で共有します。
        private const string UserSettingsFileName = "GeneratorFormSettings.json";

        private string AssemblyPath { get; } = Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location) ?? AppContext.BaseDirectory;
        // 260416Codex: Python スクリプトはユーザーに見せない固定保存先へ集約します。
        // 260727Claude: 既定保存先は DefaultStoragePaths に集約する (パスは従来と同一、headless 実行と共有)。
        private string PythonScriptOutputPath { get; } = DefaultStoragePaths.PythonScriptsFolder;

        // 260430Codex: 親フォーム未接続時の教師データ既定値も Documents 配下の共通パスへそろえます。
        private string DefaultTrainingDataPath => DefaultStoragePaths.TrainingDataFolder;

        // 260424Codex: EDX 出力先は FormMain の共通ファイル設定から参照します。
        private string EdxOutputPath => FormMain?.EdxOutputPath ?? DefaultTrainingDataPath;

        // 260424Codex: DTSA-II パスも FormMain の共通ファイル設定から参照します。
        private string DtsaPath => FormMain?.DtsaPath ?? string.Empty;

        // 260424Codex: モデル保存先は FormMain の共通ファイル設定へ読み書きします。
        private string ModelOutputPath
        {
            get => FormMain?.ModelPath ?? string.Empty;
            set
            {
                if (FormMain is not null)
                    FormMain.ModelPath = value;
            }
        }

        public GeneratorForm()
        {
            InitializeComponent();
            // 260511Codex: EDX キャリブレーション画面を再利用し、フォームを閉じても設定値を失わないようにします。
            _edxCalibrationForm = new EdxCalibrationForm
            {
                Owner = this,
                StartPosition = FormStartPosition.CenterParent,
                Visible = false
            };
            // 260507Codex: 明示リストに入れた生成・EDX・学習設定だけを前回値から復元します。
            LoadUserSettings();
            // 260507Codex: Designer 手作業で追加される新レイアウト部品を実行時に初期化します。
            ConfigureGeneratorLayoutRuntimeState();
            _deepLearning = new(TrainLog);
            // 260416Codex: 既存 helper を Form 初期化時に束ねておき、以降のイベント処理を薄く保ちます。
            _mineralDatabaseRepository = new(AssemblyPath);
            // 260514Codex: tmp フォルダの保存制御も学習ログへ出せるよう workflow にログ出力を渡します。
            _modelTrainingWorkflow = new(_deepLearning, TrainLog);
            _simulationPlanBuilder = new();
            _spectrumPoolWorkflow = new(new SpectrumPoolRepository(new SpectrumConditionKeyBuilder()), _simulationPlanBuilder);
            // 260416Codex: スクリプト生成と外部実行は専用 service へまとめ、Form から I/O 詳細を隠します。
            _simulationExecutionService = new(new SimulationScriptGenerator());
            // 260416Codex: 固定保存先を事前作成し、設定 UI には表示しないようにします。
            Directory.CreateDirectory(PythonScriptOutputPath);
            // 260416Codex: DB 初期化は repository にまとめ、Form からファイル操作の詳細を外します。
            _mineralDatabaseRepository.EnsureInitialized();
            endmemberControls.AddRange([EndmemberControl1, EndmemberControl2]);
            // 260511Codex: repository へ渡すだけの helper を挟まず、初期表示は直接読み込みます。
            BindMineralSolutions(_mineralDatabaseRepository.Load());
        }

        // 260507Codex: ログ、組成候補、選択中鉱物詳細を除外して設定値だけを復元します。
        private void LoadUserSettings()
        {
            // 260727Claude: 壊れた設定は既定値へフォールバックし、理由は FormMain_Load でまとめて知らせる。
            var loaded = FormUserSettingsStore.Load<GeneratorFormUserSettings>(UserSettingsFileName);
            // 261103Claude: 一覧の移行は設定の読込結果を使うので、Designer 既定値を残す早期 return より前に一覧を読む。
            _userSettingsLoad = loaded;
            _detectorProfileRegistry = DetectorProfileRegistry.Load(loaded);
            if (_detectorProfileRegistry.LoadError is string detectorProfilesError)
                TrainLog(detectorProfilesError);

            // 261202Codex: 初回も登録済みの名前から既定の検出器を選択する。
            _preferredDetectorName = GeneratorFormUserSettings.FromLoad(loaded).GetSelectedDetectorName()?.Trim() ?? string.Empty;
            UpdateDetectorChoices();

            // 260728Claude: 保存済みの値が手に入らなかったとき (初回起動 / 本体も .bak も読めなかった) は Designer 既定値を残す。
            //   既定構築した設定オブジェクトは数値が軒並み 0 なので、そのまま適用すると Designer 既定値
            //   (Epochs 500 / BatchSize 16 / spectrum 1000 など) を 0 で潰し、終了時保存でその値が永続化されてしまう。
            if (!loaded.HasStoredValues)
                return;

            var settings = loaded.Settings;
            textBoxModelName.Text = settings.ModelName;
            numericBoxSpectraPerMineral.Value = settings.TargetSpectrumCount;
            numericBoxParallel.Value = settings.ParallelCount;
            numericBoxResolution.Value = settings.Resolution;
            numericBoxEpochs.Value = settings.Epochs;
            numericBoxBatchSize.Value = settings.BatchSize;
            numericBoxEarlyStopping.Value = settings.EarlyStopping;
            numericBoxValidationSplit.Value = settings.ValidationSplit;
            numericBoxProbeCurrent.Value = settings.ProbeCurrent;
            numericBoxLiveTime.Value = settings.LiveTime;
            numericBoxBeamEnergy.Value = settings.BeamEnergy;
            numericBoxCarbonThickness.Value = settings.CarbonThickness;
            // 260901Codex: B 導入前の保存設定には値が無いため、既存ユーザーだけ従来の単一時間を維持します。
            checkBoxMeasurementTimePresetB.Checked = settings.MeasurementTimePresetBEnabled ?? false;
            // 260916Claude (Phase 5): 学習方式と OCN 設定は旧設定ファイルに無ければ Designer 既定値 (従来分類 / 42 / 500 / 50) を保つ。
            // 260928Codex: 旧Ocn設定はモデル種別を暗黙に変えず、Standardへ戻す。
            radioButtonOcnTraining.Checked = settings.TrainingMethod == SoftmaxOcnTrainingMethodName;
            radioButtonStandardTraining.Checked = !radioButtonOcnTraining.Checked;

        }

        // 260507Codex: 次回起動で戻す対象を明示し、CheckedListBox のチェック状態は保存しません。
        internal void SaveUserSettings()
        {
            // 261103Claude: 一覧ができた後は検出器の値を書かず、一覧へ移せていない間は旧形式の値をそのまま残す。
            //   保存済みの値が無かった起動では、読込結果の設定が新規構築なので両方とも null になる。
            bool listed = _detectorProfileRegistry.WasStored;
            var legacy = _userSettingsLoad.Settings;
            FormUserSettingsStore.Save(
                UserSettingsFileName,
                new GeneratorFormUserSettings
                {
                    // 261202Codex: 一覧が読めない場合も、次回の復元と旧設定の移行に使う名前を残す。
                    DetectorName = comboBoxDetectorName.SelectedItem as string ?? _preferredDetectorName,
                    DetectorProfile = listed ? null : legacy.DetectorProfile,
                    UsesDetectorProfileList = listed ? true : legacy.UsesDetectorProfileList,
                    ModelName = textBoxModelName.Text,
                    TargetSpectrumCount = numericBoxSpectraPerMineral.Value,
                    ParallelCount = numericBoxParallel.Value,
                    Resolution = numericBoxResolution.Value,
                    Epochs = numericBoxEpochs.Value,
                    BatchSize = numericBoxBatchSize.Value,
                    // 261001Codex: 新しい通常モデルは復元したUI設定ではなく、固定の半径倍率を使う。
                    UnknownDistanceScale = 1d,
                    EarlyStopping = numericBoxEarlyStopping.Value,
                    ValidationSplit = numericBoxValidationSplit.Value,
                    ProbeCurrent = numericBoxProbeCurrent.Value,
                    LiveTime = numericBoxLiveTime.Value,
                    // 260901Codex: 非表示中も単一時間用の数値は保持し、B の選択状態だけを別に保存します。
                    MeasurementTimePresetBEnabled = checkBoxMeasurementTimePresetB.Checked,
                    BeamEnergy = numericBoxBeamEnergy.Value,
                    CarbonThickness = numericBoxCarbonThickness.Value,
                    // 261106Codex: 公開版の分類・分類＋OCNの選択だけを保存する。
                    TrainingMethod = radioButtonOcnTraining.Checked ? SoftmaxOcnTrainingMethodName : StandardTrainingMethodName
                });
        }

        // 260513Codex: 現在の Designer 名を直接使い、詳細設定ドロワーを初期化します。
        private void ConfigureGeneratorLayoutRuntimeState()
        {
            ConfigureBottomDrawerInitialState();

            // 260527Codex: DTSA-II spectrum 生成だけを先に実行できるよう、実行ボタンは常時表示します。
            buttonRunSpectrumGeneration.Visible = true;
            // 261015Codex: 静的なボタン表示名と間隔を、Designerでまとめて管理する。
            // 260513Codex: 中止ボタンの Click 接続は Designer 側で持ち、ここでは初期状態だけをそろえます。
            buttonCancel.Enabled = false;
            // 260527Codex: Designer 上の statusStrip1 を進捗表示として使うため、初期値だけ code-behind でそろえます。
            InitializeSimulationStatus();

            // 261021Codex: 表示文言はDesignerに任せ、チェック状態だけを同期する。
            SynchronizeAdvancedSettingsCheckBox();
            // 260901Codex: 新規起動の Designer 既定値と復元済み設定のどちらにも同じ表示規則を適用します。
            ApplyMeasurementTimePresetUiState();
            // 260916Claude (Phase 5): OCN 専用の設定欄・dataset 表示は OCN 選択時だけ見せる。
            // 261021Codex: 説明欄を削除したため、学習方式に連動する表示更新は不要になった。
        }

        // 261202Codex: 外部で一覧を編集して生成画面に戻ったときに、選択候補を更新する。
        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            ReloadDetectorChoices();
        }

        // 261202Codex: 画面に戻ったときも実行前も、一覧の再読込と候補の更新をまとめて行う。
        private void ReloadDetectorChoices()
        {
            _detectorProfileRegistry = _detectorProfileRegistry.Reload();
            UpdateDetectorChoices();
        }

        // 261202Codex: 一覧から有効な名前を表示し、完全一致する項目だけを復元する。
        private void UpdateDetectorChoices()
        {
            _preferredDetectorName = comboBoxDetectorName.SelectedItem as string ?? _preferredDetectorName;
            string[] names = _detectorProfileRegistry.Names.Where(static name => DetectorProfile.GetNameError(name) is null).ToArray();
            comboBoxDetectorName.Items.Clear();
            comboBoxDetectorName.Items.AddRange(names);
            comboBoxDetectorName.SelectedIndex = Array.IndexOf(names, _preferredDetectorName);
        }

        // 261103Claude: 名前欄の検出器名を一覧から引く。開いたまま一覧を書き換えても反映されるよう、毎回読み直す (移行は起動時だけ)。
        //   引けなければ理由を表示し、既定値や test の値で代わりに生成・学習しない。
        private bool TryResolveDetectorProfile(string caption, out DetectorProfile detectorProfile)
        {
            // 261202Codex: 実行操作の時点で選ばれていた名前を検証する。
            string? selectedName = comboBoxDetectorName.SelectedItem as string;
            ReloadDetectorChoices();

            // 261202Codex: 選択と登録内容の検査結果を、共通の警告表示へ渡す。
            bool resolved = false;
            string? message;
            if (selectedName is null)
            {
                detectorProfile = null!;
                message = _detectorProfileRegistry.LoadError
                    ?? (comboBoxDetectorName.Items.Count == 0
                        ? $"選択できる検出器がありません。{DetectorProfileRegistry.FileName} に検出器を登録してください。"
                        : "一覧から検出器を選択してください。");
            }
            else
            {
                resolved = _detectorProfileRegistry.TryResolve(selectedName, out detectorProfile, out string error);
                // 261104Claude: 引けても退避コピーの値なら LoadError があるので、手で直した内容が効いていないことを知らせてから続ける。
                message = resolved ? _detectorProfileRegistry.LoadError : error;
            }

            if (message is not null)
                MessageBox.Show(this, message, caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);

            return resolved;
        }

        // 261021Codex: 配置と行の高さはDesignerに任せ、初期状態の非表示とスクロールだけを設定する。
        private void ConfigureBottomDrawerInitialState()
        {
            panelBottomDrawer.Visible = false;
            panelBottomDrawer.AutoScroll = true;
        }

        // 260511Codex: キャリブレーション画面は再表示時に既存インスタンスを前面化して値を保持します。
        private void buttonCalibration_Click(object sender, EventArgs e)
        {
            if (_edxCalibrationForm.Visible)
            {
                _edxCalibrationForm.BringToFront();
                return;
            }

            _edxCalibrationForm.Visible = true;
        }

        // 260513Codex: 詳細設定 CheckBox の状態を下部ドロワーの表示状態へ直接同期します。
        private void checkBoxAdvanced_CheckedChanged(object sender, EventArgs e)
        {
            SetAdvancedSettingsVisible(checkBoxAdvanced.Checked);
        }

        // 260901Codex: B 選択時は使用しない単一測定時間の入力欄を隠します。
        // 261107Codex: Bでも鉱物あたりの総本数を指定できるよう、本数欄は常に表示する。
        // 261021Codex: OCN説明欄を削除したため、測定条件変更時の更新対象からも除く。
        private void checkBoxMeasurementTimePresetB_CheckedChanged(object sender, EventArgs e)
        {
            ApplyMeasurementTimePresetUiState();
        }

        // 261107Codex: 起動時とチェック変更時で共用する表示更新を直接記述する。
        private void ApplyMeasurementTimePresetUiState() =>
            numericBoxLiveTime.Visible = !checkBoxMeasurementTimePresetB.Checked;

        // 261021Codex: 表示だけを切り替え、行の高さはDesignerのAutoSizeに任せる。
        private void SetAdvancedSettingsVisible(bool visible)
        {
            panelBottomDrawer.Visible = visible;
            tableLayoutPanelMain.PerformLayout();
            SynchronizeAdvancedSettingsCheckBox();
        }

        // 261021Codex: 下部ドロワーの表示状態をCheckBoxへ同期する。
        private void SynchronizeAdvancedSettingsCheckBox()
        {
            if (checkBoxAdvanced.Checked != panelBottomDrawer.Visible)
                checkBoxAdvanced.Checked = panelBottomDrawer.Visible;
        }

        private void BindMineralSolutions(SolidSolution[] solutions, bool clearSelection = true)
        {
            checkedListBoxMinerals.DataSource = null;
            checkedListBoxMinerals.DisplayMember = nameof(SolidSolution.Name);
            checkedListBoxMinerals.DataSource = solutions;

            if (clearSelection)
                checkedListBoxMinerals.ClearSelected();
        }

        private Mineral[] CollectEndmemberMinerals() =>
            endmemberControls
                .Where(comp => !string.IsNullOrWhiteSpace(comp.EndmemberName))
                .Select(comp => new Mineral(comp.EndmemberName, comp.EndmemberFormula))
                .ToArray();

        private string[] ParseConstraints() =>
            textBoxConstraints.Text
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(constraint => !string.IsNullOrEmpty(constraint))
                .ToArray();

        // 260424Codex: 画面入力の読み取りは partial に逃がさず、フォーム本体で request に変換します。
        // 260901Codex: B 選択時は生成と学習が同じ共通測定時間配分を使う request にします。
        private ModelCreationRequest CreateModelCreationRequest(DetectorProfile detectorProfile)
        {
            // 261107Codex: 総本数を共用し、予定表を初期化した要求をコピーせずに返す。
            int targetSpectrumCount = (int)numericBoxSpectraPerMineral.Value;
            return new ModelCreationRequest(
                // 260424Codex: Python スクリプトの保存先は固定パスへ集約した値を使います。
                new ModelCreationPaths(
                    EdxOutputPath.Trim(),
                    PythonScriptOutputPath,
                    DtsaPath.Trim(),
                    ModelOutputPath.Trim()),
                // 260511Codex: Designer 改名後もモデル保存フォルダ名として画面のモデル名を渡します。
                textBoxModelName.Text.Trim(),
                new SemEdxCondition(
                    detectorProfile,
                    numericBoxCarbonThickness.Value,
                    numericBoxBeamEnergy.Value,
                    numericBoxLiveTime.Value,
                    numericBoxProbeCurrent.Value),
                // 261021Codex: 生成設定から膜厚ランダム化を削除し、SEM-EDX条件の指定膜厚だけを使う。
                new SimulationExecutionSettings(
                    targetSpectrumCount,
                    (double)numericBoxResolution.Value / 100,
                    (int)numericBoxParallel.Value),
                new ModelTrainingSettings(
                    (int)numericBoxEpochs.Value,
                    (int)numericBoxBatchSize.Value,
                    (int)numericBoxEarlyStopping.Value,
                    (float)numericBoxValidationSplit.Value / 100f,
                    // 260622Claude: 未知判定で既知とみなす距離に掛ける倍率を学習へ渡す。
                    // 261001Codex: 新モデルの倍率を固定し、保存済みモデルは記録したしきい値を保持する。
                    1d),
                // 260511Codex: 1 回だけの CheckedListBox helper を避け、選択対象はその場で配列化します。
                checkedListBoxMinerals.CheckedItems.Cast<SolidSolution>().ToArray())
            {
                // 260907Codex: 固定のBチェックのUIを保ち、全ライブタイムをまとめた組成計画をワークフローへ要求する。
                // 261107Codex: 5つの測定時間へ画面指定の総本数を配分し、検証は共通の要求検証で行う。
                SpectrumTimeSchedule = checkBoxMeasurementTimePresetB.Checked
                    ? SpectrumTimeSchedule.MeasurementTimeB with { TotalSpectrumCount = targetSpectrumCount }
                    : null
            };
        }

        // 260507Codex: manifest/pool フローに必要な最低限の画面入力を実行前に検証します。
        private static string ValidateModelCreationRequest(
            ModelCreationRequest request,
            bool requireDtsaPath,
            bool requireModelName = true)
        {
            if (request.SelectedMineralSolutions.Count == 0)
                return "モデル作成対象の鉱物が選択されていません。";

            // 260901Codex: B と従来単一時間のどちらも、request が返す有効配分を共通検証します。
            try
            {
                request.GetEffectiveSpectrumTimeAllocations();
            }
            catch (InvalidOperationException exception)
            {
                return exception.Message;
            }

            if (request.Simulation.ResolutionStep <= 0)
                return "化学組成分解能を 0 より大きい値にしてください。";

            if (string.IsNullOrWhiteSpace(request.Paths.SpectrumOutputFolder))
                return "スペクトル pool の保存先を指定してください。";

            // 260527Codex: spectrum 生成だけの実行ではモデル名を使わないため、学習開始時だけ必須にします。
            if (requireModelName && string.IsNullOrWhiteSpace(request.ModelName))
                return "モデル名を入力してください。";

            if (requireModelName && request.ModelName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return "モデル名にフォルダ名として使えない文字が含まれています。";

            if (requireDtsaPath && string.IsNullOrWhiteSpace(request.Paths.DtsaFolder))
                return "DTSA-II のフォルダを指定してください。";

            // 260626Codex: 選択フォルダーがdtsa2.msiのインストール先でなければ早期に失敗させる。
            // 261030Claude: 判定の対象を NIST 公式版の配置に変更。
            string dtsaValidationError = requireDtsaPath
                ? DtsaInstallation.GetValidationError(request.Paths.DtsaFolder)
                : null;
            if (dtsaValidationError is not null)
                return dtsaValidationError;

            return string.Empty;
        }

        // 260513Codex: DTSA-II spectrum 生成だけを CancellationTokenSource で中止できるようにします。
        private async void buttonRunSpectrumGeneration_Click(object sender, EventArgs e)
        {
            if (!TryResolveDetectorProfile("スペクトル生成", out var detectorProfile))
                return;

            var request = CreateModelCreationRequest(detectorProfile);
            string validationMessage = ValidateModelCreationRequest(request, requireDtsaPath: true, requireModelName: false);
            if (!string.IsNullOrEmpty(validationMessage))
            {
                MessageBox.Show(validationMessage, "エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // 260901Codex: 復旧とすべてのDTSA-IIバッチを、共通のプロセス間pool変更用利用権の下で実行する。
            if (!SpectrumPoolMutationLease.TryAcquire(out var poolMutationLease, out string leaseFailureReason))
            {
                MessageBox.Show(this, leaseFailureReason, "スペクトル生成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            using var cancellationTokenSource = new CancellationTokenSource();
            // 261107Codex: 生成から終了集計まで同じ中止tokenを使うことを一度だけ明示する。
            CancellationToken cancellationToken = cancellationTokenSource.Token;
            _simulationCancellationTokenSource = cancellationTokenSource;
            buttonRunSpectrumGeneration.Enabled = false;
            // 260527Codex: 生成と学習が同時に同じ pool を触らないよう、生成中はモデル作成を止めます。
            buttonModelTrain.Enabled = false;
            // 260901Codex: 実行中の request と画面表示が食い違わないよう、B の切り替えも完了まで固定します。
            checkBoxMeasurementTimePresetB.Enabled = false;
            buttonCancel.Enabled = true;
            // 260606Claude: 生成にかかった時間をバーへ出すため、開始時に計測を始めます。
            _operationStopwatch.Restart();
            int preparationPoolCount = request.SelectedMineralSolutions.Count
                * request.GetEffectiveSpectrumTimeAllocations().Count;
            // 261103Claude: どの検出器の値で生成したかを、ログだけで後から確かめられるようにする。
            TrainLog(detectorProfile.Describe());
            TrainLog($"spectrum 生成準備を開始: {preparationPoolCount} pool の manifest と既存ファイルを確認します。");
            SetStatusMarqueeWithElapsed("spectrum 生成準備中: Pending回収");
            int reservedSpectrumCount = 0;

            try
            {
                // 260901Codex: 完成済み Pending の回収と不足予約はファイル数が多いため、UI スレッド外で順に行います。
                var preparationProgress = new Progress<SpectrumPoolPreparationProgress>(ReportSpectrumPoolPreparationProgress);
                var preparation = await Task.Run(() =>
                {
                    var recovery = _spectrumPoolWorkflow.RecoverPendingSpectra(
                        request,
                        preparationProgress,
                        cancellationToken);
                    var plan = _spectrumPoolWorkflow.CreateMissingSimulationPlan(
                        request,
                        out var shortages,
                        preparationProgress,
                        cancellationToken,
                        validateCompletedSpectra: false);
                    return (Recovery: recovery, Plan: plan, Shortages: shortages);
                }, cancellationToken);

                TrainLog(
                    $"Pending回収: 確認 {preparation.Recovery.ExaminedCount} 件 / 復旧 {preparation.Recovery.RecoveredCount} 件 / " +
                    $"不正 {preparation.Recovery.InvalidCount} 件 / ファイルなし {preparation.Recovery.MissingFileCount} 件");
                LogSimulationShortages(preparation.Shortages);
                if (preparation.Plan.Batches.Count == 0)
                {
                    string message = preparation.Shortages.Count == 0
                        ? "不足している spectrum はありません。"
                        : SpectrumPoolWorkflow.FormatShortageMessage(preparation.Shortages);
                    SetStatusWithElapsed(
                        preparation.Shortages.Count == 0 ? "spectrum 生成: 不足なし" : "spectrum 生成: 実行できる予約なし",
                        0,
                        1);
                    MessageBox.Show(message, "スペクトル生成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                int jobCount = preparation.Plan.Batches.Sum(batch => batch.Jobs.Count);
                reservedSpectrumCount = preparation.Plan.Batches
                    .SelectMany(batch => batch.Jobs)
                    .Sum(job => job.Reservations.Count);
                // 260901Codex: B では鉱物 batch 内に複数時間の job が入るため、合計 job と spectrum 数を表示します。
                TrainLog($"spectrum 生成開始: batch {preparation.Plan.Batches.Count} 件、ジョブ {jobCount} 件、spectrum {reservedSpectrumCount} 件");
                SetStatusWithElapsed(
                    $"spectrum 生成開始: batch {preparation.Plan.Batches.Count} 件 / ジョブ {jobCount} 件 / spectrum {reservedSpectrumCount} 件",
                    0,
                    reservedSpectrumCount);

                // 260901Codex: 各鉱物 batch の結果を後続 batch 開始前に原子的保存し、中断済み成果を保持します。
                // 261107Codex: 中止中・終了後に届いた通知で停止表示や次回実行の進捗を上書きしない。
                var progress = new Progress<SimulationExecutionProgress>(item =>
                {
                    if (ReferenceEquals(_simulationCancellationTokenSource, cancellationTokenSource)
                        && !cancellationTokenSource.IsCancellationRequested)
                        ReportSimulationProgress(item);
                });
                // 261107Codex: run開始時のログ・検出器情報などの準備I/Oも画面外で実行する。
                var results = await Task.Run(() => _simulationExecutionService.RunAsync(
                    preparation.Plan,
                    progress,
                    cancellationToken,
                    (_, batchResults) =>
                    {
                        _spectrumPoolWorkflow.ApplySimulationResults(batchResults);
                        return Task.CompletedTask;
                    }));
                // 261107Codex: serviceで停止・途中保存の回収を終えた中止は、全体再集計とジョブ別ログを省いて戻す。
                if (cancellationTokenSource.IsCancellationRequested || results.Any(result => result.IsCanceled))
                {
                    TrainLog("spectrum 生成をキャンセルしました。保存済みデータの回収が完了しました。");
                    SetStatusWithElapsed("spectrum 生成: キャンセル", toolStripProgressBar1.Value, toolStripProgressBar1.Maximum);
                    return;
                }
                foreach (var result in results)
                    LogSimulationExecutionResult(result);
                // 261103Claude: DTSA-II の失敗理由 (C# で拾えない組成式の誤りなど) を不足のメッセージに添え、ログを開かなくても原因が分かるようにする。
                string failureReasons = FormatSimulationFailureReasons(results);

                // 260901Codex: 全時間poolの検証は大量のEMSAを読むため、終了後の集計もUIスレッド外で行います。
                var finalState = await Task.Run(() =>
                    (Counts: _spectrumPoolWorkflow.GetStatusCounts(request, validateCompletedSpectra: false, cancellationToken: cancellationToken),
                     Shortages: _spectrumPoolWorkflow.GetShortages(request, validateCompletedSpectra: false, cancellationToken: cancellationToken)),
                    cancellationToken);
                // 261107Codex: 終了集計中に中止された場合も、通常完了の表示へ進めない。
                cancellationToken.ThrowIfCancellationRequested();
                TrainLog(
                    $"manifest status: Completed {finalState.Counts.Completed} 件 / Failed {finalState.Counts.Failed} 件 / " +
                    $"Missing {finalState.Counts.Missing} 件 / Pending {finalState.Counts.Pending} 件");
                // 261018Codex: 通常の完了・不足表示でキャンセル状態を上書きしない。

                SetStatusWithElapsed(
                    $"manifest status: Completed {finalState.Counts.Completed} / Failed {finalState.Counts.Failed} / Missing {finalState.Counts.Missing} / Pending {finalState.Counts.Pending}",
                    toolStripProgressBar1.Value,
                    Math.Max(reservedSpectrumCount, 1));

                if (finalState.Shortages.Count > 0)
                {
                    SetStatusWithElapsed(
                        $"spectrum 生成: 不足 {finalState.Shortages.Sum(shortage => shortage.MissingCount)} 件",
                        toolStripProgressBar1.Value,
                        Math.Max(reservedSpectrumCount, 1));
                    MessageBox.Show(
                        SpectrumPoolWorkflow.FormatShortageMessage(finalState.Shortages) + failureReasons,
                        "スペクトル生成",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                else
                {
                    SetStatusWithElapsed(
                        "spectrum 生成完了: 必要な spectrum pool がそろいました",
                        reservedSpectrumCount,
                        Math.Max(reservedSpectrumCount, 1));
                    MessageBox.Show("必要な spectrum pool がそろいました。", "スペクトル生成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested)
            {
                TrainLog("spectrum 生成をキャンセルしました。");
                SetStatusWithElapsed("spectrum 生成: キャンセル", toolStripProgressBar1.Value, toolStripProgressBar1.Maximum);
            }
            catch (Exception exception)
            {
                // 260901Codex: 予約・checkpoint・検証の失敗を未処理例外にせず、再開可能なmanifestを残して通知します。
                TrainLog($"spectrum 生成に失敗しました: {exception.GetType().Name}: {exception.Message}");
                SetStatusWithElapsed("spectrum 生成: 失敗", toolStripProgressBar1.Value, toolStripProgressBar1.Maximum);
                MessageBox.Show(
                    this,
                    $"spectrum 生成に失敗しました。\r\n\r\n{exception.Message}",
                    "スペクトル生成",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                // 260901Codex: 最後のバッチのチェックポイント後に解放し、強制終了時もOSがファイルハンドルを解放する。
                poolMutationLease!.Dispose();
                if (ReferenceEquals(_simulationCancellationTokenSource, cancellationTokenSource))
                    _simulationCancellationTokenSource = null;

                buttonRunSpectrumGeneration.Enabled = true;
                buttonModelTrain.Enabled = true;
                checkBoxMeasurementTimePresetB.Enabled = true;
                buttonCancel.Enabled = false;
            }
        }

        // 260527Codex: 正常完了は progress 側で逐次表示し、ここでは失敗・キャンセルの詳細だけを補足します。
        private void LogSimulationExecutionResult(SimulationExecutionResult result)
        {
            if (!result.IsCanceled && result.ExitCode == 0 && result.ExceptionMessage is null)
                return;

            string solutionName = result.Reservations.Count > 0
                ? result.Reservations[0].SolutionName
                : "unknown";
            int spectrumCount = result.Reservations.Count;

            // 260727Claude: 見出し行だけが分岐で、詳細ログは共通なので分岐の外へ出す。
            TrainLog(result.IsCanceled
                ? $"DTSA-II キャンセル: {solutionName} ({spectrumCount} spectra)"
                : $"DTSA-II 終了コード {result.ExitCode}: {solutionName} ({spectrumCount} spectra)");
            LogSimulationFailureDetail(result);
        }

        // 261103Claude: 重複を除いた失敗理由を先頭 3 件まで並べる。失敗が無ければ空文字を返す。
        //   失敗したジョブだけが ExceptionMessage を持ち、生成スクリプトが書いた理由はそこに入っている。
        private static string FormatSimulationFailureReasons(IEnumerable<SimulationExecutionResult> results)
        {
            string[] reasons = results
                .Select(static result => result.ExceptionMessage)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (reasons.Length == 0)
                return string.Empty;

            return "\r\n\r\nDTSA-II の失敗理由:\r\n"
                + string.Join("\r\n", reasons.Take(3).Select(static reason => "- " + TrimSimulationLogDetail(reason)))
                + (reasons.Length > 3 ? $"\r\n- ほか {reasons.Length - 3} 件 (ログを参照)" : string.Empty);
        }
        #region EndmemberControl
        // EndmemberControlに端成分の情報を設定
        // 端成分数に応じてコントロールを追加/削除      
        // 260416Codex: 選択済み固溶体の表示準備を共通化
        private void ResetVisibleEndmemberControls()
        {
            foreach (var control in endmemberControls)
            {
                control.Reset();
                control.Visible = false;
                control.Enabled = true;
            }
        }

        // 260416Codex: 既定で表示する端成分コントロール数を明示
        private void ShowDefaultEndmemberControls()
        {
            for (int i = 0; i < Math.Min(2, endmemberControls.Count); i++)
                endmemberControls[i].Visible = true;
        }

        // 260416Codex: 動的に追加した端成分コントロールの破棄処理を分離
        private void RemoveDynamicEndmemberControls()
        {
            for (int i = endmemberControls.Count - 1; i >= 2; i--)
            {
                var ctrl = endmemberControls[i];
                endmemberControls.Remove(ctrl);
                ctrl.Dispose();
            }
        }

        // 260416Codex: 必要数まで EndmemberControl を増やす
        private void EnsureEndmemberControlCount(int requiredCount)
        {
            while (endmemberControls.Count < requiredCount)
                AddNewEndmemberControl();
        }

        // 260416Codex: 端成分の UI 反映を1か所に集約
        private static void ApplyMember(EndmemberControl control, Mineral member)
        {
            control.EndmemberName = member.Name;
            control.EndmemberFormula = member.FormulaText;
            control.Enabled = true;
            control.Visible = true;
        }

        // 260416Codex: 端成分 UI 更新の分岐を早期 return ベースに整理
        private void UpdateEndmemberUI()
        {
            if (checkedListBoxMinerals.SelectedItem is not SolidSolution selectedSolution)
            {
                // 260416Codex: 未選択時の初期表示を helper で統一
                ResetVisibleEndmemberControls();
                ShowDefaultEndmemberControls();
                return;
            }

            // 260416Codex: 選択済み固溶体に切り替わる前に余分なコントロールを整理
            RemoveDynamicEndmemberControls();
            ResetVisibleEndmemberControls();
            var members = selectedSolution.Members;

            if (members is null)
            {
                // 260416Codex: メンバー未設定時も既定表示に寄せる
                ShowDefaultEndmemberControls();
                return;
            }

            if (members.Length == 1)
            {
                // 260416Codex: 単一端成分時の表示設定を最短経路にする
                // 261018Codex: 削除した固定欄を再参照せず、現在のリストに必要な2行を確保して表示する。
                EnsureEndmemberControlCount(2);
                ApplyMember(endmemberControls[0], members[0]);
                ShowDefaultEndmemberControls();
                return;
            }

            // 260416Codex: 必要数を確保してから順番に反映する
            EnsureEndmemberControlCount(members.Length);
            for (int i = 0; i < members.Length; i++)
                ApplyMember(endmemberControls[i], members[i]);
        }
        // 新しいEndmemberコントロールを追加
        private void AddNewEndmemberControl()
        {
            // 260511Codex: FlowLayoutPanel が配置するため、追加行は既存行のサイズだけ合わせます。
            var newComp = new EndmemberControl
            {
                Size = endmemberControls[^1].Size
            };

            flowLayoutPanelEndmembers.Controls.Add(newComp);
            endmemberControls.Add(newComp);
        }
        #endregion
        #region 選択されている鉱物の条件式、化学組成リストを更新・表示
        // 260528Claude: 組成リストの先頭表示件数。これ以上は UI で読まないので、Lazy 列挙はこの件数で打ち切ります。
        private const int CompositionListPreviewCount = 200;

        // 260528Claude: 軽い表示 (鉱物名・式・制約) は同期で即時反映し、重い組成リスト計算だけを Task.Run + CTS に逃がします。鉱物選択や分解能変更で前回計算をキャンセルできるよう、最新の計算だけを残します。
        private void UpdateSelectedSolution()
        {
            _solutionUpdateCts?.Cancel();
            _solutionUpdateCts?.Dispose();
            _solutionUpdateCts = null;

            // 260511Codex: 未選択時は guard clause で詳細欄を空に戻します。
            if (checkedListBoxMinerals.SelectedItem is not SolidSolution selectedSolution)
            {
                textBoxConstraints.Text = "";
                textBoxCompositionList.Text = "";
                textBoxMineralName.Text = "";
                textBoxMemo.Text = "";
                return;
            }
            textBoxMineralName.Text = selectedSolution.Name;
            textBoxMemo.Text = selectedSolution.Formula;

            // 条件式を表示
            textBoxConstraints.Text = selectedSolution.Constraints.Length > 0
                ? string.Join($",{Environment.NewLine}", selectedSolution.Constraints)
                : string.Empty;

            double resolution = (double)numericBoxResolution.Value / 100;
            textBoxCompositionList.Text = "計算中…";

            var cts = new CancellationTokenSource();
            _solutionUpdateCts = cts;
            var token = cts.Token;

            Task.Run(() =>
            {
                // 260528Claude: Lazy 列挙を Take(プレビュー件数 + 1) で打ち切ることで、6 端成分 1% のような巨大候補空間でも O(プレビュー件数) で停止します。
                var preview = new List<string>(CompositionListPreviewCount);
                try
                {
                    // 261018Codex: 制約で候補が返らない間も、各候補の検査前にプレビューの中止を反映する。
                    foreach (var ratio in selectedSolution.EnumerateCandidateFractionsLazy(resolution, token))
                    {
                        token.ThrowIfCancellationRequested();
                        preview.Add(FormatFractionMap(selectedSolution, ratio));
                        if (preview.Count >= CompositionListPreviewCount)
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (token.IsCancellationRequested)
                    return;

                string text = preview.Count == 0
                    ? "計算できません"
                    : string.Join(Environment.NewLine, preview);

                BeginInvoke(new Action(() =>
                {
                    if (token.IsCancellationRequested)
                        return;
                    textBoxCompositionList.Text = text;
                }));
            }, token);
        }
        #endregion
        // 260507Codex: 組成候補表示は端成分名と比率だけにし、ファイル名生成ルールから切り離します。
        private static string FormatFractionMap(SolidSolution solution, double[] fractions) =>
            string.Join(
                ", ",
                solution.Members.Select((member, index) =>
                    $"{member.Name}: {(index < fractions.Length ? fractions[index] : 0):F3}"));

        #region EndmemberControlの追加と削除
        private void buttonEndmemberAdd_Click(object sender, EventArgs e)
        {
            AddNewEndmemberControl();
        }

        private void buttonEndmemberDelete_Click(object sender, EventArgs e)
        {
            if (endmemberControls.Count <= 1)
                return;

            var lastControl = endmemberControls.Last();

            endmemberControls.Remove(lastControl);
            // メモリ解放
            lastControl.Dispose();
        }
        #endregion

        // 260416Codex: 追加・更新で共通の固溶体生成処理をまとめる
        private bool TryCreateSolutionFromInputs(out SolidSolution solution)
        {
            // 261018Codex: 入力変換が失敗した場合は追加・更新の保存処理へ進めない。
            solution = null!;
            Mineral[] members;
            try
            {
                members = CollectEndmemberMinerals();
            }
            catch (FormatException)
            {
                MessageBox.Show(this, "端成分の化学式の数値を確認してください。", "鉱物の追加・更新",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            if (members.Length == 0)
                return false;

            solution = new SolidSolution(
                textBoxMineralName.Text.Trim(),
                textBoxMemo.Text.Trim(),
                members,
                ParseConstraints());
            return true;
        }

        // 260511Codex: 保存と再バインドはここに寄せ、薄い保存 helper は挟みません。
        private void SaveAndBindSolutions(SolidSolution[] solutions, bool clearSelection = true)
        {
            _mineralDatabaseRepository.Save(solutions);
            BindMineralSolutions(solutions, clearSelection);
        }

        // 260416Codex: ItemCheck 後の再計算をメソッドグループで簡潔にする
        private void checkedListBoxMinerals_ItemCheck(object sender, ItemCheckEventArgs e)
        {
            // 260511Codex: ItemCheck 反映後に、選択中鉱物の候補表示だけを遅延更新します。
            // 260916Claude (Phase 5): OCN の dataset 表示 (class 数) も反映後に更新する。
            // 261021Codex: OCN説明欄を削除したため、選択結果の更新だけを遅延実行する。
            BeginInvoke(new Action(UpdateSelectedSolution));
        }

        private void checkedListBoxMinerals_SelectedIndexChanged(object sender, EventArgs e)
        {
            UpdateEndmemberUI();
            UpdateSelectedSolution();
        }

        #region リストに追加・更新・削除・初期化メソッド
        #region 追加メソッド
        // 260416Codex: 追加時の入力変換を helper ベースに統一
        private void buttonAddMineral_Click(object sender, EventArgs e)
        {
            // 260416Codex: 入力からの固溶体生成を helper に統一
            if (!TryCreateSolutionFromInputs(out var newSolution))
                return;

            // 260416Codex: 保存と再バインドは共通 helper に寄せ、追加処理の本筋だけを残します。
            SaveAndBindSolutions(
                _mineralDatabaseRepository.Load()
                .Append(newSolution)
                .ToArray(),
                clearSelection: false);
        }
        #endregion
        #region 更新メソッド
        // 260416Codex: 更新時の入力変換も追加処理と揃える
        private void buttonUpdateMineral_Click(object sender, EventArgs e)
        {
            int selectedIndex = checkedListBoxMinerals.SelectedIndex;
            // 261018Codex: 未選択時は入力変換や鉱物DBの読み書きを行わない。
            if (selectedIndex < 0)
                return;

            // 260416Codex: 更新時も追加時と同じ入力変換を使う
            if (!TryCreateSolutionFromInputs(out var updatedSolution))
                return;

            // 260511Codex: 更新対象の配列も repository から直接読みます。
            var existingSolutions = _mineralDatabaseRepository.Load();
            existingSolutions[selectedIndex] = updatedSolution;

            // 260416Codex: 更新後の永続化と再表示も共通 helper へ寄せます。
            SaveAndBindSolutions(existingSolutions);
        }
        #endregion
        #region 削除メソッド
        // 260416Codex: 削除後の保存と再バインドも共通 helper を使って読みやすくします。
        private void buttonDeleteMineral_Click(object sender, EventArgs e)
        {
            int selectedIndex = checkedListBoxMinerals.SelectedIndex;
            // 261018Codex: 未選択で保存・再バインドし、鉱物のチェック状態が失われるのを防ぐ。
            if (selectedIndex < 0)
                return;

            SaveAndBindSolutions(
                _mineralDatabaseRepository.Load()
                .Where((_, index) => index != selectedIndex)
                .ToArray());
        }
        //全削除メソッド
        private void buttonDeleteAllMinerals_Click(object sender, EventArgs e)
        {
            // 260416Codex: 全削除時も共通 helper を通し、一覧クリアの手順を統一します。
            SaveAndBindSolutions([]);
        }
        #endregion
        #region 初期化メソッド
        private void buttonResetMinerals_Click(object sender, EventArgs e)
        {
            // 260416Codex: DB 初期化のファイル操作は repository に閉じ込めます。
            _mineralDatabaseRepository.Reset();
            // 260416Codex: Reset 後は再保存せず、読み直した内容をそのまま再表示します。
            BindMineralSolutions(_mineralDatabaseRepository.Load());
        }
        #endregion
        #endregion
        private void TrainLog(string message)
            => TextBoxLogHelper.AppendLine(textBoxModelLog, message);

        // 260527Codex: statusStrip1 は Designer の部品をそのまま使い、待機中の初期表示だけを整えます。
        private void InitializeSimulationStatus() =>
            SetStatusStrip("待機中", 0, 1);

        // 260527Codex: status strip 更新を一か所に集め、並列 progress 通知でも UI スレッドへ安全に戻します。
        private void SetStatusStrip(
            string text,
            int value,
            int maximum,
            ProgressBarStyle progressBarStyle = ProgressBarStyle.Blocks)
        {
            if (IsDisposed)
                return;

            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => SetStatusStrip(text, value, maximum, progressBarStyle)));
                return;
            }

            int safeMaximum = Math.Max(1, maximum);
            toolStripProgressBar1.Style = progressBarStyle;
            toolStripProgressBar1.Minimum = 0;
            toolStripProgressBar1.Maximum = safeMaximum;
            toolStripProgressBar1.Value = Math.Clamp(value, 0, safeMaximum);
            toolStripStatusLabel1.Text = text;
        }

        // 260606Claude: 学習は spectrum 数のような整数単位がないので、全体進捗 (0..1) を 0..ProgressScale に拡大して滑らかなバーにします。
        private const int ProgressScale = 1000;

        // 260606Claude: spectrum 生成・モデル学習の経過時間表示用。各操作の開始時に Restart し、状態表示へ付与します。
        private readonly Stopwatch _operationStopwatch = new();

        // 260606Claude: 状態表示に操作開始からの経過時間を付けます。生成・学習の両方で共通に使います。
        private void SetStatusWithElapsed(string text, int value, int maximum) =>
            SetStatusStrip($"{text} (経過 {_operationStopwatch.Elapsed:hh\\:mm\\:ss})", value, maximum);

        // 260902Codex: 最初の件数通知前も、長いpool準備が進行中だと分かる不定進捗アニメーションを表示する。
        private void SetStatusMarqueeWithElapsed(string text) =>
            SetStatusStrip(
                $"{text} (経過 {_operationStopwatch.Elapsed:hh\\:mm\\:ss})",
                0,
                1,
                ProgressBarStyle.Marquee);

        // 260606Claude: 学習進捗をステータスストリップへ反映します。バーは全体進捗、ラベルにモデル名・通し番号・エポックを出します（経過時間は helper が付与）。
        private void ReportTrainingProgress(TrainingProgress progress)
        {
            string epochText = progress.Epoch > 0
                ? $"epoch {progress.Epoch}/{progress.RequestedEpochs}"
                : "準備中";
            SetStatusWithElapsed(
                $"学習中: {progress.ModelName} ({progress.ModelIndex}/{progress.TotalModels}) {epochText}",
                (int)Math.Round(progress.OverallFraction * ProgressScale),
                ProgressScale);
        }

        // 260528Codex: status strip は spectrum 数で毎回更新し、訓練ログは長くなりすぎない間隔に絞ります。
        private void ReportSimulationProgress(SimulationExecutionProgress progress)
        {
            int maximum = progress.TotalSpectrumCount > 0
                ? progress.TotalSpectrumCount
                : progress.TotalJobCount;
            int value = progress.TotalSpectrumCount > 0
                ? progress.CompletedSpectrumCount
                : progress.CompletedJobCount;

            SetStatusWithElapsed(progress.Message, value, maximum);
            if (ShouldLogSimulationProgress(progress))
                TrainLog(FormatSimulationProgressLog(progress));
        }

        // 260902Codex: workerが準備進捗を通知し、UIスレッドでpool数・ファイル数を表示する。
        private void ReportSpectrumPoolPreparationProgress(SpectrumPoolPreparationProgress progress)
        {
            // 260908Codex: 候補の走査では総数や単一のライブタイムが不明なので、件数を表示して動作表示を継続する。
            string liveTimeText = progress.LiveTime > 0
                ? $" ({progress.LiveTime.ToString("G", CultureInfo.InvariantCulture)}秒)"
                : string.Empty;
            string poolText = $"pool {progress.PoolNumber}/{progress.TotalPoolCount}";
            string fileText = progress.FilesToCheck > 0
                ? $", {progress.ItemName} {progress.FilesChecked}/{progress.FilesToCheck}"
                : progress.FilesChecked > 0 ? $", {progress.ItemName} {progress.FilesChecked}件" : string.Empty;
            string statusText = $"準備中: {progress.Phase} {progress.MineralName}{liveTimeText}, {poolText}{fileText}";
            if (!progress.PoolCompleted && progress.FilesToCheck == 0)
                SetStatusMarqueeWithElapsed(statusText);
            else
                SetStatusWithElapsed(
                    statusText,
                    progress.CompletedPoolCount,
                    Math.Max(progress.TotalPoolCount, 1));

            if (!progress.PoolCompleted)
                return;

            if (progress.CompletedPoolCount == 1
                || progress.CompletedPoolCount == progress.TotalPoolCount
                || progress.CompletedPoolCount % 10 == 0)
                TrainLog($"{statusText}");
        }

        // 260528Codex: 1000 spectrum 規模でもログ欄が埋まりすぎないよう、保存進捗は節目だけ残します。
        private static bool ShouldLogSimulationProgress(SimulationExecutionProgress progress) =>
            progress.Kind != SimulationExecutionProgressKind.SpectrumSaved
            || progress.CompletedSpectrumCount <= 5
            || progress.CompletedSpectrumCount == progress.TotalSpectrumCount
            || progress.CompletedSpectrumCount % 10 == 0;

        // 260527Codex: 生成前の manifest 不足状況をログに出し、何を生成する予定かを見えるようにします。
        private void LogSimulationShortages(IReadOnlyList<SpectrumPoolShortage> shortages)
        {
            if (shortages.Count == 0)
            {
                TrainLog("spectrum 生成確認: 不足なし");
                return;
            }

            TrainLog("spectrum 生成確認: 不足あり");
            foreach (var shortage in shortages)
                // 260901Codex: 同じ鉱物の複数条件を区別できるよう、不足ログへ測定時間を含めます。
                TrainLog($"{shortage.MineralName} ({shortage.LiveTime:G}秒): Completed {shortage.CompletedCount}/{shortage.RequiredCount}, 不足 {shortage.MissingCount}");
        }

        // 260527Codex: 進捗ログへ終了コードと経過時間を付け、DTSA-II のどこまで進んだかを追いやすくします。
        private static string FormatSimulationProgressLog(SimulationExecutionProgress progress)
        {
            string message = progress.Message;
            if (progress.ExitCode is int exitCode)
                message += $", exit code {exitCode}";

            if (progress.Elapsed is TimeSpan elapsed)
                message += $", elapsed {elapsed:hh\\:mm\\:ss}";

            return message;
        }

        // 260527Codex: 失敗時の詳細は長くなりすぎないよう、stderr/stdout の先頭だけをログに残します。
        private void LogSimulationFailureDetail(SimulationExecutionResult result)
        {
            if (!string.IsNullOrWhiteSpace(result.ExceptionMessage))
            {
                TrainLog($"DTSA-II 例外: {result.ExceptionMessage}");
                return;
            }

            if (!string.IsNullOrWhiteSpace(result.StandardError))
            {
                TrainLog($"DTSA-II stderr: {TrimSimulationLogDetail(result.StandardError)}");
                return;
            }

            if (!string.IsNullOrWhiteSpace(result.StandardOutput))
                TrainLog($"DTSA-II stdout: {TrimSimulationLogDetail(result.StandardOutput)}");
        }

        // 260527Codex: 外部プロセス出力を訓練ログ欄へ出すときの上限を決め、画面が埋まりすぎないようにします。
        private static string TrimSimulationLogDetail(string value) =>
            value.Length <= 500 ? value : value[..500];

        //分類モデル
        private async void buttonModelTrain_Click(object sender, EventArgs e)
        {
            // 261106Codex: 通常モデル作成も登録済みの検出器で開始する。
            if (!TryResolveDetectorProfile("モデル作成", out var detectorProfile))
                return;

            // 260416Codex: 学習開始も request -> plan -> workflow の流れに揃え、今後の統合実行へつなげます。
            var request = CreateModelCreationRequest(detectorProfile);
            // 261001Codex: 非同期の準備開始前に、選択方式を取得する。
            int? softmaxOcnSeed = radioButtonOcnTraining.Checked ? 42 : null;
            // 261001Codex: 分類では2種類以上の鉱物クラスを選択する必要がある。
            if (request.SelectedMineralSolutions.Count < 2)
            {
                MessageBox.Show(this, "分類する鉱物を2種類以上選択してください。", "モデル作成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string requestValidationMessage = ValidateModelCreationRequest(request, requireDtsaPath: false);
            if (!string.IsNullOrEmpty(requestValidationMessage))
            {
                MessageBox.Show(requestValidationMessage, "エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // 260901Codex: 別プロセスがEMSAを書いている可能性がある間は、Pending項目を復旧しない。
            // 260917Codex: 公開済みスペクトルだけを読み、別アプリによる生成や他モデルの準備との共存を許す。
            if (!SpectrumPoolMutationLease.TryAcquireReadOnly(out var poolMutationLease, out string leaseFailureReason))
            {
                MessageBox.Show(this, leaseFailureReason, "モデル作成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            textBoxModelLog.Clear();
            _operationStopwatch.Restart();
            int trainingPreparationPoolCount = request.SelectedMineralSolutions.Count
                * request.GetEffectiveSpectrumTimeAllocations().Count;
            // 260917Codex: 中断からの復旧も含め、Pending項目はシミュレーション側が管理する。
            // 261103Claude: どの検出器の値の pool で学習したかを、ログだけで後から確かめられるようにする。
            TrainLog(detectorProfile.Describe());
            TrainLog($"学習準備を開始: {trainingPreparationPoolCount} pool の生成完了済み EMSA を確認します。");
            SetStatusMarqueeWithElapsed("学習準備中: 生成完了データ確認");
            buttonModelTrain.Enabled = false;
            buttonRunSpectrumGeneration.Enabled = false;
            checkBoxMeasurementTimePresetB.Enabled = false;

            IReadOnlyList<SpectrumTrainingPool> trainingPools;
            IReadOnlyList<SpectrumPoolShortage> shortages;
            // 260908Codex: 既存の中止ボタンで、学習開始前の準備を停止できるようにする。
            using var preparationCancellationTokenSource = new CancellationTokenSource();
            _modelTrainingCancellationTokenSource = preparationCancellationTokenSource;
            buttonCancel.Enabled = true;
            try
            {
                // 260901Codex: 全時間の厳格な学習pool選択をUIスレッド外で行います。
                var preparationProgress = new Progress<SpectrumPoolPreparationProgress>(ReportSpectrumPoolPreparationProgress);
                // 260908Codex: 復旧と選択でスコープ内のmanifest読込を共用し、各工程をUIとファイルへ記録する。
                // 260917Codex: manifestの修復を保存できるシミュレーション用ワークフローは再利用しない。
                var trainingPoolWorkflow = new SpectrumPoolWorkflow(
                    new SpectrumPoolRepository(new SpectrumConditionKeyBuilder()), _simulationPlanBuilder, persistManifestRepairs: false);
                var preparation = await Task.Run(
                    () => trainingPoolWorkflow.PrepareTrainingPools(
                        request,
                        preparationProgress,
                        preparationCancellationTokenSource.Token,
                        message =>
                        {
                            TrainLog(message);
                            TensorFlowTrainingDebugLog.Write("training_preparation", TensorFlowTrainingDebugLog.Clean(message));
                        }),
                    preparationCancellationTokenSource.Token);
                preparationCancellationTokenSource.Token.ThrowIfCancellationRequested();
                trainingPools = preparation.Pools;
                shortages = preparation.Shortages;
                // 260917Codex: 未完成のシミュレーションファイルを、この学習要求へ採用しない理由を説明する。
                TrainLog("生成完了済みデータの確認が終了しました。生成中・未完了のデータは学習に使用しません。");
            }
            // 260908Codex: ユーザーの中止でモデル作成前に停止し、poolの利用権も確実に解放する。
            catch (OperationCanceledException) when (preparationCancellationTokenSource.IsCancellationRequested)
            {
                TrainLog("学習準備をキャンセルしました。");
                SetStatusWithElapsed("モデル作成: 準備キャンセル", 0, ProgressScale);
                return;
            }
            catch (Exception exception)
            {
                // 260901Codex: 物理ヘッダーや2048ch検証の失敗を、学習開始前のpool確認エラーとして通知します。
                TrainLog($"学習 spectrum pool の確認に失敗しました: {exception.GetType().Name}: {exception.Message}");
                SetStatusWithElapsed("モデル作成: pool確認失敗", 0, ProgressScale);
                MessageBox.Show(
                    this,
                    $"学習 spectrum pool の確認に失敗しました。\r\n\r\n{exception.Message}",
                    "モデル作成",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
            }
            finally
            {
                // 260901Codex: 学習サンプルの選択が固定した時点で、poolの利用権を解放する。
                poolMutationLease!.Dispose();
                // 260908Codex: 後続のモデル学習が独自トークンを設定する前に、準備用トークンを解除する。
                if (ReferenceEquals(_modelTrainingCancellationTokenSource, preparationCancellationTokenSource))
                    _modelTrainingCancellationTokenSource = null;
                buttonCancel.Enabled = false;
                buttonModelTrain.Enabled = true;
                buttonRunSpectrumGeneration.Enabled = true;
                checkBoxMeasurementTimePresetB.Enabled = true;
            }

            // 260507Codex: 学習前に pool manifest の Completed 件数を確認し、不足があれば学習へ進みません。
            if (shortages.Count > 0)
            {
                MessageBox.Show(
                    SpectrumPoolWorkflow.FormatShortageMessage(shortages),
                    "スペクトル不足",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            var trainingPlan = _modelTrainingWorkflow.CreatePlan(request, trainingPools,
                softmaxOcnSeed: softmaxOcnSeed);
            var validationMessage = _modelTrainingWorkflow.Validate(trainingPlan);
            if (validationMessage is not null)
            {
                MessageBox.Show(validationMessage, "エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // 260619Codex: ワークフローに既存モデルフォルダーの置換を許す前に確認する。
            if (Directory.Exists(trainingPlan.ModelOutputFolder))
            {
                string overwriteMessage =
                    $"同じ名前のモデルが既に存在します。\n\n{trainingPlan.ModelOutputFolder}\n\n上書きしてもよいですか？";
                var overwriteResult = MessageBox.Show(
                    this,
                    overwriteMessage,
                    "モデルの上書き確認",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);

                if (overwriteResult != DialogResult.Yes)
                    return;

                trainingPlan = trainingPlan with { AllowOverwriteExistingModel = true };
            }

            // 260511Codex: FormMain にはモデル群の親フォルダを保持し、個別モデル名フォルダは comboBox 側で選ばせます。
            // 261014Codex: workflowと同じ保存先を画面に保持する。
            ModelOutputPath = request.Paths.ResolveModelRootFolder();

            // 260514Codex: モデル作成中だけ中止ボタンから CancellationToken を要求できるようにします。
            using var cancellationTokenSource = new CancellationTokenSource();
            _modelTrainingCancellationTokenSource = cancellationTokenSource;
            buttonModelTrain.Enabled = false;
            // 260527Codex: 学習中も実行ボタンは見せたまま、同時実行だけを避けます。
            buttonRunSpectrumGeneration.Enabled = false;
            // 260901Codex: 学習poolを確定した後に測定時間構成だけ変わる操作を防ぎます。
            checkBoxMeasurementTimePresetB.Enabled = false;
            buttonCancel.Enabled = true;
            // 260901Codex: pool確認から継続している計測を、学習本体の開始表示へ切り替えます。
            SetStatusWithElapsed("モデル作成開始", 0, ProgressScale);
            var trainingProgress = new Progress<TrainingProgress>(ReportTrainingProgress);

            try
            {
                // 260901Codex: 正式昇格した結果だけをモデル一覧へ反映し、想定内の未昇格は警告として表示します。
                var trainingResult = await _modelTrainingWorkflow.RunAsync(trainingPlan, trainingProgress, cancellationTokenSource.Token);
                if (trainingResult.Status == ModelTrainingStatus.NotPromoted)
                {
                    string failureReason = trainingResult.FailureReason!;
                    bool trainingDataLoadFailed = trainingResult.FailureKind == ModelTrainingFailureKind.TrainingDataLoadFailed;
                    TrainLog(trainingDataLoadFailed
                        ? $"モデル作成を中止しました: {failureReason}"
                        : $"モデルは正式保存されませんでした: {failureReason}");
                    // 260902Codex: 読込失敗は一般的な未昇格と区別し、修復対象がログにあることを通知します。
                    SetStatusWithElapsed(
                        trainingDataLoadFailed ? "モデル作成: 学習データ読込失敗" : "モデル作成: 正式保存なし",
                        toolStripProgressBar1.Value,
                        toolStripProgressBar1.Maximum);

                    string message = trainingDataLoadFailed
                        ? $"{failureReason}\r\n\r\n詳細はモデル作成ログを確認してください。"
                        : $"モデルは正式保存されませんでした。\r\n\r\n{failureReason}";
                    if (trainingResult.PreservedArtifactsFolder is not null)
                        message += $"\r\n\r\n未完了成果物の保存先:\r\n{trainingResult.PreservedArtifactsFolder}";

                    MessageBox.Show(
                        this,
                        message,
                        "モデル作成",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                    return;
                }

                if (trainingResult.Status != ModelTrainingStatus.Promoted)
                    throw new InvalidOperationException($"未対応のモデル作成結果です: {trainingResult.Status}");

                // 261001Codex: ユーザーが選択した名前を、検知器の種別やhead学習の失敗から独立させる。
                FormMain?.RefreshModelPathList(request.ModelName);
                SetStatusWithElapsed("モデル作成完了", ProgressScale, ProgressScale);
                // 260930Codex: 定量を省略して保存した分類器も利用できるが、省略は明示する。
                if (trainingResult.CompletionMessage is not null)
                {
                    TrainLog(trainingResult.CompletionMessage);
                    MessageBox.Show(this, trainingResult.CompletionMessage, "モデル作成完了",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested)
            {
                TrainLog("モデル作成をキャンセルしました");
                SetStatusWithElapsed("モデル作成: キャンセル", toolStripProgressBar1.Value, toolStripProgressBar1.Maximum);
            }
            catch (Exception exception)
            {
                // 260827Claude: 学習の予期しない失敗はこれまで未処理例外になっていた。Program に ThreadException /
                //   UnhandledException のハンドラが無いため、スペクトル読み込み中の IOException などでアプリごと落ちる。
                //   ここで受け止めてログ・ステータス・通知へ返し、finally のボタン復旧まで必ず通す。
                TrainLog($"モデル作成に失敗しました: {exception.GetType().Name}: {exception.Message}");
                SetStatusWithElapsed("モデル作成: 失敗", toolStripProgressBar1.Value, toolStripProgressBar1.Maximum);
                MessageBox.Show(
                    this,
                    $"モデル作成に失敗しました。\r\n\r\n{exception.Message}",
                    "モデル作成",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                if (ReferenceEquals(_modelTrainingCancellationTokenSource, cancellationTokenSource))
                    _modelTrainingCancellationTokenSource = null;

                buttonModelTrain.Enabled = true;
                buttonRunSpectrumGeneration.Enabled = true;
                checkBoxMeasurementTimePresetB.Enabled = true;
                buttonCancel.Enabled = false;
            }
        }

        private void buttonToggleAllMinerals_Click(object sender, EventArgs e)
        {
            // 260511Codex: 同じ CheckedListBox への繰り返し参照をローカルにまとめます。
            var mineralsList = checkedListBoxMinerals;
            if (mineralsList.Items.Count == 0)
                return;

            // 260511Codex: 1 箇所だけの helper にせず、一括チェック処理をイベント内で完結させます。
            bool newState = mineralsList.CheckedItems.Count != mineralsList.Items.Count;
            mineralsList.BeginUpdate();
            try
            {
                for (int i = 0; i < mineralsList.Items.Count; i++)
                    mineralsList.SetItemChecked(i, newState);
            }
            finally
            {
                mineralsList.EndUpdate();
            }
        }

        private void GeneratorForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            // 260612Claude: 閉じる操作は破棄せず非表示にするだけなので、後続のクリーンアップが例外を投げても
            // フォームが破棄されず再度開けるよう、先に Cancel と非表示を確定させる。
            e.Cancel = true;
            Visible = false;

            // 260507Codex: 明示リストの設定値だけを保存します。
            SaveUserSettings();
            // 260511Codex: 親を隠すときは子のキャリブレーション画面も破棄せず一緒に隠します。
            _edxCalibrationForm.Visible = false;
            // 260528Claude: 非表示にする際は走行中の組成リスト計算もキャンセルし、再表示時に古い計算結果が UI へ流れ込まないようにします。
            _solutionUpdateCts?.Cancel();
        }

        // 260528Claude: 分解能が変わると候補数が変わるので、組成リストを最新の値で再計算します。重い計算は UpdateSelectedSolution が Task.Run へ逃がし、前回の計算はキャンセルされます。
        private void numericBoxResolution_ValueChanged(object sender, EventArgs e)
        {
            UpdateSelectedSolution();
        }

        // 261107Codex: 中止callbackを非同期に実行し、プロセス停止・回収を待つ間も画面を応答可能に保つ。
        private async void buttonCancel_Click(object sender, EventArgs e)
        {
            // 260514Codex: 既存の中止ボタンから、現在動いている spectrum 生成またはモデル作成へキャンセル要求を送ります。
            if (_simulationCancellationTokenSource is { IsCancellationRequested: false } simulationCancellationTokenSource)
            {
                TrainLog("spectrum 生成のキャンセルを要求しました。");
                buttonCancel.Enabled = false;
                SetStatusMarqueeWithElapsed("spectrum 生成: 停止・保存済みデータ回収中");
                await simulationCancellationTokenSource.CancelAsync();
                return;
            }

            if (_modelTrainingCancellationTokenSource is not { IsCancellationRequested: false } modelTrainingCancellationTokenSource)
                return;

            TrainLog("モデル作成のキャンセルを要求しました。");
            modelTrainingCancellationTokenSource.Cancel();
            buttonCancel.Enabled = false;
        }
    }
}
