using BitmapToVector;
using BitmapToVector.SkiaSharp;
using SkiaSharp;
using System;
using System.Collections.Generic;

namespace OutlineExtension
{
    internal readonly record struct OutlineRenderParams(
        LineType LineType,
        LineAlignment Alignment,
        StrokePosition StrokePosition,
        float StrokeWidth,
        float OutlineOffset,
        SKColor StrokeColor,
        float Blur,
        float Opacity,
        float DashLength,
        float GapLength,
        float ShortDashLength,
        float DoubleLineGap,
        float WaveAmplitude,
        float WaveFrequency,
        bool WaveFillBase,
        float Phase,
        float OffsetX,
        float OffsetY,
        float Scale,
        float Rotation,
        bool DrawOriginal,
        bool MiterJoin,
        int AlphaThreshold);

    internal sealed class OutlineRenderCache : IDisposable
    {
        public List<SKPath>? CachedPaths { get; private set; }
        public SignedDistanceField? CachedSdf { get; private set; }
        public int CachedSdfPad { get; private set; }
        private int _cachedWidth;
        private int _cachedHeight;
        private int _cachedAlphaThreshold = -1;
        private uint _cachedHash;

        public unsafe void EnsureUpdated(IntPtr bgraPixels, int pitch, int width, int height, int alphaThreshold, int requiredSdfPad)
        {
            uint hash = ComputeAlphaHash(bgraPixels, pitch, width, height);

            bool shapeChanged =
                CachedPaths == null ||
                CachedSdf == null ||
                width != _cachedWidth ||
                height != _cachedHeight ||
                alphaThreshold != _cachedAlphaThreshold ||
                hash != _cachedHash;

            if (shapeChanged)
            {
                ClearPaths();

                using var bwBitmap = new SKBitmap(width, height, SKColorType.Gray8, SKAlphaType.Opaque);
                byte* srcPtr = (byte*)bgraPixels;
                byte* dstPtr = (byte*)bwBitmap.GetPixels();
                for (int y = 0; y < height; y++)
                {
                    byte* srcRow = srcPtr + y * pitch;
                    byte* dstRow = dstPtr + y * bwBitmap.RowBytes;
                    for (int x = 0; x < width; x++)
                    {
                        dstRow[x] = srcRow[x * 4 + 3] >= alphaThreshold ? (byte)0 : (byte)255;
                    }
                }

                var param = new PotraceParam
                {
                    AlphaMax = 1.0,
                    OptiCurve = true,
                    OptTolerance = 0.2,
                    TurdSize = 2
                };

                CachedPaths = new List<SKPath>(PotraceSkiaSharp.Trace(param, bwBitmap));
                _cachedWidth = width;
                _cachedHeight = height;
                _cachedAlphaThreshold = alphaThreshold;
                _cachedHash = hash;

                int newPad = Math.Max(64, ((requiredSdfPad + 63) / 64) * 64);
                CachedSdf = SignedDistanceField.Build(bgraPixels, pitch, width, height, alphaThreshold, newPad);
                CachedSdfPad = newPad;
            }
            else if (requiredSdfPad > CachedSdfPad)
            {
                int newPad = Math.Max(64, ((requiredSdfPad + 63) / 64) * 64);
                CachedSdf = SignedDistanceField.Build(bgraPixels, pitch, width, height, alphaThreshold, newPad);
                CachedSdfPad = newPad;
            }
        }

        private static unsafe uint ComputeAlphaHash(IntPtr pixels, int pitch, int width, int height)
        {
            uint hash = 5381;
            byte* ptr = (byte*)pixels;
            for (int y = 0; y < height; y++)
            {
                byte* row = ptr + y * pitch;
                for (int x = 0; x < width; x++)
                {
                    hash = ((hash << 5) + hash) ^ row[x * 4 + 3];
                }
            }
            return hash;
        }

        private void ClearPaths()
        {
            if (CachedPaths != null)
            {
                foreach (var p in CachedPaths) p.Dispose();
                CachedPaths = null;
            }
        }

        public void Dispose()
        {
            ClearPaths();
            CachedSdf = null;
        }
    }

