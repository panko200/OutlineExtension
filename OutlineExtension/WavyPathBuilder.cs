using SkiaSharp;
using System;
using System.Collections.Generic;

namespace OutlineExtension
{
    /// <summary>
    /// Builds smooth arc-length-resampled wavy strokes and gap-free filled scalloped lobes.
    /// </summary>
    internal static class WavyPathBuilder
    {
        public static void DrawWavyStroke(
            SKCanvas canvas,
            List<List<SKPoint>> loops,
            SignedDistanceField sdf,
            float strokeWidth,
            float waveAmplitude,
            float waveFrequency,
            float phase,
            SKColor color)
        {
            if (loops.Count == 0 || strokeWidth <= 0f) return;

            float wavelength = 500f / MathF.Max(0.1f, waveFrequency);
            float peakRadius = (wavelength * wavelength) / (4f * MathF.PI * MathF.PI * MathF.Max(0.01f, waveAmplitude));
            bool useCapsuleFallback = (strokeWidth * 0.5f) > (peakRadius * 0.8f);

            using var paint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = strokeWidth,
                Color = color,
                StrokeJoin = SKStrokeJoin.Round,
                StrokeCap = SKStrokeCap.Round
            };

            foreach (var loop in loops)
            {
                if (!ResampleLoopWithSmoothNormals(loop, sdf, wavelength, waveAmplitude, normalSign: 1f, out var positions, out var normals, out float perimeter))
                    continue;

                int n = positions.Length;
                int cycles = Math.Max(1, (int)MathF.Round(perimeter / wavelength));
                float phaseAngle = 2f * MathF.PI * (phase / wavelength);

                var wavePts = new SKPoint[n];
                for (int i = 0; i < n; i++)
                {
                    float angle = (2f * MathF.PI * cycles * i) / n + phaseAngle;
                    float disp = waveAmplitude * MathF.Sin(angle);
                    wavePts[i] = new SKPoint(
                        positions[i].X + normals[i].X * disp,
                        positions[i].Y + normals[i].Y * disp);
                }

                if (!useCapsuleFallback)
                {
                    using var path = BuildClosedCatmullRomPath(wavePts);
                    canvas.DrawPath(path, paint);
                }
                else
                {
                    DrawClosedCatmullRomCapsules(canvas, wavePts, strokeWidth, paint);
                }
            }
        }

        public static void DrawWavyFilledLobes(
            SKCanvas canvas,
            List<List<SKPoint>> loops,
            SignedDistanceField sdf,
            float waveAmplitude,
            float waveFrequency,
            float phase,
            float normalSign,
            SKColor color)
        {
            if (loops.Count == 0 || waveAmplitude <= 0f) return;

            float wavelength = 500f / MathF.Max(0.1f, waveFrequency);

            using var fillPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = color
            };

