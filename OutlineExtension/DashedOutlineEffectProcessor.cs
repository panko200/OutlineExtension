using SkiaSharp;
using System;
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

        private readonly OutlineRenderCache _renderCache = new();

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
            float outlineOffset = (float)_item.OutlineOffset.GetValue(frame, length, fps);
            Color strokeColor = _item.StrokeColor;
            float blur = (float)_item.Blur.GetValue(frame, length, fps);
            float opacity = (float)_item.Opacity.GetValue(frame, length, fps);

            LineType lineType = _item.LineType;
            LineAlignment alignment = _item.Alignment;
            StrokePosition strokePosition = _item.StrokePosition;

            float dashLength = (float)_item.DashLength.GetValue(frame, length, fps);
            float gapLength = (float)_item.GapLength.GetValue(frame, length, fps);
            float shortDashLength = (float)_item.ShortDashLength.GetValue(frame, length, fps);
            float doubleLineGap = (float)_item.DoubleLineGap.GetValue(frame, length, fps);
            float waveAmplitude = (float)_item.WaveAmplitude.GetValue(frame, length, fps);
            float waveFrequency = (float)_item.WaveFrequency.GetValue(frame, length, fps);
            bool waveFillBase = _item.WaveFillBase;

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

            PrepareCpuReadBitmap(d2dContext, width, height, left, top);

            var map = _cpuReadBitmap!.Map(MapOptions.Read);
            try
            {
                var srcInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var srcSkBitmap = new SKBitmap();
                srcSkBitmap.InstallPixels(srcInfo, map.Bits, map.Pitch);

                var renderParams = new OutlineRenderParams(
                    LineType: lineType,
                    Alignment: alignment,
                    StrokePosition: strokePosition,
                    StrokeWidth: strokeWidth,
                    OutlineOffset: outlineOffset,
                    StrokeColor: new SKColor(strokeColor.R, strokeColor.G, strokeColor.B, strokeColor.A),
                    Blur: blur,
                    Opacity: opacity,
                    DashLength: dashLength,
                    GapLength: gapLength,
                    ShortDashLength: shortDashLength,
                    DoubleLineGap: doubleLineGap,
                    WaveAmplitude: waveAmplitude,
                    WaveFrequency: waveFrequency,
                    WaveFillBase: waveFillBase,
                    Phase: phase,
                    OffsetX: offsetX,
                    OffsetY: offsetY,
                    Scale: scale,
                    Rotation: rotation,
                    DrawOriginal: drawOriginal,
                    MiterJoin: miterJoin,
                    AlphaThreshold: threshold);

                using var outBitmap = OutlineRenderer.Render(
                    srcSkBitmap, map.Bits, map.Pitch, renderParams, _renderCache,
                    out int padLeft, out int padTop);

                _outD2DBitmap?.Dispose();
                _outD2DBitmap = d2dContext.CreateBitmap(
                    new SizeI(outBitmap.Width, outBitmap.Height), outBitmap.GetPixels(), outBitmap.RowBytes,
                    new BitmapProperties(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied)));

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

        private void PrepareCpuReadBitmap(ID2D1DeviceContext mainContext, int width, int height, int left, int top)
        {
            if (_cpuReadBitmap == null || _cpuReadBitmap.PixelSize.Width != width || _cpuReadBitmap.PixelSize.Height != height)
            {
                _cpuReadBitmap?.Dispose();
                var props = new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, BitmapOptions.CpuRead | BitmapOptions.CannotDraw);
                _cpuReadBitmap = mainContext.CreateBitmap(new SizeI(width, height), IntPtr.Zero, 0, props);
            }

            using var localContext = _devices.DeviceContext.Device.CreateDeviceContext(DeviceContextOptions.None);
            using var gpuBitmap = localContext.CreateBitmap(new SizeI(width, height), new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, BitmapOptions.Target));
            localContext.Target = gpuBitmap;
            localContext.BeginDraw();
            localContext.Clear(new Color4(0, 0, 0, 0));
            localContext.DrawImage(_input!, new Vector2(-left, -top));
            localContext.EndDraw();
            _cpuReadBitmap.CopyFromBitmap(gpuBitmap);
        }

        public void ClearInput() { _input = null; _isEffectReady = false; _mapTransformEffect?.SetInput(0, null, true); }

        public void Dispose()
        {
            _transformOutput?.Dispose(); _transformOutput = null;
            _mapTransformEffect?.Dispose(); _mapTransformEffect = null;
            _cpuReadBitmap?.Dispose(); _cpuReadBitmap = null;
            _outD2DBitmap?.Dispose(); _outD2DBitmap = null;
            _renderCache.Dispose();
        }
    }
}
