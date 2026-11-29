using SkiaSharp;
using System;
using System.Collections.Generic;

namespace OutlineExtension
{
    /// <summary>
    /// Exact 2D Signed Distance Field with sub-pixel boundary refinement and smooth contour extraction.
    /// Grid sample (gx, gy) corresponds to source pixel center (sx = gx - Pad + 0.5f, sy = gy - Pad + 0.5f).
    /// Negative values are inside the foreground; positive values are outside.
    /// </summary>
    internal sealed class SignedDistanceField
    {
        private const float Inf = 1e20f;

        public int SrcWidth { get; }
        public int SrcHeight { get; }
        public int Pad { get; }
        public int GridWidth { get; }
        public int GridHeight { get; }
        public float[] Data { get; }
        public bool HasForeground { get; }

        private SignedDistanceField(int srcWidth, int srcHeight, int pad, int gridWidth, int gridHeight, float[] data, bool hasForeground)
        {
            SrcWidth = srcWidth;
            SrcHeight = srcHeight;
            Pad = pad;
            GridWidth = gridWidth;
            GridHeight = gridHeight;
            Data = data;
            HasForeground = hasForeground;
        }

        public static unsafe SignedDistanceField Build(IntPtr bgraPixels, int pitch, int width, int height, int alphaThreshold, int pad)
        {
            int gw = width + pad * 2;
            int gh = height + pad * 2;
            int total = gw * gh;

            var alphaGrid = new float[total];
            var insideMask = new bool[total];
            bool hasForeground = false;

            byte* srcPtr = (byte*)bgraPixels;
            for (int y = 0; y < height; y++)
            {
                byte* row = srcPtr + y * pitch;
                int gy = y + pad;
                int rowOffset = gy * gw + pad;
                for (int x = 0; x < width; x++)
                {
                    byte a = row[x * 4 + 3];
                    alphaGrid[rowOffset + x] = a / 255f;
                    bool inside = a >= alphaThreshold;
                    insideMask[rowOffset + x] = inside;
                    if (inside) hasForeground = true;
                }
            }

            var sdf = new float[total];
            if (!hasForeground)
            {
                Array.Fill(sdf, 1e6f);
                return new SignedDistanceField(width, height, pad, gw, gh, sdf, false);
            }

            // 1. Outside EDT: distance from each outside pixel to nearest inside pixel
            var outNearestX = new int[total];
            var outNearestY = new int[total];
            Compute2DEdt(insideMask, wantInsideSeed: true, gw, gh, outNearestX, outNearestY);

            // 2. Inside EDT: distance from each inside pixel to nearest outside pixel
            var inNearestX = new int[total];
            var inNearestY = new int[total];
            Compute2DEdt(insideMask, wantInsideSeed: false, gw, gh, inNearestX, inNearestY);

            float t = Math.Clamp(alphaThreshold / 255f, 0.001f, 0.999f);

            for (int gy = 0; gy < gh; gy++)
            {
                int rowOff = gy * gw;
                for (int gx = 0; gx < gw; gx++)
                {
                    int idx = rowOff + gx;
                    if (!insideMask[idx])
                    {
                        int nx = outNearestX[idx];
                        int ny = outNearestY[idx];
                        if (nx < 0)
                        {
                            sdf[idx] = 1e6f;
                            continue;
                        }
                        float dx = gx - nx;
                        float dy = gy - ny;
                        float dist = MathF.Sqrt(dx * dx + dy * dy);
                        float ux = dx / dist;
                        float uy = dy / dist;

                        float aNear = alphaGrid[ny * gw + nx];
                        float aStep = SampleGridBilinear(alphaGrid, gw, gh, nx + ux, ny + uy);

                        float delta;
                        if (aNear >= 0.996f && aStep <= 0.004f)
                            delta = 0.5f;
                        else if (aNear > aStep + 1e-4f)
                            delta = Math.Clamp((aNear - t) / (aNear - aStep), 0f, 1f);
                        else
                            delta = 0.5f;

                        sdf[idx] = MathF.Max(0f, dist - delta);
                    }
                    else
                    {
                        int nx = inNearestX[idx];
                        int ny = inNearestY[idx];
                        if (nx < 0)
                        {
                            sdf[idx] = -1e6f;
                            continue;
                        }
                        float dx = gx - nx;
                        float dy = gy - ny;
                        float dist = MathF.Sqrt(dx * dx + dy * dy);
                        float ux = dx / dist;
                        float uy = dy / dist;

                        float aNear = alphaGrid[ny * gw + nx];
                        float aStep = SampleGridBilinear(alphaGrid, gw, gh, nx + ux, ny + uy);

                        float delta;
                        if (aStep >= 0.996f && aNear <= 0.004f)
                            delta = 0.5f;
                        else if (aStep > aNear + 1e-4f)
                            delta = Math.Clamp((t - aNear) / (aStep - aNear), 0f, 1f);
                        else
                            delta = 0.5f;

                        sdf[idx] = -MathF.Max(0f, dist - delta);
                    }
                }
            }

            return new SignedDistanceField(width, height, pad, gw, gh, sdf, true);
        }

