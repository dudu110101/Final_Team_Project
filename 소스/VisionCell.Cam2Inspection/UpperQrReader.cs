using System.Text.RegularExpressions;
using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

public sealed record QrCode(string Text, int? Number, string Status, Point2f[] Polygon, string Method);
public sealed record QrReading(string Status, IReadOnlyList<QrCode> Codes, int RejectedPolygons);

public sealed partial class UpperQrReader : IDisposable
{
    private readonly QRCodeDetector _detector = new();
    private readonly int _maxSide;
    private readonly bool _retryRotation;

    public UpperQrReader(int maxSide = 1280, bool retryRotation = true)
    {
        if (maxSide is < 256 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(maxSide), "QR 검사 최대 크기는 256~4096입니다.");
        _maxSide = maxSide;
        _retryRotation = retryRotation;
    }

    public QrReading Read(Mat frame, bool quick = false)
    {
        if (frame.Empty() || frame.Type() != MatType.CV_8UC3)
            throw new ArgumentException("BGR 컬러 이미지가 필요합니다.", nameof(frame));
        double scale = Math.Min(1, (double)_maxSide / Math.Max(frame.Width, frame.Height));
        using var scaled = new Mat();
        if (scale < 1)
            Cv2.Resize(frame, scaled, new Size(Math.Max(1, (int)Math.Round(scale * frame.Width)),
                Math.Max(1, (int)Math.Round(scale * frame.Height))), interpolation: InterpolationFlags.Area);
        using var gray = new Mat();
        Cv2.CvtColor(scale < 1 ? scaled : frame, gray, ColorConversionCodes.BGR2GRAY);

        int rejected = 0;
        var codes = new List<QrCode>();
        Add(gray, rotated: false, quick);
        if (!quick && _retryRotation && (codes.Count == 0 || codes.Any(code => code.Text.Length == 0)))
        {
            using var rotated = new Mat();
            Cv2.Rotate(gray, rotated, RotateFlags.Rotate90Clockwise);
            Add(rotated, rotated: true, quick: false);
        }
        var sorted = codes.OrderBy(code => code.Polygon.Average(point => point.Y))
            .ThenBy(code => code.Polygon.Average(point => point.X)).ToArray();
        var statuses = sorted.Select(code => code.Status).Distinct().ToArray();
        string status = statuses.Length switch { 0 => "NO_QR", 1 => statuses[0], _ => "MIXED" };
        return new QrReading(status, sorted, rejected);

        void Add(Mat image, bool rotated, bool quick)
        {
            double scaleX = (double)frame.Width / gray.Width;
            double scaleY = (double)frame.Height / gray.Height;
            foreach (var (text, vertices) in Detect(image, quick))
            {
                var original = vertices.Select(point => rotated
                    ? new Point2f((float)(point.Y * scaleX), (float)((gray.Height - 1 - point.X) * scaleY))
                    : new Point2f((float)(point.X * scaleX), (float)(point.Y * scaleY))).ToArray();
                if (!ValidPolygon(original, frame.Width, frame.Height))
                {
                    rejected++;
                    continue;
                }

                double x = original.Average(point => (double)point.X);
                double y = original.Average(point => (double)point.Y);
                double distance = Math.Max(3, Math.Sqrt(Area(original)) * 0.25);
                int previous = codes.FindIndex(code => Distance(x, y, code.Polygon.Average(point => (double)point.X),
                    code.Polygon.Average(point => (double)point.Y)) < distance);
                if (previous >= 0)
                {
                    if (codes[previous].Text.Length > 0 || text.Length == 0)
                        continue;
                    codes.RemoveAt(previous);
                }
                int? number = RegisteredNumber(text);
                string codeStatus = text.Length == 0 ? "UNREADABLE" : number is >= 1 and <= 15 ? "REGISTERED" : "UNREGISTERED";
                var rounded = original.Select(point => new Point2f((float)Math.Round(point.X, 2), (float)Math.Round(point.Y, 2))).ToArray();
                codes.Add(new QrCode(text, number, codeStatus, rounded, rotated ? "rotate_90" : "original"));
            }
        }
    }

    private List<(string Text, Point2f[] Vertices)> Detect(Mat gray, bool quick)
    {
        var candidates = new List<(string Text, Point2f[] Vertices)>();
        if (!quick && _detector.DetectMulti(gray, out Point2f[] multi) && multi.Length != 0)
        {
            _detector.DecodeMulti(gray, multi, out string?[] text);
            for (int i = 0; i + 3 < multi.Length; i += 4)
                candidates.Add((i / 4 < text.Length ? text[i / 4] ?? "" : "", multi[i..(i + 4)]));
        }
        if (!candidates.Any(code => code.Text.Length > 0))
        {
            string text = _detector.DetectAndDecode(gray, out Point2f[] single);
            if (single.Length > 0)
                candidates.Add((text, single));
        }
        return candidates;
    }

    public static int? RegisteredNumber(string text)
    {
        var result = Pattern().Match(text.Trim());
        if (!result.Success)
            return null;
        return int.Parse(result.Groups[1].Success ? result.Groups[1].Value : result.Groups[2].Value,
            System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static bool ValidPolygon(Point2f[] points, int width, int height, double? maxSide = null)
    {
        if (points.Length != 4 || points.Any(point => !float.IsFinite(point.X) || !float.IsFinite(point.Y) ||
            point.X < 0 || point.X >= width || point.Y < 0 || point.Y >= height))
            return false;

        var sides = new double[4];
        var signs = new int[4];
        for (int i = 0; i < 4; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % 4];
            var c = points[(i + 2) % 4];
            sides[i] = Distance(a.X, a.Y, b.X, b.Y);
            signs[i] = Math.Sign(((double)b.X - a.X) * (c.Y - b.Y) - ((double)b.Y - a.Y) * (c.X - b.X));
        }
        double longest = sides.Max();
        return signs[0] != 0 && signs.All(sign => sign == signs[0]) &&
            sides.Min() >= Math.Max(3, 0.30 * longest) && Area(points) >= 0.25 * longest * longest &&
            (maxSide is null || longest <= maxSide);
    }

    private static double Area(Point2f[] points)
    {
        double signed = 0;
        for (int i = 0; i < points.Length; i++)
        {
            var next = points[(i + 1) % points.Length];
            signed += (double)points[i].X * next.Y - (double)points[i].Y * next.X;
        }
        return Math.Abs(signed) / 2;
    }

    private static double Distance(double x0, double y0, double x1, double y1)
    {
        double x = x1 - x0;
        double y = y1 - y0;
        return Math.Sqrt(x * x + y * y);
    }

    [GeneratedRegex(@"\A(?:기어 ([0-9]{3})|([1-9]|1[0-5]))\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public void Dispose() => _detector.Dispose();
}
