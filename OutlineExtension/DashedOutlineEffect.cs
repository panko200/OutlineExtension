using OutlineExtension;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Media;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using Color = System.Windows.Media.Color;

namespace OutlineExtension
{
    // Enumの値を1から明示的に定義
    public enum LineType
    {
        [Display(Name = "実線")] Solid = 1,
        [Display(Name = "点線")] Dotted = 2,
        [Display(Name = "破線")] Dashed = 3,
        [Display(Name = "鎖線")] Chained = 4,
        [Display(Name = "二重線")] Double = 5,
        [Display(Name = "波線")] Wavy = 6
    }

    public enum LineAlignment
    {
        [Display(Name = "テクスチャが手前")] Outer = 1,
        [Display(Name = "両側に渡って")] Both = 2,
        [Display(Name = "テクスチャでクリッピング")] Inner = 3
    }

    public enum StrokePosition
    {
        [Display(Name = "外側")] Outer = 1,
        [Display(Name = "中心")] Center = 2,
        [Display(Name = "内側")] Inner = 3
    }

    [VideoEffect("縁取り（拡張）", ["加工"], ["Dash", "Outline", "Vector", "Double", "Wavy"])]
    internal class OutlineExtensionEffect : VideoEffectBase
    {
        static OutlineExtensionEffect()
        {
            LoadNativeLibrary();
        }

        private static void LoadNativeLibrary()
        {
            try
            {
                var pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (string.IsNullOrEmpty(pluginDir)) return;

                string arch = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.X64 => "win-x64",
                    Architecture.X86 => "win-x86",
                    Architecture.Arm64 => "win-arm64",
                    _ => "win-x64"
                };

                string dllPath = Path.Combine(pluginDir, "runtimes", arch, "native", "libSkiaSharp.dll");

                if (File.Exists(dllPath))
                {
                    NativeLibrary.Load(dllPath);
                }
                else
                {
                    string directPath = Path.Combine(pluginDir, "libSkiaSharp.dll");
                    if (File.Exists(directPath)) NativeLibrary.Load(directPath);
                }
            }
            catch
            {
                // ロード失敗時はフォールバックに任せる
            }
        }

        public override string Label => "縁取り（拡張）";

        [Display(GroupName = "縁取り", Name = "線種", Description = "縁取りの線の種類を指定します。")]
        [EnumComboBox]
        public LineType LineType
        {
            get => _lineType;
            set
            {
                if (Set(ref _lineType, value))
                {
                    // すべての表示制御用プロパティの変更通知をトリガーしてUIバグを完全回避
                    OnPropertyChanged(nameof(IsDashOrChainVisible));
                    OnPropertyChanged(nameof(IsGapLengthVisible));
                    OnPropertyChanged(nameof(IsShortDashVisible));
                    OnPropertyChanged(nameof(IsDoubleLineGapVisible));
                    OnPropertyChanged(nameof(IsWavyVisible));
                    OnPropertyChanged(nameof(IsWavyFillVisible));
                    OnPropertyChanged(nameof(IsPhaseVisible));
                }
            }
        }
        private LineType _lineType = LineType.Solid;

        [Display(GroupName = "縁取り", Name = "線の描画", Description = "元画像（テクスチャ）との前後関係・クリッピングを指定します。")]
        [EnumComboBox]
        public LineAlignment Alignment
        {
            get => _alignment;
            set
            {
                if (Set(ref _alignment, value))
                {
                    OnPropertyChanged(nameof(IsWavyFillVisible));
                }
            }
        }
        private LineAlignment _alignment = LineAlignment.Outer;

        [Display(GroupName = "縁取り", Name = "線の処理", Description = "輪郭に対して線の基準位置をどこに配置するかを指定します。（外側 / 中心 / 内側）")]
        [EnumComboBox]
        public StrokePosition StrokePosition
        {
            get => _strokePosition;
            set
            {
                if (Set(ref _strokePosition, value))
                {
                    OnPropertyChanged(nameof(IsWavyFillVisible));
                }
            }
        }
        private StrokePosition _strokePosition = StrokePosition.Center;