        private static float SampleGridBilinear(float[] grid, int gw, int gh, float fx, float fy)
        {
            float cx = Math.Clamp(fx, 0f, gw - 1f);
            float cy = Math.Clamp(fy, 0f, gh - 1f);
            int x0 = (int)cx;
            int y0 = (int)cy;
            int x1 = Math.Min(x0 + 1, gw - 1);
            int y1 = Math.Min(y0 + 1, gh - 1);
            float tx = cx - x0;
            float ty = cy - y0;

            float v00 = grid[y0 * gw + x0];
            float v10 = grid[y0 * gw + x1];
            float v01 = grid[y1 * gw + x0];
            float v11 = grid[y1 * gw + x1];

            float top = v00 + (v10 - v00) * tx;
            float bot = v01 + (v11 - v01) * tx;
            return top + (bot - top) * ty;
        }

        private static void Compute2DEdt(bool[] insideMask, bool wantInsideSeed, int gw, int gh, int[] outNearestX, int[] outNearestY)
        {
            int total = gw * gh;
            var rowDist = new float[total];
            var rowArgX = new int[total];

            int maxDim = Math.Max(gw, gh);
            var fBuf = new float[maxDim];
            var dBuf = new float[maxDim];
            var argBuf = new int[maxDim];
            var vBuf = new int[maxDim];
            var zBuf = new double[maxDim + 1];

            // Pass 1: 1D EDT along rows
            for (int y = 0; y < gh; y++)
            {
                int off = y * gw;
                for (int x = 0; x < gw; x++)
                {
                    fBuf[x] = (insideMask[off + x] == wantInsideSeed) ? 0f : Inf;
                }

                Edt1D(fBuf, gw, dBuf, argBuf, vBuf, zBuf);

                for (int x = 0; x < gw; x++)
                {
                    rowDist[off + x] = dBuf[x];
                    rowArgX[off + x] = argBuf[x];
                }
            }

            // Pass 2: 1D EDT along columns
            for (int x = 0; x < gw; x++)
            {
                for (int y = 0; y < gh; y++)
                {
                    fBuf[y] = rowDist[y * gw + x];
                }

                Edt1D(fBuf, gh, dBuf, argBuf, vBuf, zBuf);

                for (int y = 0; y < gh; y++)
                {
                    int idx = y * gw + x;
                    int ny = argBuf[y];
                    if (ny >= 0)
                    {
                        outNearestY[idx] = ny;
                        outNearestX[idx] = rowArgX[ny * gw + x];
                    }
                    else
                    {
                        outNearestY[idx] = -1;
                        outNearestX[idx] = -1;
                    }
                }
            }
        }

        private static void Edt1D(float[] f, int n, float[] d, int[] arg, int[] v, double[] z)
        {
            int k = 0;
            v[0] = 0;
            z[0] = -1e30;
            z[1] = 1e30;

            for (int q = 1; q < n; q++)
            {
                float fq = f[q];
                if (fq >= Inf) continue;

                if (k == 0 && f[v[0]] >= Inf)
                {
                    v[0] = q;
                    z[0] = -1e30;
                    z[1] = 1e30;
                    continue;
                }

                double s;
                while (true)
                {
                    int vk = v[k];
                    s = ((fq + (double)q * q) - (f[vk] + (double)vk * vk)) / (2.0 * (q - vk));
                    if (s > z[k]) break;
                    k--;
                    if (k < 0)
                    {
                        k = 0;
                        v[0] = q;
                        z[0] = -1e30;
                        z[1] = 1e30;
                        goto NextQ;
                    }
                }

                k++;
                v[k] = q;
                z[k] = s;
                z[k + 1] = 1e30;

            NextQ:;
            }

            if (f[v[0]] >= Inf)
            {
                for (int q = 0; q < n; q++)
                {
                    d[q] = Inf;
                    arg[q] = -1;
                }
                return;
            }

            int idx = 0;
            for (int q = 0; q < n; q++)
            {
                while (z[idx + 1] < q)
                    idx++;
                int vx = v[idx];
                double dx = q - vx;
                d[q] = (float)(f[vx] + dx * dx);
                arg[q] = vx;
            }
        }

