using System.Diagnostics;
using OpenCvSharp;
using OpenCvSharp.Internal;
using OpenCvSharp.Internal.Vectors;

namespace VisionCell.Cam2Inspection;

public sealed record QrCapture(long Sequence, Mat Frame, Rect Gear)
{
    internal Point[]? Contour { get; init; }
}
public sealed record ProductQrResult(QrReading Reading, long? Sequence, string? Method, bool MissConfirmed);

public sealed class UpperProductQr : IDisposable
{
    private readonly UpperQrReader _reader = new();
    private readonly QRCodeDetector _decoder = new();
    private PrintedQrDecoder? _printed;

    public ProductQrResult Inspect(IEnumerable<QrCapture> candidates, Rect? roi, Point2f displacement, bool recovery = true)
    {
        var scans = candidates.ToArray();
        var result = new QrReading("NO_QR", [], 0);
        var payloads = new Dictionary<(int?, string), QrCode>();
        long? sequence = null;
        string? method = null;
        int rejected = 0;
        foreach (var scan in scans)
        {
            Record(scan, Scan(scan, roi, "original", displacement), "original");
            if (result.Status == "MIXED")
                break;
        }

        bool NeedsRetry() => result.Status is "NO_QR" or "UNREADABLE";
        if (recovery && scans.Length > 0 && NeedsRetry())
        {
            var labels = new List<(QrCapture Capture, LabelPatch[] Patches)>();
            try
            {
                foreach (var scan in scans)
                {
                    using var gear = new Mat(scan.Frame, scan.Gear);
                    var patches = Rectify(gear);
                    if (patches.Length > 0)
                        labels.Add((scan, patches));
                }
                var ordered = labels.OrderByDescending(item => item.Patches[0].Score).ToArray();
                foreach (var (scan, patches) in ordered.Take(2))
                {
                    Record(scan, ReadPatches(scan, roi, patches), "rectify");
                    if (!NeedsRetry())
                        break;
                }
                if (NeedsRetry())
                {
                    var chosen = ordered.Length > 0 ? ordered[0].Capture : scans.FirstOrDefault(scan => scan.Sequence == sequence) ?? scans[0];
                    foreach (string retry in new[] { "sharpen", "deblur" })
                    {
                        Record(chosen, Scan(chosen, roi, retry, displacement), retry);
                        if (!NeedsRetry())
                            break;
                    }
                }
            }
            finally
            {
                foreach (var (_, patches) in labels)
                    foreach (var patch in patches)
                        patch.Dispose();
            }
        }
        if (recovery && scans.Length > 0 && NeedsRetry())
        {
            try
            {
                var extra = new UpperQrFallback(_decoder, ReadPrinted);
                var sticker = new UpperQrStickerRecovery(_decoder, ReadPrinted);
                var recoveredQr = extra.Read(scans, roi, sequence) ?? sticker.Read(scans, roi, sequence);
                if (recoveredQr is { } recovered)
                    Record(recovered.Capture, new QrReading("REGISTERED", [recovered.Code], 0), recovered.Code.Method);
            }
            catch (OpenCVException)
            {
                // Keep the production result if an optional preprocessing step fails.
            }
        }
        return new ProductQrResult(result with { RejectedPolygons = rejected }, sequence, method,
            result.Status == "NO_QR" && scans.Length >= 2);

        void Record(QrCapture scan, QrReading reading, string preprocessing)
        {
            rejected += reading.RejectedPolygons;
            var codes = Consolidate(reading.Codes);
            var readable = new Dictionary<(int?, string), QrCode>();
            foreach (var code in codes.Where(code => code.Text.Length > 0))
                readable.TryAdd(Payload(code), code);
            foreach (var (key, code) in readable)
                payloads[key] = code;
            if (readable.Count == 0 && (codes.Count == 0 || result.Status != "NO_QR"))
                return;
            string status = payloads.Count > 1 ? "MIXED" : readable.Count > 0 ? readable.First().Value.Status : "UNREADABLE";
            if (status == result.Status && status != "MIXED")
                return;
            result = new QrReading(status, readable.Count > 0 ? readable.Values.ToArray() : codes, 0);
            sequence = scan.Sequence;
            method = preprocessing;
        }
    }

    private string ReadPrinted(Mat image)
    {
        _printed ??= new PrintedQrDecoder();
        return _printed.Read(image);
    }