    internal static class OutlineRenderer
    {
        public static SKBitmap Render(
            SKBitmap srcSkBitmap,
            IntPtr srcBits,
            int srcPitch,
            in OutlineRenderParams p,
            OutlineRenderCache cache,
            out int padLeft,
            out int padTop)
        {
            int width = srcSkBitmap.Width;
            int height = srcSkBitmap.Height;

            float sign = (p.StrokePosition == StrokePosition.Inner ||
                          (p.StrokePosition == StrokePosition.Center && p.Alignment == LineAlignment.Inner))
                ? -1f : 1f;
            float signedOffset = p.OutlineOffset * sign;

            float maxOutwardReach = ComputeMaxOutwardReach(p, signedOffset);
            int requiredSdfPad = Math.Max(16, (int)MathF.Ceiling(maxOutwardReach + 16f));

            cache.EnsureUpdated(srcBits, srcPitch, width, height, p.AlphaThreshold, requiredSdfPad);
            var sdf = cache.CachedSdf!;
            var cachedPaths = cache.CachedPaths;

            float pivotX = width / 2f;
            float pivotY = height / 2f;
            float s = p.Scale / 100f;

            var matrix = SKMatrix.CreateScale(s, s, pivotX, pivotY);
            matrix = matrix.PostConcat(SKMatrix.CreateRotationDegrees(p.Rotation, pivotX, pivotY));
            matrix = matrix.PostConcat(SKMatrix.CreateTranslation(p.OffsetX, p.OffsetY));

            float miterLimit = p.MiterJoin ? 2.5f : 1.15f;
            float expandBeforeTransform = MathF.Max(0f, maxOutwardReach) * miterLimit + 4f;

            SKRect totalBounds = p.DrawOriginal ? new SKRect(0, 0, width, height) : SKRect.Empty;

            if (cachedPaths != null && cachedPaths.Count > 0)
            {
                float blurExpand = p.Blur * 3.5f + (p.LineType == LineType.Wavy ? 24f : 16f);
                foreach (var path in cachedPaths)
                {
                    SKRect pathBounds = path.Bounds;
                    pathBounds.Inflate(expandBeforeTransform, expandBeforeTransform);
                    SKRect transformedBounds = matrix.MapRect(pathBounds);
                    transformedBounds.Inflate(blurExpand, blurExpand);

                    totalBounds = totalBounds.IsEmpty ? transformedBounds : SKRect.Union(totalBounds, transformedBounds);
                }
            }

            if (totalBounds.IsEmpty)
            {
                totalBounds = new SKRect(0, 0, width, height);
            }

            padLeft = (int)Math.Ceiling(Math.Max(0, -totalBounds.Left)) + 24;
            padTop = (int)Math.Ceiling(Math.Max(0, -totalBounds.Top)) + 24;
            int padRight = (int)Math.Ceiling(Math.Max(0, totalBounds.Right - width)) + 24;
            int padBottom = (int)Math.Ceiling(Math.Max(0, totalBounds.Bottom - height)) + 24;

            int outW = width + padLeft + padRight;
            int outH = height + padTop + padBottom;

            var outBitmap = new SKBitmap(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(outBitmap);
            canvas.Clear(SKColors.Transparent);

            byte finalAlpha = (byte)Math.Clamp(p.StrokeColor.Alpha * (p.Opacity / 100f), 0, 255);
            bool shouldDrawOutline = sdf.HasForeground && s > 0.001f && finalAlpha > 0 && p.StrokeWidth > 0f;

            SKBitmap? outlineBitmap = null;
            if (shouldDrawOutline)
            {
                outlineBitmap = RenderOutlineLayer(
                    srcSkBitmap, sdf, cachedPaths, p, signedOffset,
                    matrix, padLeft, padTop, outW, outH, s);
            }

            try
            {
                if (p.Alignment == LineAlignment.Outer)
                {
                    DrawOutlineLayer(canvas, outlineBitmap, finalAlpha, p.Blur);
                    if (p.DrawOriginal)
                    {
                        using var origPaint = new SKPaint { IsAntialias = true };
                        canvas.DrawBitmap(srcSkBitmap, padLeft, padTop, origPaint);
                    }
                }
                else
                {
                    if (p.DrawOriginal)
                    {
                        using var origPaint = new SKPaint { IsAntialias = true };
                        canvas.DrawBitmap(srcSkBitmap, padLeft, padTop, origPaint);
                    }
                    DrawOutlineLayer(canvas, outlineBitmap, finalAlpha, p.Blur);
                }
            }
            finally
            {
                outlineBitmap?.Dispose();
            }

            return outBitmap;
        }

        private static float ComputeMaxOutwardReach(in OutlineRenderParams p, float signedOffset)
        {
            float baseReach = p.LineType switch
            {
                LineType.Double => (p.StrokePosition == StrokePosition.Outer || (p.StrokePosition == StrokePosition.Center && p.Alignment == LineAlignment.Outer))
                    ? signedOffset + p.StrokeWidth * 2f + p.DoubleLineGap
                    : (p.StrokePosition == StrokePosition.Center && p.Alignment == LineAlignment.Both)
                        ? signedOffset + p.StrokeWidth + p.DoubleLineGap * 0.5f
                        : signedOffset,
                LineType.Wavy => p.StrokePosition switch
                {
                    StrokePosition.Outer => signedOffset + p.StrokeWidth + p.WaveAmplitude * 2f,
                    StrokePosition.Center => (p.WaveFillBase && p.Alignment == LineAlignment.Outer)
                        ? signedOffset + p.StrokeWidth + p.WaveAmplitude * 2f
                        : signedOffset + p.StrokeWidth + p.WaveAmplitude,
                    StrokePosition.Inner => signedOffset + p.WaveAmplitude,
                    _ => signedOffset + p.StrokeWidth + p.WaveAmplitude * 2f
                },
                _ => p.StrokePosition == StrokePosition.Inner
                    ? signedOffset
                    : signedOffset + p.StrokeWidth
            };

            return MathF.Max(0f, baseReach);
        }

        private static void DrawOutlineLayer(SKCanvas canvas, SKBitmap? outlineBitmap, byte finalAlpha, float blur)
        {
            if (outlineBitmap == null || finalAlpha == 0) return;

            using var paint = new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(255, 255, 255, finalAlpha),
                ImageFilter = blur > 0f ? SKImageFilter.CreateBlur(blur, blur) : null
            };
            canvas.DrawBitmap(outlineBitmap, 0, 0, paint);
        }

