#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace TxlRuntime;

// Portable image analysis: pixels, HSV, flood fill, integral images, moments, blobs and contours.
// Pure .NET (no OpenCV), so it is unit-tested on Linux and works the same in generated apps.
// Pixel order is BGR (like OpenCV). HSV uses the OpenCV 8-bit ranges: H 0..179, S 0..255, V 0..255.

/// <summary>A raw image: 1 channel (gray / mask) or 3 channels (BGR or HSV), row-major, no padding.</summary>
public sealed class TxlImage
{
    public int Width { get; }
    public int Height { get; }
    public int Channels { get; }
    public byte[] Data { get; }

    public TxlImage(int width, int height, int channels, byte[]? data = null)
    {
        if (width < 1 || height < 1 || width > 16384 || height > 16384 || (long)width * height > 64_000_000) throw new InvalidOperationException($"Image size {width}x{height} is not supported.");
        if (channels != 1 && channels != 3) throw new InvalidOperationException("Images have 1 or 3 channels.");
        Width = width; Height = height; Channels = channels;
        Data = data ?? new byte[width * height * channels];
        if (Data.Length != width * height * channels) throw new InvalidOperationException("Image data does not match its size.");
    }

    public TxlImage Clone() => new(Width, Height, Channels, (byte[])Data.Clone());
}

/// <summary>Integral image: O(1) sums over any rectangle.</summary>
public sealed class TxlIntegral
{
    public int Width { get; }
    public int Height { get; }
    private readonly long[] sums;

    public TxlIntegral(int width, int height, long[] sums) { Width = width; Height = height; this.sums = sums; }

    /// <summary>Sum over the rectangle (already clipped to the image).</summary>
    public long Sum(int x, int y, int w, int h)
    {
        var stride = Width + 1;
        return sums[(y + h) * stride + x + w] - sums[y * stride + x + w] - sums[(y + h) * stride + x] + sums[y * stride + x];
    }
}

public sealed record TxlBlob(double X, double Y, int Area, int Left, int Top, int Width, int Height, double Angle, double Major, double Minor, double Perimeter, double Circularity, IReadOnlyList<(int X, int Y)> Points);

public sealed record TxlMoments(double Area, double X, double Y, double Angle, double Major, double Minor, double Ratio);

public sealed record TxlFill(byte[] Mask, int Area, double X, double Y);

