using BitmapToVector;
using BitmapToVector.SkiaSharp;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Numerics;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.DXGI;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using Color = System.Windows.Media.Color;

namespace OutlineExtension
{
    internal class OutlineExtensionEffectProcessor : IVideoEffectProcessor
    {
        private readonly IGraphicsDevicesAndContext _devices;
        private readonly OutlineExtensionEffect _item;
        private ID2D1Image? _input;
        private ID2D1Bitmap1? _cpuReadBitmap;
        private ID2D1Bitmap? _outD2DBitmap;
        private AffineTransform2D? _mapTransformEffect;
        private ID2D1Image? _transformOutput;
        private bool _isEffectReady = false;

        // パスデータキャッシュ用
        private List<SKPath>? _cachedPaths = null;
        private int _cachedWidth = 0;
        private int _cachedHeight = 0;
        private int _cachedAlphaThreshold = -1;
        private uint _cachedHash = 0; // ➔ 【追加】この変数でハッシュを保持します

        public OutlineExtensionEffectProcessor(IGraphicsDevicesAndContext devices, OutlineExtensionEffect item)
        {
            _devices = devices;
            _item = item;
            var d2dContext = _devices.DeviceContext;
            _mapTransformEffect = new AffineTransform2D(d2dContext);
            _transformOutput = _mapTransformEffect.Output;
        }

        public ID2D1Image Output => (_isEffectReady && _transformOutput != null) ? _transformOutput : (_input ?? throw new NullReferenceException("Input is null"));
        public void SetInput(ID2D1Image? input) { _input = input; }

        public DrawDescription Update(EffectDescription effectDescription)
        {
            _isEffectReady = false;
            if (_input == null) return effectDescription.DrawDescription;

            var d2dContext = _devices.DeviceContext;
            var frame = effectDescription.ItemPosition.Frame;
            var length = effectDescription.ItemDuration.Frame;
            var fps = effectDescription.FPS;

            float strokeWidth = (float)_item.StrokeWidth.GetValue(frame, length, fps);
            Color strokeColor = _item.StrokeColor;
            float blur = (float)_item.Blur.GetValue(frame, length, fps);
            float opacity = (float)_item.Opacity.GetValue(frame, length, fps);

            LineType lineType = _item.LineType;
            LineAlignment alignment = _item.Alignment;

            float dashLength = (float)_item.DashLength.GetValue(frame, length, fps);
            float gapLength = (float)_item.GapLength.GetValue(frame, length, fps);
            float shortDashLength = (float)_item.ShortDashLength.GetValue(frame, length, fps);
            float doubleLineGap = (float)_item.DoubleLineGap.GetValue(frame, length, fps);
            float waveAmplitude = (float)_item.WaveAmplitude.GetValue(frame, length, fps);
            float waveFrequency = (float)_item.WaveFrequency.GetValue(frame, length, fps);

            float phase = (float)_item.Phase.GetValue(frame, length, fps);

            float offsetX = (float)_item.OffsetX.GetValue(frame, length, fps);
            float offsetY = (float)_item.OffsetY.GetValue(frame, length, fps);
            float scale = (float)_item.Scale.GetValue(frame, length, fps);
            float rotation = (float)_item.Rotation.GetValue(frame, length, fps);

            bool drawOriginal = _item.DrawOriginal;
            bool miterJoin = _item.MiterJoin;
            int threshold = (int)_item.AlphaThreshold.GetValue(frame, length, fps);

            Vortice.RawRectF rawBounds;
            try { rawBounds = d2dContext.GetImageLocalBounds(_input); } catch { return effectDescription.DrawDescription; }

            int left = (int)Math.Floor(rawBounds.Left);
            int top = (int)Math.Floor(rawBounds.Top);
            int width = (int)Math.Ceiling(rawBounds.Right) - left;
            int height = (int)Math.Ceiling(rawBounds.Bottom) - top;

            if (width <= 0 || height <= 0) return effectDescription.DrawDescription;

            PrepareCpuReadBitmap(d2dContext, width, height, rawBounds);

            var map = _cpuReadBitmap!.Map(MapOptions.Read);
            try
            {
                // 非対称の余白（パディング）を動的に計算して描画
                int padLeft, padTop;
                ProcessOutlineExtension(
                    d2dContext, map, width, height,
                    lineType, alignment, strokeWidth, strokeColor, blur, opacity,
                    dashLength, gapLength, shortDashLength, doubleLineGap, waveAmplitude, waveFrequency,
                    phase, offsetX, offsetY, scale, rotation,
                    drawOriginal, miterJoin, threshold,
                    out padLeft, out padTop
                );

                if (_mapTransformEffect != null && _outD2DBitmap != null)
                {
                    _mapTransformEffect.SetInput(0, _outD2DBitmap, true);
                    _mapTransformEffect.TransformMatrix = Matrix3x2.CreateTranslation(left - padLeft, top - padTop);
                    _isEffectReady = true;
                }
            }
            finally { _cpuReadBitmap.Unmap(); }

            return effectDescription.DrawDescription;
        }

