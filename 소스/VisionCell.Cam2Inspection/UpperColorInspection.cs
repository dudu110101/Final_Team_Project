using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

public sealed record GearCaptureProfile(double Area, double Radius, int BrightnessFloor)
{
    public (bool Occupied, bool Valid, bool Centered) Observe(Mat frame, Rect roi, GearOutline? gear)
    {
        using var area = new Mat(frame, roi);
        using var gray = new Mat();
        using var bright = new Mat();
        Cv2.CvtColor(area, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Threshold(gray, bright, BrightnessFloor - 1, 255, ThresholdTypes.Binary);
        bool occupied = Cv2.CountNonZero(bright) >= Area * 0.10;
        if (!occupied || gear is null)
            return (occupied, false, false);
        var bounds = gear.Bounds;
        if (gear.Radius / Radius is < 0.72 or > 1.35 || Cv2.ContourArea(gear.Contour) / Area is < 0.45 or > 1.65 ||
            Math.Min(bounds.Width, bounds.Height) < 0.65 * Math.Max(bounds.Width, bounds.Height))
            return (true, false, false);
        using var gearBox = new Mat(bright, new Rect(bounds.Left - roi.Left, bounds.Top - roi.Top, bounds.Width, bounds.Height));
        if (Cv2.CountNonZero(gearBox) < Area * 0.32)
            return (true, false, false);
        bool centered = roi.Left + 0.20 * roi.Width <= gear.Center.X && gear.Center.X <= roi.Left + 0.80 * roi.Width &&
            roi.Top + 0.20 * roi.Height <= gear.Center.Y && gear.Center.Y <= roi.Top + 0.80 * roi.Height;
        return (true, true, centered);
    }
}

public sealed record ColorRegion(Rect Bounds, int Area, Point2d Center, Point2d RelativeCenter);
public sealed record ColorFinding(string Status, IReadOnlyList<ColorRegion> Regions, IReadOnlyList<Point[]> Contours)
{
    public int TotalArea => Regions.Sum(region => region.Area);
}

public sealed class UpperColorInspection
{
    private readonly double[] _gains;
    private readonly int _minArea;
    private readonly int _noiseSize;

    public double SaturationLimit { get; }
    public double ChromaLimit { get; }
    public GearCaptureProfile CaptureProfile { get; }

    public UpperColorInspection(string referencePath, int minArea = 40, double margin = 15, int noiseSize = 5)
    {
        if (minArea is < 1 or > 100000 || !double.IsFinite(margin) || margin is < 5 or > 80 ||
            noiseSize is not (1 or 3 or 5 or 7))
            throw new ArgumentException("이물질 최소 면적, 색 허용 여유 또는 색 잡음 제거 폭을 확인하세요.");
        _minArea = minArea;
        _noiseSize = noiseSize;
        using var image = Cv2.ImDecode(File.ReadAllBytes(referencePath), ImreadModes.Color);
        if (image.Empty())
            throw new InvalidDataException($"정상 색 기준 사진을 읽을 수 없습니다: {referencePath}");
        var (gear, _) = UpperGearGeometry.Measure(image);
        if (gear is null)
            throw new InvalidDataException("색 기준 사진에서 기어를 찾지 못했습니다.");
        using var mask = SurfaceMask(image.Size(), gear, new Point());
        image.GetArray(out Vec3b[] pixels);
        mask.GetArray(out byte[] surface);
        var blue = new List<double>();
        var green = new List<double>();
        var red = new List<double>();
        for (int i = 0; i < pixels.Length; i++)
        {
            var item = pixels[i];
            if (surface[i] == 0 || Math.Max(item.Item0, Math.Max(item.Item1, item.Item2)) <= 40)
                continue;
            blue.Add(item.Item0);
            green.Add(item.Item1);
            red.Add(item.Item2);
        }
        if (blue.Count < 100)
            throw new InvalidDataException("정상 회색 표면이 충분히 보이는 기준 사진이 필요합니다.");
        double[] median = [Statistics.Median(blue), Statistics.Median(green), Statistics.Median(red)];
        if (median.Min() < 20)
            throw new InvalidDataException("기준 사진이 너무 어둡습니다.");
        double brightness = median[0] * 0.114 + median[1] * 0.587 + median[2] * 0.299;
        CaptureProfile = new GearCaptureProfile(Cv2.ContourArea(gear.Contour), gear.Radius, Math.Max(28, (int)Math.Round(brightness * 0.58)));
        _gains = median.Select(value => median.Average() / value).ToArray();

        var saturations = new List<double>();
        var chromas = new List<double>();
        foreach (double gain in new[] { 0.6, 1.0, 1.3 })
        {
            using var sample = new Mat();
            Cv2.ConvertScaleAbs(image, sample, gain);
            var (sampleGear, _) = UpperGearGeometry.Measure(sample);
            if (sampleGear is null)
                continue;
            using var valid = SurfaceMask(sample.Size(), sampleGear, new Point());
            valid.GetArray(out byte[] maskBytes);
            var (hsv, chroma) = ColorChannels(sample);
            var saturation = new List<double>();
            var distances = new List<double>();
            for (int i = 0; i < hsv.Length; i++)
            {
                if (maskBytes[i] == 0 || hsv[i].Item2 <= 90)
                    continue;
                saturation.Add(hsv[i].Item1);
                distances.Add(chroma[i]);
            }
            if (saturation.Count >= 100)
            {
                saturation.Sort();
                distances.Sort();
                saturations.Add(Statistics.PercentileOfSorted(saturation.ToArray(), 0.999));
                chromas.Add(Statistics.PercentileOfSorted(distances.ToArray(), 0.999));
            }
        }
        if (saturations.Count == 0)
            throw new InvalidDataException("색 기준 사진이 너무 어둡거나 표면을 분리하지 못했습니다.");
        SaturationLimit = Math.Max(40, saturations.Max() + margin);
        if (SaturationLimit >= 255)
            throw new InvalidDataException("색 기준 사진의 채도가 너무 높습니다. 깨끗한 회색 기준품으로 다시 촬영하세요.");
        ChromaLimit = Math.Max(15, chromas.Max() + margin * 0.4);
    }