public static class TxlImageOps
{
    public static string Fmt(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    // ----- colour conversion -----------------------------------------------------------------------------------

    /// <summary>BGR to OpenCV-style HSV.</summary>
    public static (int H, int S, int V) ToHsv(int b, int g, int r)
    {
        var max = Math.Max(r, Math.Max(g, b)); var min = Math.Min(r, Math.Min(g, b)); var delta = max - min;
        var v = max;
        var s = max == 0 ? 0 : (int)Math.Round(255.0 * delta / max);
        double h = 0;
        if (delta > 0)
        {
            if (max == r) h = 60.0 * (g - b) / delta;
            else if (max == g) h = 120.0 + 60.0 * (b - r) / delta;
            else h = 240.0 + 60.0 * (r - g) / delta;
            if (h < 0) h += 360;
        }
        return (((int)Math.Round(h / 2.0)) % 180, s, v);
    }

    public static (int B, int G, int R) FromHsv(int h, int s, int v)
    {
        var hue = (h % 180) * 2.0; var sat = s / 255.0; var val = v / 255.0;
        var c = val * sat; var x = c * (1 - Math.Abs(hue / 60.0 % 2 - 1)); var m = val - c;
        double r, g, b;
        if (hue < 60) (r, g, b) = (c, x, 0); else if (hue < 120) (r, g, b) = (x, c, 0); else if (hue < 180) (r, g, b) = (0, c, x);
        else if (hue < 240) (r, g, b) = (0, x, c); else if (hue < 300) (r, g, b) = (x, 0, c); else (r, g, b) = (c, 0, x);
        return ((int)Math.Round((b + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((r + m) * 255));
    }

    private static void Bgr(TxlImage img, int i, out int b, out int g, out int r)
    {
        if (img.Channels == 1) { b = g = r = img.Data[i]; return; }
        var p = i * 3; b = img.Data[p]; g = img.Data[p + 1]; r = img.Data[p + 2];
    }

    public static TxlImage Gray(TxlImage src)
    {
        if (src.Channels == 1) return src.Clone();
        var dst = new TxlImage(src.Width, src.Height, 1);
        for (var i = 0; i < dst.Data.Length; i++) dst.Data[i] = (byte)((src.Data[i * 3] * 1868 + src.Data[i * 3 + 1] * 9617 + src.Data[i * 3 + 2] * 4899 + 8192) >> 14);
        return dst;
    }

    /// <summary>Converts a BGR (or gray) image into a 3-channel HSV image.</summary>
    public static TxlImage ToHsvImage(TxlImage src)
    {
        var dst = new TxlImage(src.Width, src.Height, 3);
        for (var i = 0; i < src.Width * src.Height; i++)
        {
            Bgr(src, i, out var b, out var g, out var r);
            var (h, s, v) = ToHsv(b, g, r);
            dst.Data[i * 3] = (byte)h; dst.Data[i * 3 + 1] = (byte)s; dst.Data[i * 3 + 2] = (byte)v;
        }
        return dst;
    }

    public static TxlImage FromHsvImage(TxlImage src)
    {
        if (src.Channels != 3) throw new InvalidOperationException("cvFromHsv needs a 3-channel HSV frame (made with cvToHsv).");
        var dst = new TxlImage(src.Width, src.Height, 3);
        for (var i = 0; i < src.Width * src.Height; i++)
        {
            var (b, g, r) = FromHsv(src.Data[i * 3], src.Data[i * 3 + 1], src.Data[i * 3 + 2]);
            dst.Data[i * 3] = (byte)b; dst.Data[i * 3 + 1] = (byte)g; dst.Data[i * 3 + 2] = (byte)r;
        }
        return dst;
    }

    // ----- pixels and areas ------------------------------------------------------------------------------------

    public static (int B, int G, int R) Pixel(TxlImage img, int x, int y)
    {
        if (x < 0 || y < 0 || x >= img.Width || y >= img.Height) throw new InvalidOperationException($"Pixel {x},{y} is outside the {img.Width}x{img.Height} frame.");
        Bgr(img, y * img.Width + x, out var b, out var g, out var r);
        return (b, g, r);
    }

    public static void SetPixel(TxlImage img, int x, int y, byte b, byte g, byte r)
    {
        if (x < 0 || y < 0 || x >= img.Width || y >= img.Height) throw new InvalidOperationException($"Pixel {x},{y} is outside the {img.Width}x{img.Height} frame.");
        var i = y * img.Width + x;
        if (img.Channels == 1) img.Data[i] = (byte)((b * 1868 + g * 9617 + r * 4899 + 8192) >> 14);
        else { img.Data[i * 3] = b; img.Data[i * 3 + 1] = g; img.Data[i * 3 + 2] = r; }
    }

    /// <summary>Clips a rectangle to the image. Width and height 0 mean "the whole frame".</summary>
    public static (int X, int Y, int W, int H) Clip(TxlImage img, int x, int y, int w, int h)
    {
        if (w == 0 && h == 0) return (0, 0, img.Width, img.Height);
        if (w < 0 || h < 0) throw new InvalidOperationException("Area width and height cannot be negative.");
        var x0 = Math.Max(0, x); var y0 = Math.Max(0, y); var x1 = Math.Min(img.Width, x + w); var y1 = Math.Min(img.Height, y + h);
        if (x1 <= x0 || y1 <= y0) throw new InvalidOperationException($"Area {x},{y} {w}x{h} is outside the {img.Width}x{img.Height} frame.");
        return (x0, y0, x1 - x0, y1 - y0);
    }

    public static (double B, double G, double R) AreaMeanBgr(TxlImage img, int x, int y, int w, int h)
    {
        (x, y, w, h) = Clip(img, x, y, w, h);
        double sb = 0, sg = 0, sr = 0;
        for (var yy = y; yy < y + h; yy++)
            for (var xx = x; xx < x + w; xx++) { Bgr(img, yy * img.Width + xx, out var b, out var g, out var r); sb += b; sg += g; sr += r; }
        var n = (double)w * h;
        return (sb / n, sg / n, sr / n);
    }

    /// <summary>Mean HSV of an area. The hue is a circular mean weighted by saturation, so grey pixels do not pull it around.</summary>
    public static (double H, double S, double V) AreaMeanHsv(TxlImage img, int x, int y, int w, int h)
    {
        (x, y, w, h) = Clip(img, x, y, w, h);
        double ss = 0, sv = 0, cx = 0, cy = 0;
        for (var yy = y; yy < y + h; yy++)
            for (var xx = x; xx < x + w; xx++)
            {
                Bgr(img, yy * img.Width + xx, out var b, out var g, out var r);
                var (hue, sat, val) = ToHsv(b, g, r);
                ss += sat; sv += val;
                var angle = hue * 2.0 * Math.PI / 180.0;
                cx += sat * Math.Cos(angle); cy += sat * Math.Sin(angle);
            }
        var n = (double)w * h;
        var mean = Math.Atan2(cy, cx) * 180.0 / Math.PI / 2.0;
        if (mean < 0) mean += 180;
        if (Math.Abs(cx) < 1e-9 && Math.Abs(cy) < 1e-9) mean = 0;
        return (mean, ss / n, sv / n);
    }

    /// <summary>Colour range around a centre: hue is circular (red wraps), saturation and value are plain distances. Result is a 0/255 mask.</summary>
    public static TxlImage ColorMask(TxlImage src, double hue, double sat, double val, double hueTol, double satTol, double valTol)
    {
        var dst = new TxlImage(src.Width, src.Height, 1);
        for (var i = 0; i < dst.Data.Length; i++)
        {
            Bgr(src, i, out var b, out var g, out var r);
            var (h, s, v) = ToHsv(b, g, r);
            var dh = Math.Abs(h - hue); if (dh > 90) dh = 180 - dh;
            if (dh <= hueTol && Math.Abs(s - sat) <= satTol && Math.Abs(v - val) <= valTol) dst.Data[i] = 255;
        }
        return dst;
    }

    /// <summary>Finds the most common vivid colour in an area (the marker colour). Returns null when nothing is saturated enough.</summary>
    public static (int H, int S, int V, int Tol, double Percent)? DominantColor(TxlImage src, int x, int y, int w, int h, int minSat = 80, int minVal = 60)
    {
        (x, y, w, h) = Clip(src, x, y, w, h);
        var hist = new double[180]; var total = (double)w * h; double qualified = 0;
        for (var yy = y; yy < y + h; yy++)
            for (var xx = x; xx < x + w; xx++)
            {
                Bgr(src, yy * src.Width + xx, out var b, out var g, out var r);
                var (hue, sat, val) = ToHsv(b, g, r);
                if (sat < minSat || val < minVal) continue;
                hist[hue] += sat; qualified++;
            }
        if (qualified < Math.Max(4, total * 0.002)) return null;
        var smooth = new double[180];
        for (var i = 0; i < 180; i++) { double sum = 0; for (var k = -2; k <= 2; k++) sum += hist[(i + k + 180) % 180]; smooth[i] = sum; }
        var peak = 0; for (var i = 1; i < 180; i++) if (smooth[i] > smooth[peak]) peak = i;
        var left = 0; while (left < 30 && smooth[(peak - left - 1 + 360) % 180] >= smooth[peak] * 0.25) left++;
        var right = 0; while (right < 30 && smooth[(peak + right + 1) % 180] >= smooth[peak] * 0.25) right++;
        var tol = Math.Clamp(Math.Max(left, right) + 2, 5, 30);
        double ss = 0, sv = 0, count = 0;
        for (var yy = y; yy < y + h; yy++)
            for (var xx = x; xx < x + w; xx++)
            {
                Bgr(src, yy * src.Width + xx, out var b, out var g, out var r);
                var (hue, sat, val) = ToHsv(b, g, r);
                if (sat < minSat || val < minVal) continue;
                var dh = Math.Abs(hue - peak); if (dh > 90) dh = 180 - dh;
                if (dh <= tol) { ss += sat; sv += val; count++; }
            }
        if (count == 0) return null;
        return (peak, (int)Math.Round(ss / count), (int)Math.Round(sv / count), tol, 100.0 * count / total);
    }

    // ----- flood fill ------------------------------------------------------------------------------------------

    /// <summary>Marks the connected area around the seed whose colour is within `tolerance` (per channel) of the seed colour.</summary>
    public static TxlFill FloodFill(TxlImage img, int sx, int sy, int tolerance)
    {
        if (sx < 0 || sy < 0 || sx >= img.Width || sy >= img.Height) throw new InvalidOperationException($"Seed {sx},{sy} is outside the {img.Width}x{img.Height} frame.");
        var w = img.Width; var h = img.Height; var ch = img.Channels;
        var mask = new byte[w * h];
        var seed = new int[ch]; for (var c = 0; c < ch; c++) seed[c] = img.Data[(sy * w + sx) * ch + c];
        bool Match(int index)
        {
            for (var c = 0; c < ch; c++) if (Math.Abs(img.Data[index * ch + c] - seed[c]) > tolerance) return false;
            return true;
        }
        var stack = new Stack<int>(); stack.Push(sy * w + sx); mask[sy * w + sx] = 255;
        long area = 0, sumX = 0, sumY = 0;
        while (stack.Count > 0)
        {
            var p = stack.Pop(); var x = p % w; var y = p / w;
            area++; sumX += x; sumY += y;
            if (x > 0 && mask[p - 1] == 0 && Match(p - 1)) { mask[p - 1] = 255; stack.Push(p - 1); }
            if (x < w - 1 && mask[p + 1] == 0 && Match(p + 1)) { mask[p + 1] = 255; stack.Push(p + 1); }
            if (y > 0 && mask[p - w] == 0 && Match(p - w)) { mask[p - w] = 255; stack.Push(p - w); }
            if (y < h - 1 && mask[p + w] == 0 && Match(p + w)) { mask[p + w] = 255; stack.Push(p + w); }
        }
        return new TxlFill(mask, (int)area, (double)sumX / area, (double)sumY / area);
    }

    // ----- integral images -------------------------------------------------------------------------------------

    /// <summary>channel: gray, b, g, r, h, s or v.</summary>
    public static TxlIntegral BuildIntegral(TxlImage src, string channel)
    {
        var w = src.Width; var h = src.Height; var stride = w + 1;
        var sums = new long[stride * (h + 1)];
        channel = channel.Trim().ToLowerInvariant();
        for (var y = 0; y < h; y++)
        {
            long row = 0;
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                Bgr(src, i, out var b, out var g, out var r);
                int value;
                switch (channel)
                {
                    case "gray": case "": value = src.Channels == 1 ? src.Data[i] : (b * 1868 + g * 9617 + r * 4899 + 8192) >> 14; break;
                    case "b": value = b; break;
                    case "g": value = g; break;
                    case "r": value = r; break;
                    case "h": case "s": case "v":
                    {
                        var (hh, ss, vv) = ToHsv(b, g, r);
                        value = channel == "h" ? hh : channel == "s" ? ss : vv; break;
                    }
                    default: throw new InvalidOperationException("cvIntegral channel must be gray, b, g, r, h, s or v.");
                }
                row += value;
                sums[(y + 1) * stride + x + 1] = sums[y * stride + x + 1] + row;
            }
        }
        return new TxlIntegral(w, h, sums);
    }

    // ----- moments ---------------------------------------------------------------------------------------------

    /// <summary>Shape moments of the non-zero pixels: area, centre, orientation (degrees, 0 = horizontal, y points down) and equivalent ellipse axes.</summary>
    public static TxlMoments Moments(TxlImage src)
    {
        var gray = src.Channels == 1 ? src : Gray(src);
        long m00 = 0, m10 = 0, m01 = 0, m20 = 0, m02 = 0, m11 = 0;
        for (var y = 0; y < gray.Height; y++)
            for (var x = 0; x < gray.Width; x++)
            {
                if (gray.Data[y * gray.Width + x] == 0) continue;
                m00++; m10 += x; m01 += y; m20 += (long)x * x; m02 += (long)y * y; m11 += (long)x * y;
            }
        if (m00 == 0) return new TxlMoments(0, -1, -1, 0, 0, 0, 0);
        return Shape(m00, m10, m01, m20, m02, m11);
    }

    private static TxlMoments Shape(long m00, long m10, long m01, long m20, long m02, long m11)
    {
        var cx = (double)m10 / m00; var cy = (double)m01 / m00;
        var mu20 = (double)m20 / m00 - cx * cx + 1.0 / 12; var mu02 = (double)m02 / m00 - cy * cy + 1.0 / 12; var mu11 = (double)m11 / m00 - cx * cy;
        var angle = 0.5 * Math.Atan2(2 * mu11, mu20 - mu02) * 180.0 / Math.PI;
        if (angle < 0) angle += 180;
        var root = Math.Sqrt(4 * mu11 * mu11 + (mu20 - mu02) * (mu20 - mu02));
        var l1 = (mu20 + mu02 + root) / 2; var l2 = Math.Max(0, (mu20 + mu02 - root) / 2);
        var major = 4 * Math.Sqrt(l1); var minor = 4 * Math.Sqrt(l2);
        return new TxlMoments(m00, cx, cy, angle, major, minor, major > 0 ? minor / major : 0);
    }

    // ----- blobs and contours ----------------------------------------------------------------------------------

    private static readonly (int Dx, int Dy)[] Clockwise = { (-1, 0), (-1, -1), (0, -1), (1, -1), (1, 0), (1, 1), (0, 1), (-1, 1) };

    /// <summary>
    /// Connected areas (8-connected) of the non-zero pixels, largest first. Each blob has centre, bounding box, area,
    /// orientation, ellipse axes, perimeter, circularity and a simplified outline polygon (when `outline` is true).
    /// </summary>
    public static List<TxlBlob> Blobs(TxlImage src, int minArea, int maxCount, bool outline, double epsilon)
    {
        var gray = src.Channels == 1 ? src : Gray(src);
        var w = gray.Width; var h = gray.Height;
        var seen = new bool[w * h];
        var found = new List<(TxlBlob Blob, int Start)>();
        var stack = new Stack<int>();
        for (var start = 0; start < seen.Length; start++)
        {
            if (seen[start] || gray.Data[start] == 0) continue;
            long area = 0, sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0; int minX = w, minY = h, maxX = 0, maxY = 0;
            seen[start] = true; stack.Push(start);
            while (stack.Count > 0)
            {
                var p = stack.Pop(); var x = p % w; var y = p / w;
                area++; sx += x; sy += y; sxx += (long)x * x; syy += (long)y * y; sxy += (long)x * y;
                if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
                for (var d = 0; d < 8; d++)
                {
                    var nx = x + Clockwise[d].Dx; var ny = y + Clockwise[d].Dy;
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                    var q = ny * w + nx;
                    if (seen[q] || gray.Data[q] == 0) continue;
                    seen[q] = true; stack.Push(q);
                }
            }
            if (area < minArea) continue;
            var shape = Shape(area, sx, sy, sxx, syy, sxy);
            found.Add((new TxlBlob(shape.X, shape.Y, (int)area, minX, minY, maxX - minX + 1, maxY - minY + 1, shape.Angle, shape.Major, shape.Minor, 0, 0, Array.Empty<(int, int)>()), start));
        }
        var result = new List<TxlBlob>();
        foreach (var (blob, start) in found.OrderByDescending(f => f.Blob.Area).ThenBy(f => f.Start).Take(maxCount))
        {
            var contour = Trace(gray, start % w, start / w);
            double perimeter = 0;
            for (var i = 0; i < contour.Count; i++)
            {
                var a = contour[i]; var b = contour[(i + 1) % contour.Count];
                if (contour.Count > 1) perimeter += (a.X != b.X && a.Y != b.Y) ? Math.Sqrt(2) : 1;
            }
            if (contour.Count == 1) perimeter = 1;
            var circularity = perimeter > 0 ? Math.Min(1, 4 * Math.PI * blob.Area / (perimeter * perimeter)) : 0;
            result.Add(blob with { Perimeter = perimeter, Circularity = circularity, Points = outline ? Simplify(contour, epsilon) : Array.Empty<(int, int)>() });
        }
        return result;
    }

    /// <summary>Moore-neighbour boundary tracing from the first pixel (raster order) of a component.</summary>
    private static List<(int X, int Y)> Trace(TxlImage gray, int sx, int sy)
    {
        var w = gray.Width; var h = gray.Height;
        bool Fg(int x, int y) => x >= 0 && y >= 0 && x < w && y < h && gray.Data[y * w + x] != 0;
        var points = new List<(int X, int Y)> { (sx, sy) };
        int cx = sx, cy = sy, dir = 0; // dir: where the backtrack pixel is, as an index into Clockwise (start: west)
        var limit = 8 * (w + h) + 4 * w * h / 4 + 16; var guard = 0;
        (int, int)? second = null;
        while (guard++ < limit)
        {
            var moved = false;
            for (var k = 1; k <= 8; k++)
            {
                var d = (dir + k) % 8; var nx = cx + Clockwise[d].Dx; var ny = cy + Clockwise[d].Dy;
                if (!Fg(nx, ny)) continue;
                var pd = (dir + k - 1) % 8; var bx = cx + Clockwise[pd].Dx; var by = cy + Clockwise[pd].Dy; // last background pixel examined
                cx = nx; cy = ny;
                var rel = (bx - cx, by - cy); dir = Array.FindIndex(Clockwise, c => c == rel); if (dir < 0) dir = 0;
                moved = true;
                break;
            }
            if (!moved) break; // isolated pixel
            // Done when the first step (start -> second pixel) is about to repeat.
            if (second is null) second = (cx, cy);
            else if (points[^1] == (sx, sy) && second == (cx, cy)) { points.RemoveAt(points.Count - 1); break; }
            points.Add((cx, cy));
        }
        return points;
    }

    /// <summary>Douglas-Peucker simplification of a closed outline.</summary>
    private static IReadOnlyList<(int X, int Y)> Simplify(List<(int X, int Y)> contour, double epsilon)
    {
        if (contour.Count <= 3 || epsilon <= 0) return contour;
        var open = new List<(int X, int Y)>(contour) { contour[0] };
        var keep = new bool[open.Count]; keep[0] = keep[^1] = true;
        var work = new Stack<(int From, int To)>(); work.Push((0, open.Count - 1));
        while (work.Count > 0)
        {
            var (from, to) = work.Pop();
            double best = 0; var index = -1;
            for (var i = from + 1; i < to; i++)
            {
                var d = Distance(open[i], open[from], open[to]);
                if (d > best) { best = d; index = i; }
            }
            if (index >= 0 && best > epsilon) { keep[index] = true; work.Push((from, index)); work.Push((index, to)); }
        }
        var result = new List<(int X, int Y)>();
        for (var i = 0; i < open.Count - 1; i++) if (keep[i]) result.Add(open[i]);
        return result;
    }

    private static double Distance((int X, int Y) p, (int X, int Y) a, (int X, int Y) b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y; var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-9) return Math.Sqrt((p.X - a.X) * (double)(p.X - a.X) + (p.Y - a.Y) * (double)(p.Y - a.Y));
        return Math.Abs(dy * p.X - dx * p.Y + b.X * (double)a.Y - b.Y * (double)a.X) / length;
    }

    public static string BlobsJson(IReadOnlyList<TxlBlob> blobs, bool outline)
    {
        var sb = new StringBuilder("[");
        for (var i = 0; i < blobs.Count; i++)
        {
            var b = blobs[i];
            if (i > 0) sb.Append(',');
            sb.Append($"{{\"x\":{Fmt(b.X)},\"y\":{Fmt(b.Y)},\"area\":{b.Area},\"left\":{b.Left},\"top\":{b.Top},\"width\":{b.Width},\"height\":{b.Height},\"angle\":{Fmt(b.Angle)},\"major\":{Fmt(b.Major)},\"minor\":{Fmt(b.Minor)},\"perimeter\":{Fmt(b.Perimeter)},\"circularity\":{b.Circularity.ToString("0.###", CultureInfo.InvariantCulture)}");
            if (outline) sb.Append(",\"vertices\":").Append(b.Points.Count).Append(",\"points\":[").Append(string.Join(",", b.Points.Select(p => $"[{p.X},{p.Y}]"))).Append(']');
            sb.Append('}');
        }
        return sb.Append(']').ToString();
    }
}