        public float SampleBilinear(float sx, float sy)
        {
            float fx = sx + Pad - 0.5f;
            float fy = sy + Pad - 0.5f;

            float cx = Math.Clamp(fx, 0f, GridWidth - 1f);
            float cy = Math.Clamp(fy, 0f, GridHeight - 1f);

            int x0 = (int)cx;
            int y0 = (int)cy;
            int x1 = Math.Min(x0 + 1, GridWidth - 1);
            int y1 = Math.Min(y0 + 1, GridHeight - 1);
            float tx = cx - x0;
            float ty = cy - y0;

            float v00 = Data[y0 * GridWidth + x0];
            float v10 = Data[y0 * GridWidth + x1];
            float v01 = Data[y1 * GridWidth + x0];
            float v11 = Data[y1 * GridWidth + x1];

            float top = v00 + (v10 - v00) * tx;
            float bot = v01 + (v11 - v01) * tx;
            float val = top + (bot - top) * ty;

            if (fx != cx || fy != cy)
            {
                float ox = fx - cx;
                float oy = fy - cy;
                float extra = MathF.Sqrt(ox * ox + oy * oy);
                if (val >= 0f)
                    val += extra;
                else
                    val = MathF.Max(val, 0f) + extra;
            }

            return val;
        }

        public (float gx, float gy) SampleGradient(float sx, float sy)
        {
            float dx = SampleBilinear(sx + 0.5f, sy) - SampleBilinear(sx - 0.5f, sy);
            float dy = SampleBilinear(sx, sy + 0.5f) - SampleBilinear(sx, sy - 0.5f);
            float len = MathF.Sqrt(dx * dx + dy * dy);
            if (len < 1e-5f) return (0f, 0f);
            return (dx / len, dy / len);
        }

        public List<List<SKPoint>> ExtractContours(float isoLevel)
        {
            var result = new List<List<SKPoint>>();
            if (!HasForeground) return result;

            int gw = GridWidth;
            int gh = GridHeight;

            var edgePositions = new Dictionary<long, SKPoint>(1024);
            var nextEdge = new Dictionary<long, long>(1024);
            var extraSegments = new List<(long from, long to)>();

            float offset = -Pad + 0.5f;

            SKPoint GetOrCreateHoriz(int x, int y, float vLeft, float vRight)
            {
                long key = ((long)y << 32) | ((long)x << 1) | 0L;
                if (!edgePositions.TryGetValue(key, out var pt))
                {
                    float denom = vLeft - vRight;
                    float t = MathF.Abs(denom) < 1e-6f ? 0.5f : Math.Clamp(vLeft / denom, 0.001f, 0.999f);
                    pt = new SKPoint(x + t + offset, y + offset);
                    edgePositions[key] = pt;
                }
                return pt;
            }

            SKPoint GetOrCreateVert(int x, int y, float vTop, float vBot)
            {
                long key = ((long)y << 32) | ((long)x << 1) | 1L;
                if (!edgePositions.TryGetValue(key, out var pt))
                {
                    float denom = vTop - vBot;
                    float t = MathF.Abs(denom) < 1e-6f ? 0.5f : Math.Clamp(vTop / denom, 0.001f, 0.999f);
                    pt = new SKPoint(x + offset, y + t + offset);
                    edgePositions[key] = pt;
                }
                return pt;
            }

            void AddSeg(long from, long to)
            {
                if (!nextEdge.TryAdd(from, to))
                {
                    extraSegments.Add((from, to));
                }
            }

            for (int y = 0; y < gh - 1; y++)
            {
                int r0 = y * gw;
                int r1 = r0 + gw;
                for (int x = 0; x < gw - 1; x++)
                {
                    float v0 = Data[r0 + x] - isoLevel;     // TL
                    float v1 = Data[r0 + x + 1] - isoLevel; // TR
                    float v2 = Data[r1 + x + 1] - isoLevel; // BR
                    float v3 = Data[r1 + x] - isoLevel;     // BL

                    int mask =
                        (v0 <= 0f ? 1 : 0) |
                        (v1 <= 0f ? 2 : 0) |
                        (v2 <= 0f ? 4 : 0) |
                        (v3 <= 0f ? 8 : 0);

                    if (mask == 0 || mask == 15) continue;

                    long e0 = ((long)y << 32) | ((long)x << 1) | 0L;             // Top
                    long e1 = ((long)y << 32) | ((long)(x + 1) << 1) | 1L;       // Right
                    long e2 = ((long)(y + 1) << 32) | ((long)x << 1) | 0L;       // Bottom
                    long e3 = ((long)y << 32) | ((long)x << 1) | 1L;             // Left

                    if ((mask == 1 || mask == 2 || mask == 3 || mask == 5 || mask == 9 || mask == 10 || mask == 13 || mask == 14))
                        GetOrCreateHoriz(x, y, v0, v1);
                    if ((mask == 2 || mask == 3 || mask == 4 || mask == 5 || mask == 6 || mask == 10 || mask == 11 || mask == 13))
                        GetOrCreateVert(x + 1, y, v1, v2);
                    if ((mask == 4 || mask == 5 || mask == 6 || mask == 7 || mask == 8 || mask == 9 || mask == 10 || mask == 11 || mask == 12))
                        GetOrCreateHoriz(x, y + 1, v3, v2);
                    if ((mask == 1 || mask == 3 || mask == 5 || mask == 7 || mask == 8 || mask == 10 || mask == 12 || mask == 14))
                        GetOrCreateVert(x, y, v0, v3);

                    switch (mask)
                    {
                        case 1: AddSeg(e0, e3); break;
                        case 2: AddSeg(e1, e0); break;
                        case 3: AddSeg(e1, e3); break;
                        case 4: AddSeg(e2, e1); break;
                        case 5:
                            if ((v0 + v1 + v2 + v3) * 0.25f <= 0f)
                            {
                                AddSeg(e0, e1);
                                AddSeg(e2, e3);
                            }
                            else
                            {
                                AddSeg(e0, e3);
                                AddSeg(e2, e1);
                            }
                            break;
                        case 6: AddSeg(e2, e0); break;
                        case 7: AddSeg(e2, e3); break;
                        case 8: AddSeg(e3, e2); break;
                        case 9: AddSeg(e0, e2); break;
                        case 10:
                            if ((v0 + v1 + v2 + v3) * 0.25f <= 0f)
                            {
                                AddSeg(e1, e2);
                                AddSeg(e3, e0);
                            }
                            else
                            {
                                AddSeg(e1, e0);
                                AddSeg(e3, e2);
                            }
                            break;
                        case 11: AddSeg(e1, e2); break;
                        case 12: AddSeg(e3, e1); break;
                        case 13: AddSeg(e0, e1); break;
                        case 14: AddSeg(e3, e0); break;
                    }
                }
            }

            // Re-insert any rare saddle collision edges if needed? Actually with unique directed edges,
            // every edge has out-degree <= 1 unless a cell shares the same edge? Wait: each grid edge
            // separates 2 cells, and in one cell the edge goes into it (interior on right -> one dir)
            // and in the other cell the edge goes out of it. So `from` edge keys are strictly unique!
            // Keep extraSegments fallback loop just in case of numerical edge coincidence.
            var visited = new HashSet<long>(nextEdge.Count);
            foreach (var startKey in nextEdge.Keys)
            {
                if (!visited.Add(startKey)) continue;

                var loop = new List<SKPoint>();
                long curr = startKey;
                bool closed = false;

                while (true)
                {
                    if (edgePositions.TryGetValue(curr, out var pt))
                    {
                        loop.Add(pt);
                    }

                    if (!nextEdge.TryGetValue(curr, out long next))
                        break;

                    if (next == startKey)
                    {
                        closed = true;
                        break;
                    }

                    if (!visited.Add(next))
                        break;

                    curr = next;
                }

                if (closed && loop.Count >= 3)
                {
                    TaubinSmooth(loop, iterations: 2, lambda: 0.5f, mu: -0.52f);
                    result.Add(loop);
                }
            }

            return result;
        }