        private void PrepareCpuReadBitmap(ID2D1DeviceContext mainContext, int width, int height, Vortice.RawRectF bounds)
        {
            if (_cpuReadBitmap == null || _cpuReadBitmap.PixelSize.Width != width || _cpuReadBitmap.PixelSize.Height != height)
            {
                _cpuReadBitmap?.Dispose();
                var props = new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, BitmapOptions.CpuRead | BitmapOptions.CannotDraw);
                _cpuReadBitmap = mainContext.CreateBitmap(new SizeI(width, height), IntPtr.Zero, 0, props);
            }

            using (var localContext = _devices.DeviceContext.Device.CreateDeviceContext(DeviceContextOptions.None))
            using (var gpuBitmap = localContext.CreateBitmap(new SizeI(width, height), new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, BitmapOptions.Target)))
            {
                localContext.Target = gpuBitmap;
                localContext.BeginDraw();
                localContext.Clear(new Color4(0, 0, 0, 0));
                localContext.DrawImage(_input, new Vector2(-bounds.Left, -bounds.Top));
                localContext.EndDraw();
                _cpuReadBitmap.CopyFromBitmap(gpuBitmap);
            }
        }


        private unsafe void ProcessOutlineExtension(
            ID2D1DeviceContext context,
            Vortice.Direct2D1.MappedRectangle map,
            int width,
            int height,
            LineType lineType,
            LineAlignment alignment,
            float strokeWidth,
            Color strokeColor,
            float blur,
            float opacity,
            float dashLength,
            float gapLength,
            float shortDashLength,
            float doubleLineGap,
            float waveAmplitude,
            float waveFrequency,
            float phase,
            float offsetX,
            float offsetY,
            float scale,
            float rotation,
            bool drawOriginal,
            bool miterJoin,
            int alphaThreshold,
            out int padLeft,
            out int padTop)
        {
            var srcInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var srcSkBitmap = new SKBitmap();
            srcSkBitmap.InstallPixels(srcInfo, map.Bits, map.Pitch);

            // 【修正後】形状ハッシュによる正確かつ超高速なキャッシュ更新判定
            bool needsRetrace = IsBitmapChanged(map.Bits, map.Pitch, width, height, alphaThreshold);

            if (needsRetrace)
            {
                ClearPathCache();

                using var bwBitmap = new SKBitmap(width, height, SKColorType.Gray8, SKAlphaType.Opaque);
                byte* srcPtr = (byte*)map.Bits;
                byte* dstPtr = (byte*)bwBitmap.GetPixels();
                for (int y = 0; y < height; y++)
                {
                    byte* srcRow = srcPtr + y * map.Pitch;
                    byte* dstRow = dstPtr + y * bwBitmap.RowBytes;
                    for (int x = 0; x < width; x++)
                    {
                        dstRow[x] = srcRow[x * 4 + 3] > alphaThreshold ? (byte)0 : (byte)255;
                    }
                }

                // 曲線フィッティングを完全に有効化
                var param = new PotraceParam
                {
                    AlphaMax = 1.0,
                    OptiCurve = true,
                    OptTolerance = 0.2,
                    TurdSize = 2
                };

                var paths = PotraceSkiaSharp.Trace(param, bwBitmap);
                _cachedPaths = new List<SKPath>(paths);
                _cachedWidth = width;
                _cachedHeight = height;
                _cachedAlphaThreshold = alphaThreshold;
            }

            // 回転、拡大、位置ずれを含むマトリクスの構築
            float pivotX = width / 2f;
            float pivotY = height / 2f;
            float s = scale / 100f;

            var matrix = SKMatrix.CreateScale(s, s, pivotX, pivotY);
            matrix = matrix.PostConcat(SKMatrix.CreateRotationDegrees(rotation, pivotX, pivotY));
            matrix = matrix.PostConcat(SKMatrix.CreateTranslation(offsetX, offsetY));

            // 変形（matrix）が適用される前のローカル空間における最大ストローク太さを正確に予測します
            float maxStrokeLocal;
            if (lineType == LineType.Double)
            {
                // 二重線：片側の最大膨らみは 2 * strokeWidth + doubleLineGap
                maxStrokeLocal = strokeWidth * 2f + doubleLineGap;
            }
            else if (lineType == LineType.Wavy)
            {
                // 波線のy方向の制御点を含めた最大片側起伏幅（約2.5倍と見積もる）
                float waveHalfWidth = waveAmplitude * 2.5f;
                float minPenWidthLocal = 0.5f / Math.Max(0.001f, s);
                maxStrokeLocal = strokeWidth + waveHalfWidth + minPenWidthLocal;
            }
            else
            {
                // 通常線：片側の最大膨らみは strokeWidth
                maxStrokeLocal = strokeWidth;
            }

            float miterLimit = miterJoin ? 2.0f : 1.2f;
            float expandBeforeTransform = maxStrokeLocal * miterLimit;

            // 必要パディング領域を非対称に算出（クリッピング防止）
            SKRect totalBounds = SKRect.Empty;

            if (drawOriginal)
            {
                // 元画像を描画する場合、変形後の元画像の矩形領域を包含します
                SKRect originalBounds = new SKRect(0, 0, width, height);
                totalBounds = matrix.MapRect(originalBounds);
            }

            if (_cachedPaths != null && _cachedPaths.Count > 0)
            {
                foreach (var path in _cachedPaths)
                {
                    SKRect pathBounds = path.Bounds;
                    pathBounds.Inflate(expandBeforeTransform, expandBeforeTransform);

                    SKRect transformedBounds = matrix.MapRect(pathBounds);

                    // 変形された後の絶対空間のバウンディングボックスに対し、等倍でかかるぼかし幅を直接足します
                    float blurExpand = blur * 3.5f + (lineType == LineType.Wavy ? 30.0f : 15.0f);
                    transformedBounds.Inflate(blurExpand, blurExpand);

                    if (totalBounds.IsEmpty)
                    {
                        totalBounds = transformedBounds;
                    }
                    else
                    {
                        totalBounds = SKRect.Union(totalBounds, transformedBounds);
                    }
                }
            }

            // 何も描画するものがない場合のフォールバック
            if (totalBounds.IsEmpty)
            {
                totalBounds = new SKRect(0, 0, width, height);
            }

            // マージン安全幅を +32 px に拡大してパディングに余裕を持たせ、ぼかしの微細な漏れも完璧に吸収します。
            padLeft = (int)Math.Ceiling(Math.Max(0, -totalBounds.Left)) + 32;
            padTop = (int)Math.Ceiling(Math.Max(0, -totalBounds.Top)) + 32;
            int padRight = (int)Math.Ceiling(Math.Max(0, totalBounds.Right - width)) + 32;
            int padBottom = (int)Math.Ceiling(Math.Max(0, totalBounds.Bottom - height)) + 32;

            int outW = width + padLeft + padRight;
            int outH = height + padTop + padBottom;

            using var outBitmap = new SKBitmap(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(outBitmap);
            canvas.Clear(SKColors.Transparent);

            canvas.Save();
            canvas.Translate(padLeft, padTop); // 計算されたパディング分だけ座標空間を移動

            if (_cachedPaths != null && _cachedPaths.Count > 0)
            {
                // 不透明度の適用
                byte alpha = (byte)Math.Clamp(strokeColor.A * (opacity / 100f), 0, 255);
                var skColor = new SKColor(strokeColor.R, strokeColor.G, strokeColor.B, alpha);

                // 線種に応じたPathEffectの生成
                SKPathEffect? mainEffect = null;
                SKPath? wavePath = null;

                try
                {
                    if (lineType == LineType.Dotted)
                    {
                        mainEffect = SKPathEffect.CreateDash([0.01f, gapLength], phase);
                    }
                    else if (lineType == LineType.Dashed)
                    {
                        // 【修正】破線のときは shortDashLength を含めないよう、[dashLength, gapLength] に変更します
                        mainEffect = SKPathEffect.CreateDash([dashLength, gapLength], phase);
                    }
                    else if (lineType == LineType.Chained)
                    {
                        mainEffect = SKPathEffect.CreateDash([dashLength, gapLength, shortDashLength, gapLength], phase);
                    }
                    else if (lineType == LineType.Wavy)
                    {
                        wavePath = new SKPath();
                        float amp = waveAmplitude;
                        float freq = waveFrequency;
                        float advance = 500f / Math.Max(0.1f, freq);

                        // 両側および各アライメントで波リボンの片側最大厚みが strokeWidth に完全一致するよう、
                        // w2 を strokeWidth に設定します（これによりリボン全体の厚みは strokeWidth * 2f になります）
                        float w2 = Math.Max(0.1f, strokeWidth);
                        float ctrlY1_up = w2 + amp * 1.333f;
                        float ctrlY2_up = w2 - amp * 1.333f;
                        float ctrlY1_down = -w2 + amp * 1.333f;
                        float ctrlY2_down = -w2 - amp * 1.333f;

                        wavePath.MoveTo(0, -w2);
                        // 下辺の波（左から右）
                        wavePath.CubicTo(advance * 0.166f, ctrlY1_down, advance * 0.333f, ctrlY1_down, advance * 0.5f, -w2);
                        wavePath.CubicTo(advance * 0.666f, ctrlY2_down, advance * 0.833f, ctrlY2_down, advance, -w2);
                        // 右端を繋ぐ
                        wavePath.LineTo(advance, w2);
                        // 上辺の波（右から左へ戻る）
                        wavePath.CubicTo(advance * 0.833f, ctrlY2_up, advance * 0.666f, ctrlY2_up, advance * 0.5f, w2);
                        wavePath.CubicTo(advance * 0.333f, ctrlY1_up, advance * 0.166f, ctrlY1_up, 0, w2);
                        wavePath.Close();

                        // 開始位置のズレによる波線切れの解決
                        float safePhase = phase % advance;
                        if (safePhase < 0) safePhase += advance;

                        // 【波線切れ・最後が消えるバグの根本解決：2周期結合パス方式】
                        using var shiftedWavePath = new SKPath();

                        using var path1 = new SKPath();
                        var matrix1 = SKMatrix.CreateTranslation(-safePhase, 0);
                        wavePath.Transform(matrix1, path1);
                        shiftedWavePath.AddPath(path1);

                        using var path2 = new SKPath();
                        var matrix2 = SKMatrix.CreateTranslation(advance - safePhase, 0);
                        wavePath.Transform(matrix2, path2);
                        shiftedWavePath.AddPath(path2);

                        mainEffect = SKPathEffect.Create1DPath(shiftedWavePath, advance, 0, SKPath1DPathEffectStyle.Morph);
                    }

                    // 角縁取りフラグ・点線補正用
                    var cap = (lineType == LineType.Dotted) ? SKStrokeCap.Round : (miterJoin ? SKStrokeCap.Square : SKStrokeCap.Round);
                    var join = miterJoin ? SKStrokeJoin.Miter : SKStrokeJoin.Round;

                    // 共通SKPaintインスタンス生成用ヘルパー（個別ペイントの ImageFilter 設定は廃止します）
                    SKPaint CreatePaint(float w, SKPathEffect? effect, SKBlendMode blendMode = SKBlendMode.SrcOver)
                    {
                        var paint = new SKPaint
                        {
                            IsAntialias = true,
                            Style = SKPaintStyle.Stroke,
                            StrokeWidth = w,
                            Color = skColor,
                            PathEffect = effect,
                            StrokeJoin = join,
                            StrokeCap = cap,
                            BlendMode = blendMode
                        };
                        return paint;
                    }

                    // 1. 元画像を描画 (両側・内側は縁取りの下に置くため、このタイミングで描画)
                    if (drawOriginal && (alignment == LineAlignment.Both || alignment == LineAlignment.Inner))
                    {
                        using var originalPaint = new SKPaint { IsAntialias = true };
                        canvas.DrawBitmap(srcSkBitmap, 0, 0, originalPaint);
                    }

                    canvas.Save();
                    var skMatrix = matrix;
                    canvas.Concat(ref skMatrix); // 変形マトリクスを結合

                    // 【ぼかし切れ・四角クリップバグの根本解決：SaveLayer による一括処理】
                    bool isLayerSaved = false;
                    if (blur > 0)
                    {
                        using var blurPaint = new SKPaint
                        {
                            ImageFilter = SKImageFilter.CreateBlur(blur, blur)
                        };
                        canvas.SaveLayer(blurPaint);
                        isLayerSaved = true;
                    }

                    // 【元画像OFF時に内側が露出する不具合の根本解決】
                    // ぼかしエッジの切断面が不自然に途切れないよう、SaveLayer 内部でクリップを適用します。
                    if (alignment == LineAlignment.Inner || alignment == LineAlignment.Outer)
                    {
                        using var clipPath = new SKPath();
                        foreach (var p in _cachedPaths) clipPath.AddPath(p);

                        var op = (alignment == LineAlignment.Inner) ? SKClipOperation.Intersect : SKClipOperation.Difference;
                        canvas.ClipPath(clipPath, op, true);
                    }

                    if (lineType == LineType.Double)
                    {
                        if (alignment == LineAlignment.Both)
                        {
                            // 両側二重線：片側線幅を strokeWidth、隙間を doubleLineGap で Outer と完全に一致させます
                            using var p1 = CreatePaint((strokeWidth * 2f + doubleLineGap) * 2f, mainEffect);
                            using var p2 = CreatePaint(doubleLineGap * 2f, mainEffect, SKBlendMode.Clear);

                            foreach (var path in _cachedPaths)
                            {
                                canvas.DrawPath(path, p1);
                                canvas.DrawPath(path, p2);
                            }
                        }
                        else
                        {
                            // 外側・内側二重線
                            using var p1 = CreatePaint((strokeWidth * 2f + doubleLineGap) * 2f, mainEffect);
                            using var p2 = CreatePaint((strokeWidth + doubleLineGap) * 2f, mainEffect, SKBlendMode.Clear);
                            using var p3 = CreatePaint(strokeWidth * 2f, mainEffect);

                            foreach (var path in _cachedPaths)
                            {
                                canvas.DrawPath(path, p1);
                                canvas.DrawPath(path, p2);
                                canvas.DrawPath(path, p3);
                            }
                        }
                    }
                    else if (lineType == LineType.Wavy)
                    {
                        if (alignment == LineAlignment.Both)
                        {
                            // 両側波線：すでに wavePath 自体が両側対称 of 厚みを持っているので、縮小率に応じて逆数（1.0f / s）で太さを維持して描画
                            float drawWidth = 1.0f / Math.Max(0.001f, s);
                            using var paint = CreatePaint(drawWidth, mainEffect);

                            foreach (var path in _cachedPaths)
                            {
                                canvas.DrawPath(path, paint);
                            }
                        }
                        else
                        {
                            canvas.Save();

                            // 1. 土台を描画（隙間を完璧に埋めるため）
                            float baseWidth = strokeWidth * 2f;
                            if (baseWidth > 0.1f)
                            {
                                using var flatPaint = CreatePaint(baseWidth, null);
                                foreach (var path in _cachedPaths)
                                {
                                    canvas.DrawPath(path, flatPaint);
                                }
                            }

                            // 2. 波線の中心が走る「オフセット線」をベクター生成します
                            using var offsetPaint = new SKPaint
                            {
                                Style = SKPaintStyle.Stroke,
                                StrokeWidth = strokeWidth * 2f,
                                StrokeJoin = miterJoin ? SKStrokeJoin.Miter : SKStrokeJoin.Round,
                                StrokeCap = miterJoin ? SKStrokeCap.Square : SKStrokeCap.Round
                            };

                            using var offsetPath = new SKPath();
                            foreach (var path in _cachedPaths)
                            {
                                using var tempPath = new SKPath();
                                offsetPaint.GetFillPath(path, tempPath);

                                var subPaths = SplitSubPaths(tempPath);
                                if (subPaths.Count > 0)
                                {
                                    // ピクセルサンプリングによる幾何学オフセットパスの自動選別
                                    foreach (var sp in subPaths)
                                    {
                                        if (sp.PointCount > 0)
                                        {
                                            SKPoint pt = sp.GetPoint(0);
                                            int ix = (int)Math.Round(pt.X);
                                            int iy = (int)Math.Round(pt.Y);

                                            bool isInsideImage = false;
                                            if (ix >= 0 && ix < width && iy >= 0 && iy < height)
                                            {
                                                isInsideImage = srcSkBitmap.GetPixel(ix, iy).Alpha > alphaThreshold;
                                            }

                                            if (alignment == LineAlignment.Outer)
                                            {
                                                if (!isInsideImage) // 透明領域（画像の外側 ➔ 穴の内側や外周の外）
                                                {
                                                    offsetPath.AddPath(sp);
                                                }
                                            }
                                            else if (alignment == LineAlignment.Inner)
                                            {
                                                if (isInsideImage) // 不透明領域（画像の内側 ➔ 穴の外側や外周の内）
                                                {
                                                    offsetPath.AddPath(sp);
                                                }
                                            }
                                        }
                                        sp.Dispose();
                                    }
                                }
                                else
                                {
                                    offsetPath.AddPath(tempPath);
                                }
                            }

                            // 3. オフセットされた基準線の上に、対称クローズド波リボンを描画します
                            float drawWidth = 1.0f / Math.Max(0.001f, s);
                            using (var paint = CreatePaint(drawWidth, mainEffect))
                            {
                                canvas.DrawPath(offsetPath, paint);
                            }

                            canvas.Restore();
                        }
                    }
                    else
                    {
                        // 通常の単線描画（実線・点線・破線・鎖線）
                        // 両側（Both）の場合でも片側の最大膨らみ幅（はみ出し）を Outer/Inner と同一に揃えるため、
                        // strokeWidth * 2f の線幅を適用し、見た目の整合性を完璧に保ちます。
                        float drawWidth = strokeWidth * 2f;
                        using var paint = CreatePaint(drawWidth, mainEffect);

                        foreach (var path in _cachedPaths)
                        {
                            canvas.DrawPath(path, paint);
                        }
                    }

                    // ぼかしレイヤーを復元してブレンド
                    if (isLayerSaved)
                    {
                        canvas.Restore();
                    }

                    canvas.Restore();

                    // 2. 元画像を描画 (外側は縁取りの上に重ねるため、このタイミングで描画)
                    if (drawOriginal && alignment == LineAlignment.Outer)
                    {
                        using var originalPaint = new SKPaint { IsAntialias = true };
                        canvas.DrawBitmap(srcSkBitmap, 0, 0, originalPaint);
                    }
                }
                finally
                {
                    mainEffect?.Dispose();
                    wavePath?.Dispose();
                }
            }

            canvas.Restore();

            _outD2DBitmap?.Dispose();
            _outD2DBitmap = context.CreateBitmap(
                new SizeI(outW, outH), outBitmap.GetPixels(), outBitmap.RowBytes,
                new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied))
            );
        }

        private unsafe bool IsBitmapChanged(IntPtr pixels, int pitch, int width, int height, int alphaThreshold)
        {
            // サイズや閾値がそもそも変わっている場合は即再計算
            if (_cachedPaths == null || width != _cachedWidth || height != _cachedHeight || _cachedAlphaThreshold != alphaThreshold)
                return true;

            // DJB2アルゴリズムに基づく超高速アルファチャネルハッシュ
            // 形状に寄与するアルファチャネルのみを走査するため、RGBの色変化によるPotraceの不要な再計算を100%カットし、
            // かつ、1ピクセルレベルの微細な形状変化（瞬きやフェードなど）も確実に検出します。
            uint hash = 5381;
            byte* ptr = (byte*)pixels;

            for (int y = 0; y < height; y++)
            {
                byte* row = ptr + y * pitch;
                for (int x = 0; x < width; x++)
                {
                    // 形状に直接関わるアルファ値（4バイト目）をハッシュに蓄積します
                    byte alpha = row[x * 4 + 3];
                    hash = ((hash << 5) + hash) ^ alpha;
                }
            }

            if (_cachedHash != hash)
            {
                _cachedHash = hash;
                return true;
            }

            return false;
        }

        private static List<SKPath> SplitSubPaths(SKPath source)
        {
            var list = new List<SKPath>();
            using var iterator = source.CreateRawIterator();
            SKPath? currentPath = null;
            var points = new SKPoint[4];

            while (true)
            {
                var verb = iterator.Next(points);
                if (verb == SKPathVerb.Done) break;

                switch (verb)
                {
                    case SKPathVerb.Move:
                        currentPath = new SKPath();
                        currentPath.MoveTo(points[0]);
                        break;
                    case SKPathVerb.Line:
                        currentPath?.LineTo(points[1]);
                        break;
                    case SKPathVerb.Quad:
                        currentPath?.QuadTo(points[1], points[2]);
                        break;
                    case SKPathVerb.Conic:
                        currentPath?.ConicTo(points[1], points[2], iterator.ConicWeight());
                        break;
                    case SKPathVerb.Cubic:
                        currentPath?.CubicTo(points[1], points[2], points[3]);
                        break;
                    case SKPathVerb.Close:
                        if (currentPath != null)
                        {
                            currentPath.Close();
                            list.Add(currentPath);
                            currentPath = null;
                        }
                        break;
                }
            }
            if (currentPath != null)
            {
                currentPath.Close();
                list.Add(currentPath);
            }
            return list;
        }

        private void ClearPathCache()
        {
            if (_cachedPaths != null)
            {
                foreach (var path in _cachedPaths) path.Dispose();
                _cachedPaths = null;
            }
        }

        public void ClearInput() { _input = null; _isEffectReady = false; _mapTransformEffect?.SetInput(0, null, true); }
        public void Dispose()
        {
            _transformOutput?.Dispose(); _transformOutput = null;
            _mapTransformEffect?.Dispose(); _mapTransformEffect = null;
            _cpuReadBitmap?.Dispose(); _cpuReadBitmap = null;
            _outD2DBitmap?.Dispose(); _outD2DBitmap = null;
            ClearPathCache();
        }
    }
}