    private QrReading Scan(QrCapture scan, Rect? roi, string method, Point2f displacement)
    {
        var gear = scan.Gear;
        var bounds = roi ?? new Rect(0, 0, scan.Frame.Width, scan.Frame.Height);
        int margin = Math.Max(8, (int)Math.Round(Math.Min(gear.Width, gear.Height) * 0.25));
        int x = Math.Max(bounds.Left, gear.Left - margin);
        int y = Math.Max(bounds.Top, gear.Top - margin);
        int right = Math.Min(bounds.Right, gear.Right + margin);
        int bottom = Math.Min(bounds.Bottom, gear.Bottom + margin);
        using var crop = new Mat(scan.Frame, new Rect(x, y, right - x, bottom - y));
        using var processed = method == "original" ? null : Preprocess(crop, method, displacement);
        var reading = _reader.Read(processed ?? crop, quick: true);
        return Filter(scan.Gear, bounds, reading, x, y);
    }

    private static QrReading Filter(Rect gear, Rect bounds, QrReading reading, int x, int y)
    {
        var acceptable = new List<QrCode>();
        foreach (var code in reading.Codes)
        {
            var points = code.Polygon.Select(point => new Point2f(point.X + x, point.Y + y)).ToArray();
            var local = points.Select(point => new Point2f(point.X - bounds.Left, point.Y - bounds.Top)).ToArray();
            bool decoded = code.Text.Length > 0;
            if (!UpperQrReader.ValidPolygon(local, bounds.Width, bounds.Height, decoded ? null : 0.38 * Math.Min(gear.Width, gear.Height)))
                continue;
            float cx = points.Average(point => point.X);
            float cy = points.Average(point => point.Y);
            if (!decoded && (cx < gear.Left || cx >= gear.Right || cy < gear.Top || cy >= gear.Bottom))
                continue;
            acceptable.Add(code with { Polygon = points });
        }
        var statuses = acceptable.Select(code => code.Status).Distinct().ToArray();
        string status = statuses.Length switch { 0 => "NO_QR", 1 => statuses[0], _ => "MIXED" };
        return new QrReading(status, acceptable, reading.RejectedPolygons + reading.Codes.Count - acceptable.Count);
    }

    private static LabelPatch[] Rectify(Mat bgr)
    {
        double min = Math.Max(12, 0.06 * Math.Min(bgr.Width, bgr.Height));
        double max = 0.38 * Math.Min(bgr.Width, bgr.Height);
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        gray.GetArray(out byte[] bytes);
        double[] pixels = Array.ConvertAll(bytes, value => (double)value);
        Array.Sort(pixels);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        var proposals = new List<(double Score, RotatedRect Rectangle)>();
        foreach (double rank in new[] { 0.85, 0.93, 0.97 })
        {
            double threshold = Math.Round(Math.Clamp(Statistics.PercentileOfSorted(pixels, rank) + 8, 75, 240));
            using var binary = new Mat();
            Cv2.Threshold(gray, binary, threshold, 255, ThresholdTypes.Binary);
            Cv2.MorphologyEx(binary, binary, MorphTypes.Close, kernel);
            Cv2.FindContours(binary, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var contour in contours)
            {
                var rectangle = Cv2.MinAreaRect(contour);
                double a = rectangle.Size.Width;
                double b = rectangle.Size.Height;
                double area = Cv2.ContourArea(contour);
                if (Math.Min(a, b) < min || Math.Max(a, b) > max || Math.Min(a, b) < 0.62 * Math.Max(a, b) ||
                    area < 0.34 * a * b)
                    continue;
                proposals.Add((area / (1 + Math.Abs(Math.Log(a / b))), rectangle));
            }
        }

        Point2f[] target = [new(30, 30), new(161, 30), new(161, 161), new(30, 161)];
        var selected = new List<(Point2f Center, LabelPatch Patch)>();
        try
        {
            foreach (var (_, rectangle) in proposals.OrderByDescending(item => item.Score))
            {
                if (selected.Count == 2)
                    break;
                if (selected.Any(item => Norm(item.Center - rectangle.Center) < 10))
                    continue;
                var corners = rectangle.Points();
                using var transform = Cv2.GetPerspectiveTransform(corners, target);
                using var patch = new Mat();
                Cv2.WarpPerspective(gray, patch, transform, new Size(192, 192), InterpolationFlags.Cubic,
                    BorderTypes.Constant, Scalar.White);
                foreach (var border in new Rect[] { new(0, 0, 192, 30), new(0, 162, 192, 30), new(0, 30, 30, 132), new(162, 30, 30, 132) })
                {
                    using var area = new Mat(patch, border);
                    area.SetTo(Scalar.White);
                }
                using var center = new Mat(patch, new Rect(36, 36, 120, 120));
                using var contiguous = center.Clone();
                contiguous.GetArray(out byte[] centerPixels);
                double[] values = Array.ConvertAll(centerPixels, value => (double)value);
                Array.Sort(values);
                using var laplacian = new Mat();
                Cv2.Laplacian(contiguous, laplacian, MatType.CV_32F);
                Cv2.MeanStdDev(laplacian, out _, out Scalar deviation);
                double contrast = Statistics.PercentileOfSorted(values, 0.9) - Statistics.PercentileOfSorted(values, 0.1);
                var inverse = new Mat();
                Cv2.Invert(transform, inverse);
                selected.Add((rectangle.Center, new LabelPatch(patch.Clone(), inverse, corners, contrast * deviation.Val0)));
            }
            return selected.OrderByDescending(item => item.Patch.Score).Select(item => item.Patch).ToArray();
        }
        catch
        {
            foreach (var (_, patch) in selected)
                patch.Dispose();
            throw;
        }
    }

