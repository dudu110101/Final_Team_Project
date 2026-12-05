using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

internal static class UpperLivePreview
{
    internal static byte[] Render(Mat frame, Rect? roi, GearOutline? presence, UpperColorInspection? color,
        UpperLiveQr[] qr)
    {
        using var display = new Mat();
        Cv2.Flip(frame, display, FlipMode.Y);

        if (roi is { } area)
            Cv2.Rectangle(display, new Rect(frame.Width - area.Right, area.Y, area.Width, area.Height),
                new Scalar(255, 120, 0), 2);

        if (presence is not null && roi is { } region && color is not null)
        {
            var (gear, _) = UpperGearGeometry.Measure(frame, region, filterToothValleys: true);
            if (gear is not null)
            {
                DrawContour(display, gear.Contour, new Scalar(0, 255, 0));
                foreach (var hole in gear.Holes)
                    DrawContour(display, hole.Contour, new Scalar(255, 255, 0));

                if (gear.Teeth?.Tips is { } tips)
                {
                    foreach (var tip in tips)
                    {
                        var point = new Point(display.Width - 1 - Math.Round(tip.X), Math.Round(tip.Y));
                        Cv2.Circle(display, point, 5, Scalar.Black, -1, LineTypes.AntiAlias);
                        Cv2.Circle(display, point, 3, new Scalar(0, 255, 255), -1, LineTypes.AntiAlias);
                    }
                }

                var finding = color.Inspect(frame, gear);
                foreach (var outline in finding.Contours)
                    DrawContour(display, outline, new Scalar(255, 0, 255));
                if (finding.Contours.Count > 0)
                {
                    var labelAt = new Point(display.Width - region.Right + 8, Math.Min(display.Height - 5, region.Top + 22));
                    UpperEvidence.DrawText(display, "Color candidate", labelAt);
                }
            }

            var codes = new List<QrCode>();
            foreach (var anchor in qr)
            {
                if (anchor.Locate(frame, presence.Center, region) is { } code)
                    codes.Add(code);
            }
            UpperEvidence.DrawQr(display, codes);
        }

        return UpperEvidence.Encode(display, ".jpg");
    }

    private static void DrawContour(Mat display, Point[] contour, Scalar color)
    {
        var mirrored = Array.ConvertAll(contour, point => new Point(display.Width - 1 - point.X, point.Y));
        Cv2.DrawContours(display, [mirrored], -1, Scalar.Black, 5, LineTypes.AntiAlias);
        Cv2.DrawContours(display, [mirrored], -1, color, 2, LineTypes.AntiAlias);
    }
}

internal sealed record UpperLiveQr(QrCode Code, Point2f SourceCenter, Rect Bounds, byte[] Template)
{
    internal static UpperLiveQr[] Create(Mat source, Point2f center, IReadOnlyList<QrCode> codes)
    {
        var anchors = new List<UpperLiveQr>();
        foreach (var code in codes)
        {
            if (!UpperQrReader.ValidPolygon(code.Polygon, source.Width, source.Height))
                continue;

            int left = (int)Math.Floor(code.Polygon.Min(point => point.X));
            int top = (int)Math.Floor(code.Polygon.Min(point => point.Y));
            int right = Math.Min(source.Width, (int)Math.Ceiling(code.Polygon.Max(point => point.X)) + 1);
            int bottom = Math.Min(source.Height, (int)Math.Ceiling(code.Polygon.Max(point => point.Y)) + 1);
            var bounds = new Rect(left, top, right - left, bottom - top);
            using var section = new Mat(source, bounds);
            using var gray = new Mat();
            Cv2.CvtColor(section, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.MeanStdDev(gray, out _, out Scalar deviation);
            if (deviation.Val0 >= 8 && gray.GetArray(out byte[] pixels))
                anchors.Add(new UpperLiveQr(code, center, bounds, pixels));
        }
        return anchors.ToArray();
    }

    internal QrCode? Locate(Mat frame, Point2f center, Rect roi)
    {
        int expectedLeft = Bounds.Left + (int)Math.Round(center.X - SourceCenter.X);
        int expectedTop = Bounds.Top + (int)Math.Round(center.Y - SourceCenter.Y);
        int margin = Math.Clamp(Math.Max(Bounds.Width, Bounds.Height) / 3, 6, 24);
        int left = Math.Max(roi.Left, expectedLeft - margin);
        int top = Math.Max(roi.Top, expectedTop - margin);
        int right = Math.Min(roi.Right, expectedLeft + Bounds.Width + margin);
        int bottom = Math.Min(roi.Bottom, expectedTop + Bounds.Height + margin);
        if (right - left < Bounds.Width || bottom - top < Bounds.Height)
            return null;

        using var search = new Mat(frame, new Rect(left, top, right - left, bottom - top));
        using var gray = new Mat();
        Cv2.CvtColor(search, gray, ColorConversionCodes.BGR2GRAY);
        using var template = new Mat(Bounds.Height, Bounds.Width, MatType.CV_8UC1);
        template.SetArray(Template);
        using var scores = new Mat();
        Cv2.MatchTemplate(gray, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point location);
        if (!double.IsFinite(score) || score < 0.72)
            return null;

        int dx = left + location.X - Bounds.Left;
        int dy = top + location.Y - Bounds.Top;
        var polygon = Array.ConvertAll(Code.Polygon, point => new Point2f(frame.Width - 1 - (point.X + dx), point.Y + dy));
        return Code with { Polygon = polygon };
    }
}