        private static SKBitmap RenderOutlineLayer(
            SKBitmap srcSkBitmap,
            SignedDistanceField sdf,
            List<SKPath>? cachedPaths,
            in OutlineRenderParams p,
            float signedOffset,
            in SKMatrix matrix,
            int padLeft,
            int padTop,
            int outW,
            int outH,
            float scaleFactor)
        {
            var outlineBitmap = new SKBitmap(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var outlineCanvas = new SKCanvas(outlineBitmap);
            outlineCanvas.Clear(SKColors.Transparent);

            var opaqueColor = new SKColor(p.StrokeColor.Red, p.StrokeColor.Green, p.StrokeColor.Blue, 255);

            bool isTransformed =
                MathF.Abs(p.OffsetX) > 1e-4f ||
                MathF.Abs(p.OffsetY) > 1e-4f ||
                MathF.Abs(p.Scale - 100f) > 1e-4f ||
                MathF.Abs(p.Rotation) > 1e-4f;
            bool isZeroOffset = MathF.Abs(p.OutlineOffset) < 0.01f;
            bool outerBleed = p.Alignment == LineAlignment.Outer && p.DrawOriginal && !isTransformed && isZeroOffset;
            bool innerBleed = p.Alignment == LineAlignment.Inner && !isTransformed && isZeroOffset;
            bool clipByTexture = p.Alignment == LineAlignment.Inner && (p.DrawOriginal || !isTransformed);
            bool clipToLocalInside = p.Alignment == LineAlignment.Inner && !p.DrawOriginal && isTransformed;
            bool clipToLocalOutside = p.Alignment == LineAlignment.Outer && (!p.DrawOriginal || isTransformed) && p.StrokePosition == StrokePosition.Center && isZeroOffset;

            outlineCanvas.Save();
            outlineCanvas.Translate(padLeft, padTop);
            var m = matrix;
            outlineCanvas.Concat(ref m);

            switch (p.LineType)
            {
                case LineType.Solid:
                    RenderSolid(outlineBitmap, outlineCanvas, sdf, cachedPaths, p, signedOffset, outerBleed, innerBleed, isZeroOffset, matrix, padLeft, padTop, scaleFactor, opaqueColor);
                    break;

                case LineType.Double:
                    RenderDouble(outlineBitmap, outlineCanvas, sdf, cachedPaths, p, signedOffset, outerBleed, innerBleed, isZeroOffset, matrix, padLeft, padTop, scaleFactor, opaqueColor);
                    break;

                case LineType.Dotted:
                    RenderDotted(outlineCanvas, sdf, p, signedOffset, outerBleed, innerBleed, opaqueColor);
                    break;

                case LineType.Dashed:
                case LineType.Chained:
                    RenderDashedOrChained(outlineCanvas, sdf, cachedPaths, p, signedOffset, outerBleed, innerBleed, opaqueColor);
                    break;

                case LineType.Wavy:
                    RenderWavy(outlineBitmap, outlineCanvas, sdf, p, signedOffset, outerBleed, innerBleed, matrix, padLeft, padTop, scaleFactor, opaqueColor);
                    break;
            }

            outlineCanvas.Restore();

            if (clipToLocalOutside)
            {
                ApplySdfThresholdMask(outlineBitmap, padLeft, padTop, matrix, sdf, scaleFactor, minDist: 0f, maxDist: float.PositiveInfinity);
            }
            else if (clipToLocalInside)
            {
                ApplySdfThresholdMask(outlineBitmap, padLeft, padTop, matrix, sdf, scaleFactor, minDist: float.NegativeInfinity, maxDist: 0f);
            }
            else if (clipByTexture)
            {
                using var maskPaint = new SKPaint
                {
                    IsAntialias = true,
                    BlendMode = SKBlendMode.DstIn
                };
                outlineCanvas.DrawBitmap(srcSkBitmap, padLeft, padTop, maskPaint);
            }

            return outlineBitmap;
        }

        private static void RenderSolid(
            SKBitmap outlineBitmap,
            SKCanvas outlineCanvas,
            SignedDistanceField sdf,
            List<SKPath>? cachedPaths,
            in OutlineRenderParams p,
            float signedOffset,
            bool outerBleed,
            bool innerBleed,
            bool isZeroOffset,
            in SKMatrix matrix,
            int padLeft,
            int padTop,
            float scaleFactor,
            SKColor opaqueColor)
        {
            (float min, float max) band = p.StrokePosition switch
            {
                StrokePosition.Outer => (outerBleed ? -4.0f : signedOffset, signedOffset + p.StrokeWidth),
                StrokePosition.Center => (
                    outerBleed ? MathF.Min(-4.0f, signedOffset - p.StrokeWidth) : signedOffset - p.StrokeWidth,
                    innerBleed ? MathF.Max(4.0f, signedOffset + p.StrokeWidth) : signedOffset + p.StrokeWidth),
                StrokePosition.Inner => (signedOffset - p.StrokeWidth, innerBleed ? 4.0f : signedOffset),
                _ => (signedOffset - p.StrokeWidth, signedOffset + p.StrokeWidth)
            };

            RenderSdfBands(outlineBitmap, padLeft, padTop, matrix, sdf, scaleFactor, [band], opaqueColor);

            if (p.MiterJoin && cachedPaths != null && cachedPaths.Count > 0)
            {
                if (isZeroOffset)
                {
                    outlineCanvas.Save();
                    if (p.StrokePosition == StrokePosition.Outer && !outerBleed)
                    {
                        ApplyPathsClip(outlineCanvas, cachedPaths, SKClipOperation.Difference);
                    }
                    else if (p.StrokePosition == StrokePosition.Inner && !innerBleed)
                    {
                        ApplyPathsClip(outlineCanvas, cachedPaths, SKClipOperation.Intersect);
                    }

                    using var miterPaint = CreateStrokePaint(p.StrokeWidth * 2f, opaqueColor, miterJoin: true, null);
                    foreach (var path in cachedPaths)
                    {
                        outlineCanvas.DrawPath(path, miterPaint);
                    }
                    outlineCanvas.Restore();
                }
                else if (p.StrokePosition != StrokePosition.Inner && signedOffset + p.StrokeWidth > 0f)
                {
                    // Add sharp miter corners at outer offset distance, masked to band inner edge
                    float outerRadius = signedOffset + p.StrokeWidth;
                    float minDist = outerBleed
                        ? float.NegativeInfinity
                        : (p.StrokePosition == StrokePosition.Center ? signedOffset - p.StrokeWidth : signedOffset);
                    using var tempBitmap = new SKBitmap(outlineBitmap.Width, outlineBitmap.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                    using (var tempCanvas = new SKCanvas(tempBitmap))
                    {
                        tempCanvas.Clear(SKColors.Transparent);
                        tempCanvas.Translate(padLeft, padTop);
                        var m = matrix;
                        tempCanvas.Concat(ref m);

                        using var miterPaint = CreateStrokePaint(outerRadius * 2f, opaqueColor, miterJoin: true, null);
                        foreach (var path in cachedPaths)
                        {
                            tempCanvas.DrawPath(path, miterPaint);
                        }
                    }
                    ApplySdfThresholdMask(tempBitmap, padLeft, padTop, matrix, sdf, scaleFactor, minDist: minDist, maxDist: float.PositiveInfinity);
                    using var blendPaint = new SKPaint();
                    outlineCanvas.Save();
                    outlineCanvas.ResetMatrix();
                    outlineCanvas.DrawBitmap(tempBitmap, 0, 0, blendPaint);
                    outlineCanvas.Restore();
                }
            }
        }

        private static void RenderDouble(
            SKBitmap outlineBitmap,
            SKCanvas outlineCanvas,
            SignedDistanceField sdf,
            List<SKPath>? cachedPaths,
            in OutlineRenderParams p,
            float signedOffset,
            bool outerBleed,
            bool innerBleed,
            bool isZeroOffset,
            in SKMatrix matrix,
            int padLeft,
            int padTop,
            float scaleFactor,
            SKColor opaqueColor)
        {
            bool isOuterDouble = p.StrokePosition == StrokePosition.Outer || (p.StrokePosition == StrokePosition.Center && p.Alignment == LineAlignment.Outer);
            bool isInnerDouble = p.StrokePosition == StrokePosition.Inner || (p.StrokePosition == StrokePosition.Center && p.Alignment == LineAlignment.Inner);

            (float min, float max)[] bands;
            if (isOuterDouble)
            {
                bands =
                [
                    (outerBleed ? -4.0f : signedOffset, signedOffset + p.StrokeWidth),
                    (signedOffset + p.StrokeWidth + p.DoubleLineGap, signedOffset + p.StrokeWidth * 2f + p.DoubleLineGap)
                ];
            }
            else if (isInnerDouble)
            {
                bands =
                [
                    (signedOffset - p.StrokeWidth, innerBleed ? 4.0f : signedOffset),
                    (signedOffset - p.StrokeWidth * 2f - p.DoubleLineGap, signedOffset - p.StrokeWidth - p.DoubleLineGap)
                ];
            }
            else
            {
                bands =
                [
                    (signedOffset - p.DoubleLineGap * 0.5f - p.StrokeWidth, signedOffset - p.DoubleLineGap * 0.5f),
                    (signedOffset + p.DoubleLineGap * 0.5f, signedOffset + p.DoubleLineGap * 0.5f + p.StrokeWidth)
                ];
            }

            RenderSdfBands(outlineBitmap, padLeft, padTop, matrix, sdf, scaleFactor, bands, opaqueColor);

            if (p.MiterJoin && cachedPaths != null && cachedPaths.Count > 0 && isZeroOffset)
            {
                outlineCanvas.SaveLayer();
                if (isOuterDouble && !outerBleed)
                {
                    ApplyPathsClip(outlineCanvas, cachedPaths, SKClipOperation.Difference);
                }
                else if (isInnerDouble && !innerBleed)
                {
                    ApplyPathsClip(outlineCanvas, cachedPaths, SKClipOperation.Intersect);
                }

                if (!isOuterDouble && !isInnerDouble)
                {
                    using var p1 = CreateStrokePaint(p.StrokeWidth * 2f + p.DoubleLineGap, opaqueColor, miterJoin: true, null);
                    using var p2 = CreateStrokePaint(p.DoubleLineGap, opaqueColor, miterJoin: true, null, SKBlendMode.Clear);
                    foreach (var path in cachedPaths) outlineCanvas.DrawPath(path, p1);
                    foreach (var path in cachedPaths) outlineCanvas.DrawPath(path, p2);
                }
                else
                {
                    using var p1 = CreateStrokePaint((p.StrokeWidth * 2f + p.DoubleLineGap) * 2f, opaqueColor, miterJoin: true, null);
                    using var p2 = CreateStrokePaint((p.StrokeWidth + p.DoubleLineGap) * 2f, opaqueColor, miterJoin: true, null, SKBlendMode.Clear);
                    using var p3 = CreateStrokePaint(p.StrokeWidth * 2f, opaqueColor, miterJoin: true, null);
                    foreach (var path in cachedPaths) outlineCanvas.DrawPath(path, p1);
                    foreach (var path in cachedPaths) outlineCanvas.DrawPath(path, p2);
                    foreach (var path in cachedPaths) outlineCanvas.DrawPath(path, p3);
                }

                outlineCanvas.Restore();
            }
        }

        private static void RenderDotted(
            SKCanvas outlineCanvas,
            SignedDistanceField sdf,
            in OutlineRenderParams p,
            float signedOffset,
            bool outerBleed,
            bool innerBleed,
            SKColor opaqueColor)
        {
            float dCenter;
            float dotDiameter;
            switch (p.StrokePosition)
            {
                case StrokePosition.Outer:
                    dCenter = outerBleed ? (p.StrokeWidth - 1.0f) * 0.5f : signedOffset + p.StrokeWidth * 0.5f;
                    dotDiameter = outerBleed ? p.StrokeWidth + 1.0f : p.StrokeWidth;
                    break;
                case StrokePosition.Center:
                    if (outerBleed && p.StrokeWidth < 2.0f)
                    {
                        dCenter = (p.StrokeWidth - 2.0f) * 0.5f;
                        dotDiameter = p.StrokeWidth + 2.0f;
                    }
                    else
                    {
                        dCenter = signedOffset;
                        dotDiameter = p.StrokeWidth * 2f;
                    }
                    break;
                case StrokePosition.Inner:
                    dCenter = innerBleed ? (-p.StrokeWidth + 1.0f) * 0.5f : signedOffset - p.StrokeWidth * 0.5f;
                    dotDiameter = innerBleed ? p.StrokeWidth + 1.0f : p.StrokeWidth;
                    break;
                default:
                    dCenter = signedOffset;
                    dotDiameter = p.StrokeWidth * 2f;
                    break;
            }

            float radius = dotDiameter * 0.5f;
            if (radius <= 0.05f) return;

            var loops = sdf.ExtractContours(dCenter);
            if (loops.Count == 0) return;

            using var fillPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = opaqueColor
            };

            float spacing = MathF.Max(1.0f, p.GapLength);
            foreach (var loop in loops)
            {
                var pts = WavyPathBuilder.SampleLoopEquidistant(loop, spacing, p.Phase);
                foreach (var pt in pts)
                {
                    outlineCanvas.DrawCircle(pt, radius, fillPaint);
                }
            }
        }

        private static void RenderDashedOrChained(
            SKCanvas outlineCanvas,
            SignedDistanceField sdf,
            List<SKPath>? cachedPaths,
            in OutlineRenderParams p,
            float signedOffset,
            bool outerBleed,
            bool innerBleed,
            SKColor opaqueColor)
        {
            float dCenter;
            float drawWidth;
            switch (p.StrokePosition)
            {
                case StrokePosition.Outer:
                    dCenter = outerBleed ? (p.StrokeWidth - 1.5f) * 0.5f : signedOffset + p.StrokeWidth * 0.5f;
                    drawWidth = outerBleed ? p.StrokeWidth + 1.5f : p.StrokeWidth;
                    break;
                case StrokePosition.Center:
                    if (outerBleed && p.StrokeWidth < 2.0f)
                    {
                        dCenter = (p.StrokeWidth - 2.0f) * 0.5f;
                        drawWidth = p.StrokeWidth + 2.0f;
                    }
                    else if (innerBleed && p.StrokeWidth < 2.0f)
                    {
                        dCenter = (-p.StrokeWidth + 2.0f) * 0.5f;
                        drawWidth = p.StrokeWidth + 2.0f;
                    }
                    else
                    {
                        dCenter = signedOffset;
                        drawWidth = p.StrokeWidth * 2f;
                    }
                    break;
                case StrokePosition.Inner:
                    dCenter = innerBleed ? (-p.StrokeWidth + 1.5f) * 0.5f : signedOffset - p.StrokeWidth * 0.5f;
                    drawWidth = innerBleed ? p.StrokeWidth + 1.5f : p.StrokeWidth;
                    break;
                default:
                    dCenter = signedOffset;
                    drawWidth = p.StrokeWidth * 2f;
                    break;
            }

            if (drawWidth <= 0.05f) return;

            float[] intervals = p.LineType == LineType.Dashed
                ? [MathF.Max(0.1f, p.DashLength), MathF.Max(0.1f, p.GapLength)]
                : [MathF.Max(0.1f, p.DashLength), MathF.Max(0.1f, p.GapLength), MathF.Max(0.1f, p.ShortDashLength), MathF.Max(0.1f, p.GapLength)];

            using var dashEffect = SKPathEffect.CreateDash(intervals, p.Phase);
            using var paint = CreateStrokePaint(drawWidth, opaqueColor, p.MiterJoin, dashEffect);

            if (p.MiterJoin && MathF.Abs(dCenter) < 0.25f && cachedPaths != null && cachedPaths.Count > 0)
            {
                foreach (var path in cachedPaths)
                {
                    outlineCanvas.DrawPath(path, paint);
                }
            }
            else
            {
                var loops = sdf.ExtractContours(dCenter);
                if (loops.Count > 0)
                {
                    using var smoothPath = SignedDistanceField.BuildSmoothPath(loops);
                    outlineCanvas.DrawPath(smoothPath, paint);
                }
            }
        }

        private static void RenderWavy(
            SKBitmap outlineBitmap,
            SKCanvas outlineCanvas,
            SignedDistanceField sdf,
            in OutlineRenderParams p,
            float signedOffset,
            bool outerBleed,
            bool innerBleed,
            in SKMatrix matrix,
            int padLeft,
            int padTop,
            float scaleFactor,
            SKColor opaqueColor)
        {
            bool canFill = p.WaveFillBase && (p.StrokePosition != StrokePosition.Center || p.Alignment != LineAlignment.Both);
            if (!canFill)
            {
                float dBase;
                float drawWidth;
                switch (p.StrokePosition)
                {
                    case StrokePosition.Center:
                        dBase = signedOffset;
                        drawWidth = p.StrokeWidth * 2f;
                        break;
                    case StrokePosition.Outer:
                        dBase = signedOffset + p.WaveAmplitude + p.StrokeWidth * 0.5f - (outerBleed ? 0.5f : 0f);
                        drawWidth = p.StrokeWidth + (outerBleed ? 1.0f : 0f);
                        break;
                    case StrokePosition.Inner:
                        dBase = signedOffset - p.WaveAmplitude - p.StrokeWidth * 0.5f + (innerBleed ? 0.5f : 0f);
                        drawWidth = p.StrokeWidth + (innerBleed ? 1.0f : 0f);
                        break;
                    default:
                        dBase = signedOffset;
                        drawWidth = p.StrokeWidth * 2f;
                        break;
                }

                var loops = sdf.ExtractContours(dBase);
                WavyPathBuilder.DrawWavyStroke(outlineCanvas, loops, sdf, drawWidth, p.WaveAmplitude, p.WaveFrequency, p.Phase, opaqueColor);
            }
            else
            {
                bool fillOutward = p.StrokePosition == StrokePosition.Outer || (p.StrokePosition == StrokePosition.Center && p.Alignment != LineAlignment.Inner);
                if (fillOutward)
                {
                    float dMin = outerBleed ? -4.0f : signedOffset;
                    float dTrough = signedOffset + p.StrokeWidth;

                    RenderSdfBands(outlineBitmap, padLeft, padTop, matrix, sdf, scaleFactor, [(dMin, dTrough)], opaqueColor);

                    var loops = sdf.ExtractContours(dTrough);
                    WavyPathBuilder.DrawWavyFilledLobes(outlineCanvas, loops, sdf, p.WaveAmplitude, p.WaveFrequency, p.Phase, normalSign: +1f, opaqueColor);
                }
                else
                {
                    float dMax = innerBleed ? 4.0f : signedOffset;
                    float dTrough = signedOffset - p.StrokeWidth;

                    RenderSdfBands(outlineBitmap, padLeft, padTop, matrix, sdf, scaleFactor, [(dTrough, dMax)], opaqueColor);

                    var loops = sdf.ExtractContours(dTrough);
                    WavyPathBuilder.DrawWavyFilledLobes(outlineCanvas, loops, sdf, p.WaveAmplitude, p.WaveFrequency, p.Phase, normalSign: -1f, opaqueColor);
                }
            }
        }

        private static unsafe void RenderSdfBands(
            SKBitmap target,
            int padLeft,
            int padTop,
            in SKMatrix matrix,
            SignedDistanceField sdf,
            float scaleFactor,
            (float min, float max)[] bands,
            SKColor opaqueColor)
        {
            if (bands.Length == 0) return;

            var fullMatrix = matrix.PostConcat(SKMatrix.CreateTranslation(padLeft, padTop));
            if (!fullMatrix.TryInvert(out var inv)) return;

            float maxBandOut = 2f;
            foreach (var (bMin, bMax) in bands)
            {
                if (bMax > bMin && bMax > maxBandOut) maxBandOut = bMax;
            }

            var localBounds = new SKRect(0, 0, sdf.SrcWidth, sdf.SrcHeight);
            localBounds.Inflate(maxBandOut + 2f, maxBandOut + 2f);
            var outBounds = fullMatrix.MapRect(localBounds);

            int x0 = Math.Clamp((int)MathF.Floor(outBounds.Left) - 1, 0, target.Width);
            int y0 = Math.Clamp((int)MathF.Floor(outBounds.Top) - 1, 0, target.Height);
            int x1 = Math.Clamp((int)MathF.Ceiling(outBounds.Right) + 1, 0, target.Width);
            int y1 = Math.Clamp((int)MathF.Ceiling(outBounds.Bottom) + 1, 0, target.Height);
            if (x1 <= x0 || y1 <= y0) return;

            float m00 = inv.ScaleX;
            float m01 = inv.SkewX;
            float m02 = inv.TransX;
            float m10 = inv.SkewY;
            float m11 = inv.ScaleY;
            float m12 = inv.TransY;

            byte* basePtr = (byte*)target.GetPixels();
            int pitch = target.RowBytes;
            byte cr = opaqueColor.Red;
            byte cg = opaqueColor.Green;
            byte cb = opaqueColor.Blue;

            for (int oy = y0; oy < y1; oy++)
            {
                float fy = oy + 0.5f;
                float rowSx = m01 * fy + m02;
                float rowSy = m11 * fy + m12;
                byte* row = basePtr + oy * pitch;

                for (int ox = x0; ox < x1; ox++)
                {
                    float fx = ox + 0.5f;
                    float sx = m00 * fx + rowSx;
                    float sy = m10 * fx + rowSy;

                    float d = sdf.SampleBilinear(sx, sy);

                    float maxCov = 0f;
                    for (int b = 0; b < bands.Length; b++)
                    {
                        float bMin = bands[b].min;
                        float bMax = bands[b].max;
                        if (bMax <= bMin) continue;

                        float distOut = MathF.Max(bMin - d, d - bMax);
                        float cov = Math.Clamp(0.5f - distOut * scaleFactor, 0f, 1f);
                        if (cov > maxCov) maxCov = cov;
                    }

                    if (maxCov > 0f)
                    {
                        int off = ox * 4;
                        row[off + 0] = (byte)(cb * maxCov + 0.5f);
                        row[off + 1] = (byte)(cg * maxCov + 0.5f);
                        row[off + 2] = (byte)(cr * maxCov + 0.5f);
                        row[off + 3] = (byte)(255f * maxCov + 0.5f);
                    }
                }
            }
        }

        private static unsafe void ApplySdfThresholdMask(
            SKBitmap target,
            int padLeft,
            int padTop,
            in SKMatrix matrix,
            SignedDistanceField sdf,
            float scaleFactor,
            float minDist,
            float maxDist)
        {
            var fullMatrix = matrix.PostConcat(SKMatrix.CreateTranslation(padLeft, padTop));
            if (!fullMatrix.TryInvert(out var inv)) return;

            float m00 = inv.ScaleX;
            float m01 = inv.SkewX;
            float m02 = inv.TransX;
            float m10 = inv.SkewY;
            float m11 = inv.ScaleY;
            float m12 = inv.TransY;

            byte* basePtr = (byte*)target.GetPixels();
            int pitch = target.RowBytes;
            int w = target.Width;
            int h = target.Height;

            for (int oy = 0; oy < h; oy++)
            {
                float fy = oy + 0.5f;
                float rowSx = m01 * fy + m02;
                float rowSy = m11 * fy + m12;
                byte* row = basePtr + oy * pitch;

                for (int ox = 0; ox < w; ox++)
                {
                    int off = ox * 4;
                    byte alpha = row[off + 3];
                    if (alpha == 0) continue;

                    float fx = ox + 0.5f;
                    float sx = m00 * fx + rowSx;
                    float sy = m10 * fx + rowSy;

                    float d = sdf.SampleBilinear(sx, sy);
                    float distOut = MathF.Max(minDist - d, d - maxDist);
                    float maskCov = Math.Clamp(0.5f - distOut * scaleFactor, 0f, 1f);

                    if (maskCov <= 0f)
                    {
                        row[off + 0] = 0;
                        row[off + 1] = 0;
                        row[off + 2] = 0;
                        row[off + 3] = 0;
                    }
                    else if (maskCov < 1f)
                    {
                        row[off + 0] = (byte)(row[off + 0] * maskCov + 0.5f);
                        row[off + 1] = (byte)(row[off + 1] * maskCov + 0.5f);
                        row[off + 2] = (byte)(row[off + 2] * maskCov + 0.5f);
                        row[off + 3] = (byte)(alpha * maskCov + 0.5f);
                    }
                }
            }
        }

        private static void ApplyPathsClip(SKCanvas canvas, List<SKPath> paths, SKClipOperation op)
        {
            using var clipPath = new SKPath();
            foreach (var p in paths) clipPath.AddPath(p);
            canvas.ClipPath(clipPath, op, true);
        }

        private static SKPaint CreateStrokePaint(
            float width,
            SKColor color,
            bool miterJoin,
            SKPathEffect? effect,
            SKBlendMode blendMode = SKBlendMode.SrcOver)
        {
            return new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = width,
                Color = color,
                PathEffect = effect,
                StrokeJoin = miterJoin ? SKStrokeJoin.Miter : SKStrokeJoin.Round,
                StrokeCap = miterJoin ? SKStrokeCap.Square : SKStrokeCap.Round,
                BlendMode = blendMode
            };
        }
    }
}