    private QrReading ReadPatches(QrCapture scan, Rect? roi, LabelPatch[] patches)
    {
        long start = Stopwatch.GetTimestamp();
        bool HasTime() => Stopwatch.GetElapsedTime(start).TotalSeconds < 0.30;
        var codes = new List<QrCode>();
        foreach (var patch in patches)
        {
            foreach (bool adaptive in new[] { false, true })
            {
                if (!HasTime())
                    break;
                using var corrected = new Mat();
                if (adaptive)
                    Cv2.AdaptiveThreshold(patch.Image, corrected, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.Binary, 25, 4);
                var image = adaptive ? corrected : patch.Image;
                string text;
                Point2f[] polygon;
                try
                {
                    text = _decoder.DetectAndDecode(image, out var points);
                    polygon = text.Length > 0 && points.Length == 4 ? Cv2.PerspectiveTransform(points, patch.Inverse) : patch.Corners;
                    if (text.Length == 0 && HasTime())
                        text = ReadPrinted(image);
                }
                catch (OpenCVException)
                {
                    continue;
                }
                if (text.Length == 0)
                    continue;
                int? number = UpperQrReader.RegisteredNumber(text);
                string status = number is >= 1 and <= 15 ? "REGISTERED" : "UNREGISTERED";
                codes.Add(new QrCode(text, number, status, polygon, adaptive ? "rectified_adaptive" : "rectified_gray"));
                break;
            }
        }
        var bounds = roi ?? new Rect(0, 0, scan.Frame.Width, scan.Frame.Height);
        return Filter(scan.Gear, bounds, new QrReading("NO_QR", codes, 0), scan.Gear.Left, scan.Gear.Top);
    }

    private static Mat Preprocess(Mat crop, string method, Point2f displacement)
    {
        using var gray = new Mat();
        Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        using var corrected = method == "sharpen" ? Sharpen(gray) : Deblur(gray, displacement);
        var bgr = new Mat();
        Cv2.CvtColor(corrected, bgr, ColorConversionCodes.GRAY2BGR);
        return bgr;
    }

    private static Mat Sharpen(Mat gray)
    {
        using var blurred = new Mat();
        Cv2.GaussianBlur(gray, blurred, new Size(0, 0), 1.15);
        var output = new Mat();
        Cv2.AddWeighted(gray, 2.1, blurred, -1.1, 0, output);
        return output;
    }