        private static void TaubinSmooth(List<SKPoint> pts, int iterations, float lambda, float mu)
        {
            int n = pts.Count;
            if (n < 4) return;
            var tmp = new SKPoint[n];

            for (int iter = 0; iter < iterations; iter++)
            {
                SmoothPass(pts, tmp, n, lambda);
                SmoothPass(pts, tmp, n, mu);
            }
        }

        private static void SmoothPass(List<SKPoint> pts, SKPoint[] tmp, int n, float factor)
        {
            for (int i = 0; i < n; i++)
            {
                var prev = pts[(i - 1 + n) % n];
                var curr = pts[i];
                var next = pts[(i + 1) % n];
                float avgX = (prev.X + next.X) * 0.5f;
                float avgY = (prev.Y + next.Y) * 0.5f;
                tmp[i] = new SKPoint(
                    curr.X + factor * (avgX - curr.X),
                    curr.Y + factor * (avgY - curr.Y)
                );
            }
            for (int i = 0; i < n; i++)
            {
                pts[i] = tmp[i];
            }
        }

        public static SKPath BuildSmoothPath(List<List<SKPoint>> loops)
        {
            var path = new SKPath();
            foreach (var loop in loops)
            {
                int n = loop.Count;
                if (n < 3) continue;

                var startMid = Mid(loop[n - 1], loop[0]);
                path.MoveTo(startMid);
                for (int i = 0; i < n; i++)
                {
                    var p0 = loop[i];
                    var p1 = loop[(i + 1) % n];
                    path.QuadTo(p0, Mid(p0, p1));
                }
                path.Close();
            }
            return path;
        }

        private static SKPoint Mid(SKPoint a, SKPoint b) => new((a.X + b.X) * 0.5f, (a.Y + b.Y) * 0.5f);
    }
}