    public ColorFinding Inspect(Mat frame, GearOutline? gear)
    {
        if (gear is null)
            return new ColorFinding("NO_GEAR", [], []);
        int padding = 2 + _noiseSize / 2;
        var bounds = gear.Bounds;
        int left = Math.Max(0, bounds.Left - padding) / 2 * 2;
        int top = Math.Max(0, bounds.Top - padding) / 2 * 2;
        int right = Math.Min(frame.Width, bounds.Right + padding);
        int bottom = Math.Min(frame.Height, bounds.Bottom + padding);
        using var crop = new Mat(frame, new Rect(left, top, right - left, bottom - top));
        using var mask = SurfaceMask(crop.Size(), gear, new Point(-left, -top));
        mask.GetArray(out byte[] maskBytes);
        var (hsv, chroma) = ColorChannels(crop);
        var colored = new byte[hsv.Length];
        for (int i = 0; i < colored.Length; i++)
            if (maskBytes[i] > 0 && hsv[i].Item2 > 40 && hsv[i].Item1 > SaturationLimit && chroma[i] > ChromaLimit)
                colored[i] = 255;
        using var filtered = new Mat(crop.Height, crop.Width, MatType.CV_8UC1);
        filtered.SetArray(colored);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(_noiseSize, _noiseSize));
        Cv2.MorphologyEx(filtered, filtered, MorphTypes.Open, kernel);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        int count = Cv2.ConnectedComponentsWithStats(filtered, labels, stats, centers);
        var regions = new List<ColorRegion>();
        var contours = new List<Point[]>();
        for (int label = 1; label < count; label++)
        {
            int area = stats.At<int>(label, 4);
            if (area < _minArea)
                continue;
            var rect = new Rect(stats.At<int>(label, 0), stats.At<int>(label, 1), stats.At<int>(label, 2), stats.At<int>(label, 3));
            using var component = new Mat(labels, rect);
            using var region = new Mat();
            Cv2.InRange(component, new Scalar(label), new Scalar(label), region);
            var origin = new Point(rect.X + left, rect.Y + top);
            Cv2.FindContours(region, out Point[][] found, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple, origin);
            contours.AddRange(found);

            double x = (Math.Round(centers.At<double>(label, 0) * area) + left * area) / area;
            double y = (Math.Round(centers.At<double>(label, 1) * area) + top * area) / area;
            regions.Add(new ColorRegion(new Rect(origin.X, origin.Y, rect.Width, rect.Height), area,
                new Point2d(Math.Round(x, 2), Math.Round(y, 2)),
                new Point2d(Math.Round((x - gear.Center.X) / gear.Radius, 4), Math.Round((y - gear.Center.Y) / gear.Radius, 4))));
        }
        return new ColorFinding(regions.Count > 0 ? "CANDIDATE" : "CLEAR", regions, contours);
    }

    private (Vec3b[] Hsv, float[] Chroma) ColorChannels(Mat image)
    {
        using var contiguous = image.IsContinuous() ? null : image.Clone();
        (contiguous ?? image).GetArray(out Vec3b[] values);
        for (int i = 0; i < values.Length; i++)
            values[i] = new Vec3b(Balance(values[i].Item0, _gains[0]), Balance(values[i].Item1, _gains[1]), Balance(values[i].Item2, _gains[2]));
        using var balanced = new Mat(image.Height, image.Width, MatType.CV_8UC3);
        balanced.SetArray(values);
        using var hsv = new Mat();
        using var lab = new Mat();
        Cv2.CvtColor(balanced, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.CvtColor(balanced, lab, ColorConversionCodes.BGR2Lab);
        hsv.GetArray(out Vec3b[] hsvPixels);
        lab.GetArray(out Vec3b[] labPixels);
        var chroma = new float[values.Length];
        for (int i = 0; i < chroma.Length; i++)
        {
            int a = labPixels[i].Item1 - 128;
            int b = labPixels[i].Item2 - 128;
            chroma[i] = MathF.Sqrt(a * a + b * b);
        }
        return (hsvPixels, chroma);
    }

    private static byte Balance(byte value, double gain) => (byte)Math.Clamp(value * gain, 0, 255);

    private static Mat SurfaceMask(Size size, GearOutline gear, Point offset)
    {
        var mask = new Mat(size, MatType.CV_8UC1, Scalar.Black);
        try
        {
            using var holes = new Mat(size, MatType.CV_8UC1, Scalar.Black);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
            Cv2.DrawContours(mask, [gear.Contour], -1, Scalar.White, -1, offset: offset);
            Cv2.Erode(mask, mask, kernel);
            foreach (var hole in gear.Holes)
                Cv2.DrawContours(holes, [hole.Contour], -1, Scalar.White, -1, offset: offset);
            Cv2.Dilate(holes, holes, kernel);
            mask.SetTo(Scalar.Black, holes);
            return mask;
        }
        catch
        {
            mask.Dispose();
            throw;
        }
    }
}