        [Display(GroupName = "縁取り", Name = "太さ", Description = "縁取りの太さを指定します。")]
        [AnimationSlider("F1", "px", 0.1f, 10.0f)]
        public Animation StrokeWidth { get; } = new Animation(3.0f, 0.1f, 1000.0f);

        [Display(GroupName = "縁取り", Name = "オフセット", Description = "縁取りの方向に沿って輪郭をずらします。（外側・中心：＋で外側へ / 内側：＋で内側へ）")]
        [AnimationSlider("F1", "px", -100.0f, 100.0f)]
        public Animation OutlineOffset { get; } = new Animation(0.0f, -1000.0f, 1000.0f);

        [Display(GroupName = "縁取り", Name = "ぼかし", Description = "縁取りをぼかす強さを指定します。")]
        [AnimationSlider("F1", "px", 0.0f, 5.0f)]
        public Animation Blur { get; } = new Animation(0.0f, 0.0f, 1000.0f);

        [Display(GroupName = "縁取り", Name = "色", Description = "縁取りの色を指定します。")]
        [ColorPicker]
        public Color StrokeColor { get => _strokeColor; set => Set(ref _strokeColor, value); }
        private Color _strokeColor = Colors.White;

        // ========================================================
        // YMM4のEnum判定バグ・属性重複エラーを完全に回避するヘルパー
        // ========================================================
        public bool IsDashOrChainVisible => LineType == LineType.Dashed || LineType == LineType.Chained;
        public bool IsGapLengthVisible => LineType == LineType.Dotted || LineType == LineType.Dashed || LineType == LineType.Chained;
        public bool IsShortDashVisible => LineType == LineType.Chained;
        public bool IsDoubleLineGapVisible => LineType == LineType.Double;
        public bool IsWavyVisible => LineType == LineType.Wavy;
        public bool IsWavyFillVisible =>
            LineType == LineType.Wavy &&
            (StrokePosition != StrokePosition.Center || Alignment != LineAlignment.Both);
        public bool IsPhaseVisible => LineType == LineType.Dotted || LineType == LineType.Dashed || LineType == LineType.Chained || LineType == LineType.Wavy;

        // 破線・鎖線設定
        [Display(GroupName = "破線設定", Name = "ダッシュ長", Description = "破線の描画される部分の長さを指定します。")]
        [AnimationSlider("F1", "px", 1.0f, 200.0f)]
        [ShowPropertyEditorWhen(nameof(IsDashOrChainVisible), true)]
        public Animation DashLength { get; } = new Animation(15.0f, 1.0f, 1000.0f);

        [Display(GroupName = "破線設定", Name = "スペース長", Description = "破線や点線の隙間の長さを指定します。")]
        [AnimationSlider("F1", "px", 1.0f, 200.0f)]
        [ShowPropertyEditorWhen(nameof(IsGapLengthVisible), true)]
        public Animation GapLength { get; } = new Animation(10.0f, 1.0f, 1000.0f);

        [Display(GroupName = "破線設定", Name = "短破線長", Description = "鎖線の一点鎖部分（短いダッシュ）の長さを指定します。")]
        [AnimationSlider("F1", "px", 1.0f, 200.0f)]
        [ShowPropertyEditorWhen(nameof(IsShortDashVisible), true)]
        public Animation ShortDashLength { get; } = new Animation(5.0f, 1.0f, 1000.0f);

        // 二重線設定
        [Display(GroupName = "二重線設定", Name = "二重線間隔", Description = "二重線の線と線の間にある隙間の太さを指定します。")]
        [AnimationSlider("F1", "px", 1.0f, 100.0f)]
        [ShowPropertyEditorWhen(nameof(IsDoubleLineGapVisible), true)]
        public Animation DoubleLineGap { get; } = new Animation(4.0f, 1.0f, 500.0f);

        // 波線設定
        [Display(GroupName = "波線設定", Name = "波の振幅", Description = "波の高さ（振幅）を指定します。")]
        [AnimationSlider("F1", "px", 1.0f, 100.0f)]
        [ShowPropertyEditorWhen(nameof(IsWavyVisible), true)]
        public Animation WaveAmplitude { get; } = new Animation(5.0f, 1.0f, 500.0f);