            foreach (var loop in loops)
            {
                if (!ResampleLoopWithSmoothNormals(loop, sdf, wavelength, waveAmplitude, normalSign, out var positions, out var normals, out float perimeter))
                    continue;

                int n = positions.Length;
                int cycles = Math.Max(1, (int)MathF.Round(perimeter / wavelength));
                float effectiveWavelength = perimeter / cycles;
                float step = Math.Clamp(MathF.Min(1.2f, effectiveWavelength / 24f), 0.2f, 2.0f);
                int samplesPerLobe = Math.Clamp((int)MathF.Ceiling(effectiveWavelength / step), 16, 128);

                float phaseCycles = phase / wavelength;

                for (int k = 0; k < cycles; k++)
                {
                    float uStart = k - 0.25f - phaseCycles;

                    var outerPts = new SKPoint[samplesPerLobe + 1];
                    var innerPts = new SKPoint[samplesPerLobe + 1];

                    for (int j = 0; j <= samplesPerLobe; j++)
                    {
                        float t = (float)j / samplesPerLobe;
                        float u = uStart + t;
                        float normU = (u / cycles) % 1f;
                        if (normU < 0f) normU += 1f;

                        SampleClosedArray(positions, normals, normU, out var basePos, out var baseNorm);

                        float angle = 2f * MathF.PI * t - MathF.PI * 0.5f;
                        float h = waveAmplitude * (1f + MathF.Sin(angle));

                        outerPts[j] = new SKPoint(
                            basePos.X + baseNorm.X * h,
                            basePos.Y + baseNorm.Y * h);
                        innerPts[j] = new SKPoint(
                            basePos.X - baseNorm.X * 0.6f,
                            basePos.Y - baseNorm.Y * 0.6f);
                    }

                    using var lobePath = new SKPath();
                    lobePath.MoveTo(outerPts[0]);
                    AppendOpenCatmullRom(lobePath, outerPts);
                    lobePath.LineTo(innerPts[samplesPerLobe]);
                    for (int j = samplesPerLobe - 1; j >= 0; j--)
                    {
                        lobePath.LineTo(innerPts[j]);
                    }
                    lobePath.Close();

                    canvas.DrawPath(lobePath, fillPaint);
                }
            }
        }

        public static List<SKPoint> SampleLoopEquidistant(List<SKPoint> loop, float spacing, float phase)
        {
            var points = new List<SKPoint>();
            int m = loop.Count;
            if (m < 3) return points;

            var cumLen = new float[m + 1];
            for (int i = 0; i < m; i++)
            {
                var a = loop[i];
                var b = loop[(i + 1) % m];
                float dx = b.X - a.X;
                float dy = b.Y - a.Y;
                cumLen[i + 1] = cumLen[i] + MathF.Sqrt(dx * dx + dy * dy);
            }

            float perimeter = cumLen[m];
            if (perimeter < 1e-3f) return points;

            float safeSpacing = MathF.Max(0.5f, spacing);
            int count = Math.Max(1, (int)MathF.Floor(perimeter / safeSpacing));
            float actualSpacing = perimeter / count;

            float offset = phase % perimeter;
            if (offset < 0f) offset += perimeter;

            int seg = 0;
            for (int i = 0; i < count; i++)
            {
                float target = (offset + i * actualSpacing) % perimeter;
                if (target < cumLen[seg]) seg = 0;
                while (seg < m - 1 && cumLen[seg + 1] < target) seg++;

                float segStart = cumLen[seg];
                float segLen = cumLen[seg + 1] - segStart;
                float frac = segLen > 1e-6f ? (target - segStart) / segLen : 0f;

                var a = loop[seg];
                var b = loop[(seg + 1) % m];
                points.Add(new SKPoint(
                    a.X + (b.X - a.X) * frac,
                    a.Y + (b.Y - a.Y) * frac));
            }

            return points;
        }

        private static bool ResampleLoopWithSmoothNormals(
            List<SKPoint> loop,
            SignedDistanceField sdf,
            float wavelength,
            float waveAmplitude,
            float normalSign,
            out SKPoint[] positions,
            out SKPoint[] normals,
            out float perimeter)
        {
            int m = loop.Count;
            positions = [];
            normals = [];
            perimeter = 0f;
            if (m < 3) return false;

            var cumLen = new float[m + 1];
            for (int i = 0; i < m; i++)
            {
                var a = loop[i];
                var b = loop[(i + 1) % m];
                float dx = b.X - a.X;
                float dy = b.Y - a.Y;
                cumLen[i + 1] = cumLen[i] + MathF.Sqrt(dx * dx + dy * dy);
            }

            perimeter = cumLen[m];
            if (perimeter < 2.0f) return false;

            float step = Math.Clamp(MathF.Min(1.5f, wavelength / 24f), 0.2f, 2.0f);
            int n = Math.Clamp((int)MathF.Ceiling(perimeter / step), 16, 16000);
            float actualStep = perimeter / n;

            positions = new SKPoint[n];
            var rawTangents = new SKPoint[n];

            int seg = 0;
            for (int i = 0; i < n; i++)
            {
                float target = i * actualStep;
                while (seg < m - 1 && cumLen[seg + 1] < target) seg++;

                float segStart = cumLen[seg];
                float segLen = cumLen[seg + 1] - segStart;
                float frac = segLen > 1e-6f ? (target - segStart) / segLen : 0f;

                var a = loop[seg];
                var b = loop[(seg + 1) % m];
                positions[i] = new SKPoint(
                    a.X + (b.X - a.X) * frac,
                    a.Y + (b.Y - a.Y) * frac);
            }

            for (int i = 0; i < n; i++)
            {
                var prev = positions[(i - 1 + n) % n];
                var next = positions[(i + 1) % n];
                float tx = next.X - prev.X;
                float ty = next.Y - prev.Y;
                float len = MathF.Sqrt(tx * tx + ty * ty);
                rawTangents[i] = len > 1e-6f ? new SKPoint(tx / len, ty / len) : new SKPoint(1f, 0f);
            }

            float sigmaPx = Math.Clamp(
                MathF.Max(MathF.Min(wavelength * 0.25f, 8.0f), waveAmplitude * 0.45f),
                2.0f,
                Math.Clamp(perimeter * 0.15f, 2.0f, 18.0f));
            int halfWin = Math.Clamp((int)MathF.Ceiling((sigmaPx * 2.5f) / actualStep), 1, n / 4);
            var weights = new float[halfWin + 1];
            float inv2Sigma2 = 1f / (2f * sigmaPx * sigmaPx);
            for (int d = 0; d <= halfWin; d++)
            {
                float dist = d * actualStep;
                weights[d] = MathF.Exp(-dist * dist * inv2Sigma2);
            }

            normals = new SKPoint[n];
            for (int i = 0; i < n; i++)
            {
                float sumX = rawTangents[i].X * weights[0];
                float sumY = rawTangents[i].Y * weights[0];
                for (int d = 1; d <= halfWin; d++)
                {
                    float w = weights[d];
                    var tPrev = rawTangents[(i - d + n) % n];
                    var tNext = rawTangents[(i + d) % n];
                    sumX += (tPrev.X + tNext.X) * w;
                    sumY += (tPrev.Y + tNext.Y) * w;
                }

                float len = MathF.Sqrt(sumX * sumX + sumY * sumY);
                if (len < 1e-6f)
                {
                    sumX = rawTangents[i].X;
                    sumY = rawTangents[i].Y;
                    len = MathF.Sqrt(sumX * sumX + sumY * sumY);
                    if (len < 1e-6f) { sumX = 1f; sumY = 0f; len = 1f; }
                }

                float tx = sumX / len;
                float ty = sumY / len;
                normals[i] = new SKPoint(-ty, tx);
            }

            // Ensure normals consistently point outward (increasing SDF) then multiply by normalSign
            int probeCount = Math.Min(16, n);
            float dotSum = 0f;
            for (int p = 0; p < probeCount; p++)
            {
                int idx = (p * n) / probeCount;
                var (gx, gy) = sdf.SampleGradient(positions[idx].X, positions[idx].Y);
                dotSum += normals[idx].X * gx + normals[idx].Y * gy;
            }

            float orient = (dotSum < 0f ? -1f : 1f) * normalSign;
            if (orient != 1f)
            {
                for (int i = 0; i < n; i++)
                {
                    normals[i] = new SKPoint(normals[i].X * orient, normals[i].Y * orient);
                }
            }

            return true;
        }

        private static void SampleClosedArray(SKPoint[] positions, SKPoint[] normals, float normU, out SKPoint pos, out SKPoint norm)
        {
            int n = positions.Length;
            float fIdx = normU * n;
            int i0 = ((int)MathF.Floor(fIdx)) % n;
            if (i0 < 0) i0 += n;
            int i1 = (i0 + 1) % n;
            float t = fIdx - MathF.Floor(fIdx);

            pos = new SKPoint(
                positions[i0].X + (positions[i1].X - positions[i0].X) * t,
                positions[i0].Y + (positions[i1].Y - positions[i0].Y) * t);

            float nx = normals[i0].X + (normals[i1].X - normals[i0].X) * t;
            float ny = normals[i0].Y + (normals[i1].Y - normals[i0].Y) * t;
            float len = MathF.Sqrt(nx * nx + ny * ny);
            norm = len > 1e-6f ? new SKPoint(nx / len, ny / len) : normals[i0];
        }

        private static SKPath BuildClosedCatmullRomPath(SKPoint[] pts)
        {
            var path = new SKPath();
            int n = pts.Length;
            path.MoveTo(pts[0]);

            for (int i = 0; i < n; i++)
            {
                var p0 = pts[(i - 1 + n) % n];
                var p1 = pts[i];
                var p2 = pts[(i + 1) % n];
                var p3 = pts[(i + 2) % n];

                var c1 = new SKPoint(p1.X + (p2.X - p0.X) / 6f, p1.Y + (p2.Y - p0.Y) / 6f);
                var c2 = new SKPoint(p2.X - (p3.X - p1.X) / 6f, p2.Y - (p3.Y - p1.Y) / 6f);
                path.CubicTo(c1, c2, p2);
            }

            path.Close();
            return path;
        }

        private static void AppendOpenCatmullRom(SKPath path, SKPoint[] pts)
        {
            int n = pts.Length;
            if (n < 2) return;

            for (int i = 0; i < n - 1; i++)
            {
                var p0 = i > 0 ? pts[i - 1] : pts[i];
                var p1 = pts[i];
                var p2 = pts[i + 1];
                var p3 = (i + 2 < n) ? pts[i + 2] : pts[i + 1];

                var c1 = new SKPoint(p1.X + (p2.X - p0.X) / 6f, p1.Y + (p2.Y - p0.Y) / 6f);
                var c2 = new SKPoint(p2.X - (p3.X - p1.X) / 6f, p2.Y - (p3.Y - p1.Y) / 6f);
                path.CubicTo(c1, c2, p2);
            }
        }

        private static void DrawClosedCatmullRomCapsules(SKCanvas canvas, SKPoint[] pts, float strokeWidth, SKPaint roundCapPaint)
        {
            int n = pts.Length;
            float maxChord = Math.Clamp(strokeWidth * 0.2f, 0.5f, 3.0f);

            for (int i = 0; i < n; i++)
            {
                var p0 = pts[(i - 1 + n) % n];
                var p1 = pts[i];
                var p2 = pts[(i + 1) % n];
                var p3 = pts[(i + 2) % n];

                var c1 = new SKPoint(p1.X + (p2.X - p0.X) / 6f, p1.Y + (p2.Y - p0.Y) / 6f);
                var c2 = new SKPoint(p2.X - (p3.X - p1.X) / 6f, p2.Y - (p3.Y - p1.Y) / 6f);

                float dist = MathF.Sqrt((p2.X - p1.X) * (p2.X - p1.X) + (p2.Y - p1.Y) * (p2.Y - p1.Y));
                int sub = Math.Clamp((int)MathF.Ceiling(dist / maxChord), 1, 16);

                var prev = p1;
                for (int s = 1; s <= sub; s++)
                {
                    float t = (float)s / sub;
                    float u = 1f - t;
                    float b0 = u * u * u;
                    float b1 = 3f * u * u * t;
                    float b2 = 3f * u * t * t;
                    float b3 = t * t * t;

                    var curr = new SKPoint(
                        b0 * p1.X + b1 * c1.X + b2 * c2.X + b3 * p2.X,
                        b0 * p1.Y + b1 * c1.Y + b2 * c2.Y + b3 * p2.Y);

                    canvas.DrawLine(prev, curr, roundCapPaint);
                    prev = curr;
                }
            }
        }
    }
}