    private static Mat Deblur(Mat gray, Point2f displacement)
    {
        const int pad = 8;
        using var border = new Mat();
        Cv2.CopyMakeBorder(gray, border, pad, pad, pad, pad, BorderTypes.Reflect101);
        using var kernel = new Mat(7, 7, MatType.CV_32FC1, Scalar.Black);
        double magnitude = Norm(displacement);
        if (magnitude >= 2)
        {
            int dx = (int)Math.Round(displacement.X / magnitude * 3);
            int dy = (int)Math.Round(displacement.Y / magnitude * 3);
            Cv2.Line(kernel, new Point(3 - dx, 3 - dy), new Point(3 + dx, 3 + dy), Scalar.All(1));
        }
        else
        {
            using var gaussian = Cv2.GetGaussianKernel(7, 1.25, MatType.CV_32F)
                ?? throw new InvalidOperationException("QR 모션 복원 필터를 만들 수 없습니다.");
            for (int y = 0; y < 7; y++)
                for (int x = 0; x < 7; x++)
                    kernel.Set(y, x, gaussian.At<float>(y) * gaussian.At<float>(x));
        }

        int width = border.Width;
        int height = border.Height;
        float sum = (float)Cv2.Sum(kernel).Val0;
        var impulse = new float[width * height];
        for (int row = 0; row < 7; row++)
            for (int column = 0; column < 7; column++)
                impulse[(row - 3 + height) % height * width + (column - 3 + width) % width] = kernel.At<float>(row, column) / sum;
        using var response = new Mat(height, width, MatType.CV_32FC1);
        response.SetArray(impulse);
        using var transfer = new Mat();
        Cv2.Dft(response, transfer, DftFlags.ComplexOutput);
        transfer.GetArray(out Vec2f[] frequencies);
        for (int i = 0; i < frequencies.Length; i++)
        {
            var v = frequencies[i];
            float power = v.Item0 * v.Item0 + v.Item1 * v.Item1 + 0.025f;
            frequencies[i] = new Vec2f(v.Item0 / power, -v.Item1 / power);
        }
        transfer.SetArray(frequencies);
        using var input = new Mat();
        border.ConvertTo(input, MatType.CV_32FC1);
        using var spectrum = new Mat();
        using var product = new Mat();
        using var restored = new Mat();
        Cv2.Dft(input, spectrum, DftFlags.ComplexOutput);
        Cv2.MulSpectrums(spectrum, transfer, product, DftFlags.None);
        Cv2.Idft(product, restored, DftFlags.Scale | DftFlags.RealOutput);
        using var view = new Mat(restored, new Rect(pad, pad, gray.Width, gray.Height));
        using var pixels = view.Clone();
        pixels.GetArray(out float[] values);
        var output = new Mat(gray.Height, gray.Width, MatType.CV_8UC1);
        output.SetArray(Array.ConvertAll(values, value => (byte)Math.Clamp(value, 0, 255)));
        return output;
    }

    private static IReadOnlyList<QrCode> Consolidate(IReadOnlyList<QrCode> codes)
    {
        var unique = new List<(QrCode Code, Rect2d Bounds)>();
        foreach (var code in codes.OrderBy(item => item.Text.Length == 0))
        {
            var points = code.Polygon;
            double left = points.Min(point => point.X);
            double top = points.Min(point => point.Y);
            var box = new Rect2d(left, top, points.Max(point => point.X) - left, points.Max(point => point.Y) - top);
            bool duplicate = unique.Any(item =>
            {
                if (code.Text.Length > 0 && item.Code.Text.Length > 0 && Payload(code) != Payload(item.Code))
                    return false;
                var old = item.Bounds;
                double area = Math.Max(0, Math.Min(box.Right, old.Right) - Math.Max(box.Left, old.Left)) *
                    Math.Max(0, Math.Min(box.Bottom, old.Bottom) - Math.Max(box.Top, old.Top));
                return area > 0 && area >= 0.55 * Math.Min(box.Width * box.Height, old.Width * old.Height);
            });
            if (!duplicate)
                unique.Add((code, box));
        }
        return unique.Select(item => item.Code).ToArray();
    }

    private static (int?, string) Payload(QrCode code) => (code.Number, code.Number is null ? code.Text.Trim() : "");
    private static double Norm(Point2f point) => Math.Sqrt((double)point.X * point.X + (double)point.Y * point.Y);

    public void Dispose()
    {
        _reader.Dispose();
        _decoder.Dispose();
        _printed?.Dispose();
    }

    private sealed record LabelPatch(Mat Image, Mat Inverse, Point2f[] Corners, double Score) : IDisposable
    {
        public void Dispose()
        {
            Image.Dispose();
            Inverse.Dispose();
        }
    }

    // The managed Create overload requires four model paths. The original Python code uses
    // the OpenCV decoder without models, after providing its own cropped label.
    private sealed class PrintedQrDecoder : IDisposable
    {
        private readonly IntPtr _owner;
        private readonly IntPtr _decoder;

        internal PrintedQrDecoder()
        {
            NativeMethods.HandleException(NativeMethods.wechat_qrcode_create1("", "", "", "", out _owner));
            try
            {
                NativeMethods.HandleException(NativeMethods.wechat_qrcode_Ptr_WeChatQRCode_get(_owner, out _decoder));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string Read(Mat image)
        {
            using var input = InputArray.Create(image);
            using var boxes = new VectorOfMat();
            using var texts = new VectorOfString();
            NativeMethods.HandleException(NativeMethods.wechat_qrcode_WeChatQRCode_detectAndDecode(_decoder, input.CvPtr, boxes.CvPtr, texts.CvPtr));
            return texts.ToArray().FirstOrDefault(value => !string.IsNullOrEmpty(value)) ?? "";
        }

        public void Dispose() => NativeMethods.HandleException(NativeMethods.wechat_qrcode_Ptr_delete(_owner));
    }
}