        [Display(GroupName = "波線設定", Name = "波の周波数", Description = "波の細かさを指定します。数値を上げると波が細かくなります。")]
        [AnimationSlider("F1", "", 1.0f, 100.0f)]
        [ShowPropertyEditorWhen(nameof(IsWavyVisible), true)]
        public Animation WaveFrequency { get; } = new Animation(10.0f, 1.0f, 100.0f);

        [Display(GroupName = "波線設定", Name = "波の内側を塗る", Description = "ON：元画像と波線の間を塗りつぶす（波型縁取り） / OFF：一定太さの波線ストロークを描画する")]
        [ToggleSlider]
        [ShowPropertyEditorWhen(nameof(IsWavyFillVisible), true)]
        public bool WaveFillBase { get => _waveFillBase; set => Set(ref _waveFillBase, value); }
        private bool _waveFillBase = false;

        // 位相アニメーション
        [Display(GroupName = "破線・波線設定", Name = "動かす(位相)", Description = "破線や点線、波線の位置をずらします。時間経過でアニメーションさせることで、線を走らせることができます。")]
        [AnimationSlider("F1", "px", -1000.0f, 1000.0f)]
        [ShowPropertyEditorWhen(nameof(IsPhaseVisible), true)]
        public Animation Phase { get; } = new Animation(0.0f, -10000.0f, 10000.0f);

        // 変形設定
        [Display(GroupName = "縁取り / 描画", Name = "X", Description = "縁取りのX座標のずらしを指定します。")]
        [AnimationSlider("F1", "px", -500.0f, 500.0f)]
        public Animation OffsetX { get; } = new Animation(0.0f, -10000.0f, 10000.0f);

        [Display(GroupName = "縁取り / 描画", Name = "Y", Description = "縁取りのY座標のずらしを指定します。")]
        [AnimationSlider("F1", "px", -500.0f, 500.0f)]
        public Animation OffsetY { get; } = new Animation(0.0f, -100000.0f, 10000.0f);

        [Display(GroupName = "縁取り / 描画", Name = "不透明度", Description = "縁取りの不透明度を指定します。")]
        [AnimationSlider("F1", "%", 0.0f, 100.0f)]
        public Animation Opacity { get; } = new Animation(100.0f, 0.0f, 100.0f);

        [Display(GroupName = "縁取り / 描画", Name = "拡大率", Description = "縁取りの拡大率を指定します。")]
        [AnimationSlider("F1", "%", 0.0f, 500.0f)]
        public Animation Scale { get; } = new Animation(100.0f, 0.0f, 100000.0f);

        [Display(GroupName = "縁取り / 描画", Name = "回転角", Description = "縁取りの回転角を指定します。")]
        [AnimationSlider("F1", "°", -360.0f, 360.0f)]
        public Animation Rotation { get; } = new Animation(0.0f, -36000.0f, 36000.0f);

        [Display(GroupName = "縁取り", Name = "元画像を描画", Description = "ON：元画像を描画する / OFF：縁取りのみを描画する")]
        [ToggleSlider]
        public bool DrawOriginal { get => _drawOriginal; set => Set(ref _drawOriginal, value); }
        private bool _drawOriginal = true;

        [Display(GroupName = "縁取り", Name = "角縁取り", Description = "ON：角を尖らせる(Miter) / OFF：角を丸める(Round)")]
        [ToggleSlider]
        public bool MiterJoin { get => _miterJoin; set => Set(ref _miterJoin, value); }
        private bool _miterJoin = false;

        [Display(GroupName = "解析設定", Name = "不透明度閾値", Description = "図形とみなすアルファ値の境界(0-255)")]
        [AnimationSlider("F1", "", 1, 255)]
        public Animation AlphaThreshold { get; } = new Animation(10f, 1f, 255f);

        public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription) => [];
        public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices) => new OutlineExtensionEffectProcessor(devices, this);
        protected override IEnumerable<IAnimatable> GetAnimatables() => [
            StrokeWidth, OutlineOffset, Blur, Opacity, DashLength, GapLength, ShortDashLength, DoubleLineGap, WaveAmplitude, WaveFrequency, Phase, OffsetX, OffsetY, Scale, Rotation, AlphaThreshold
        ];
    }
}