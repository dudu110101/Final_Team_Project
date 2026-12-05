using System.Globalization;
using OpenCvSharp;

namespace VisionCell.Cam2Inspection;

internal sealed record UpperFrame(long Sequence, Mat Image, double Observed, DateTimeOffset CapturedAt,
    System.Text.Json.Nodes.JsonObject Context) : IDisposable
{
    internal UpperFrame Copy() => this with { Image = Image.Clone() };
    public void Dispose() => Image.Dispose();
}

internal sealed record UpperSavedPhoto(string ProductId, string Status, string Folder, DateTimeOffset CapturedAt,
    byte[] Original, byte[] Annotated, byte[]? Qr, byte[]? Color);

internal static class UpperEvidence
{
    internal static byte[] Encode(Mat frame, string format, Rect? roi = null)
    {
        using var cropped = roi is { } region ? new Mat(frame, region) : null;
        var image = cropped ?? frame;
        Cv2.ImEncode(format, image, out byte[] data, format == ".jpg" ? [new ImageEncodingParam(ImwriteFlags.JpegQuality, 75)] : []);
        return data.Length > 0 ? data : throw new IOException("검사 사진을 저장할 수 없습니다.");
    }

    internal static Mat Render(Mat frame, GearOutline? gear, UpperBurstResult? result = null, bool annotateColor = true)
    {
        var image = frame.Clone();
        if (gear is not null)
        {
            Cv2.DrawContours(image, [gear.Contour], -1, Scalar.Black, 7, LineTypes.AntiAlias);
            Cv2.DrawContours(image, [gear.Contour], -1, new Scalar(0, 255, 0), 3, LineTypes.AntiAlias);
            foreach (var hole in gear.Holes)
                Cv2.DrawContours(image, [hole.Contour], -1, new Scalar(255, 255, 0), 3, LineTypes.AntiAlias);
            if (gear.Teeth?.Tips is { } tips)
            {
                for (int i = 0; i < tips.Length; i++)
                {
                    var point = new Point(Math.Round(tips[i].X), Math.Round(tips[i].Y));
                    Cv2.Circle(image, point, 4, new Scalar(0, 255, 255), -1);
                    DrawText(image, (i + 1).ToString(CultureInfo.InvariantCulture), new Point(point.X + 5, point.Y - 7));
                }
            }
        }
        if (result is not null)
        {
            if (annotateColor)
            {
                foreach (var outline in result.Color.Contours)
                {
                    Cv2.DrawContours(image, [outline], -1, Scalar.Black, 6, LineTypes.AntiAlias);
                    Cv2.DrawContours(image, [outline], -1, new Scalar(255, 0, 255), 3, LineTypes.AntiAlias);
                }
            }
            if (result.Hole.Millimeters is { } mm)
                DrawText(image, FormattableString.Invariant($"Hole: {mm:F3} mm | {result.Hole.Status}"), new Point(12, 58));
        }
        return image;
    }

    internal static void DrawQr(Mat frame, IEnumerable<QrCode> codes)
    {
        foreach (var code in codes)
        {
            Point[] polygon = code.Polygon.Select(p => new Point(Math.Round(p.X), Math.Round(p.Y))).ToArray();
            var color = code.Status == "REGISTERED" ? new Scalar(0, 255, 0) : new Scalar(0, 120, 255);
            Cv2.Polylines(frame, [polygon], true, color, 3, LineTypes.AntiAlias);
            if (code.Number is { } number)
                DrawText(frame, $"QR {number:D3}", new Point(polygon[0].X, Math.Max(polygon[0].Y - 8, 17)));
        }
    }

    // The QR was read on another frame of the burst, and the gear has slid along the belt since then.
    // Move the QR outline by the gear's own displacement; if that cannot be measured reliably, print only the number.
    internal static string DrawMovedQr(Mat annotated, GearOutline? gear, UpperFrame? qrFrame, IReadOnlyList<QrCode> codes, Rect? roi)
    {
        var area = roi ?? new Rect(0, 0, annotated.Width, annotated.Height);
        var qrGear = qrFrame is null ? null : UpperGearGeometry.Measure(qrFrame.Image, roi, filterToothValleys: true).Outline;
        if (MoveQr(codes, qrGear, gear, area) is { } moved)
        {
            DrawQr(annotated, moved.Codes);
            return moved.Mode;
        }
        int line = 0;
        foreach (var number in codes.Select(code => code.Number).OfType<int>().Distinct())
            DrawText(annotated, $"QR {number:D3}", new Point(area.X + 12, area.Y + 24 + 22 * line++));
        return line > 0 ? "number_only" : "none";
    }

    internal static (IReadOnlyList<QrCode> Codes, string Mode)? MoveQr(IReadOnlyList<QrCode> codes, GearOutline? from, GearOutline? to, Rect area)
    {
        if (from is null || to is null)
            return null;
        // The bore is a small, sharp target; the outline center is the fallback when either frame lacks a single bore.
        bool bores = from.Holes.Count == 1 && to.Holes.Count == 1;
        var start = bores ? from.Holes[0].Center : new Point2d(from.Center.X, from.Center.Y);
        var end = bores ? to.Holes[0].Center : new Point2d(to.Center.X, to.Center.Y);
        double dx = end.X - start.X, dy = end.Y - start.Y;
        var moved = codes.Select(code => code with
        {
            Polygon = code.Polygon.Select(point => new Point2f((float)(point.X + dx), (float)(point.Y + dy))).ToArray()
        }).ToArray();
        bool inside = moved.All(code => code.Polygon.All(point =>
            point.X >= area.Left && point.X < area.Right && point.Y >= area.Top && point.Y < area.Bottom));
        return inside ? (moved, bores ? "moved_by_bore" : "moved_by_outline") : null;
    }

    internal static void DrawText(Mat image, string text, Point origin)
    {
        Cv2.PutText(image, text, origin, HersheyFonts.HersheySimplex, 0.55, Scalar.Black, 4, LineTypes.AntiAlias);
        Cv2.PutText(image, text, origin, HersheyFonts.HersheySimplex, 0.55, Scalar.White, 1, LineTypes.AntiAlias);
    }

    internal static UpperSavedPhoto SaveBurst(string directory, string product, UpperFrame frame, UpperBurstResult result,
        IReadOnlyList<UpperFrame> frames, Rect? roi, object details)
    {
        string root = Path.Combine(directory, "captures", "all");
        Directory.CreateDirectory(root);
        string folder = Path.Combine(root, frame.CapturedAt.ToString("yyyyMMdd_HHmmss_ffffff", CultureInfo.InvariantCulture) + "_" + product);
        string staging = Path.Combine(root, ".capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var saved = new Dictionary<string, string>();
        var qrNumber = result.Qr.Codes.FirstOrDefault()?.Number;
        string prefix = result.Qr.Status switch
        {
            "REGISTERED" => $"QR_{qrNumber:D3}", "UNREGISTERED" when qrNumber is not null => $"QR_{qrNumber:D3}_UNREGISTERED",
            "UNREGISTERED" => "QR_UNREGISTERED", "MIXED" => "QR_MIXED", _ => "QR_UNREAD"
        };
        try
        {
            var (gear, _) = UpperGearGeometry.Measure(frame.Image, roi, filterToothValleys: true);
            byte[] raw = Encode(frame.Image, ".png", roi);
            using var annotated = Render(frame.Image, gear, result, result.ColorEvidence == frame.Sequence);
            string? qrOverlay = null;
            if (result.QrSequence == frame.Sequence)
            {
                DrawQr(annotated, result.Qr.Codes);
                qrOverlay = "same_frame";
            }
            else if (result.QrSequence is { } readSequence && result.Qr.Codes.Count > 0)
                qrOverlay = DrawMovedQr(annotated, gear, frames.FirstOrDefault(candidate => candidate.Sequence == readSequence),
                    result.Qr.Codes, roi);
            byte[] marked = Encode(annotated, ".png", roi);
            SaveImage("original", prefix + ".png", raw);
            SaveImage("annotated", prefix + "_annotated.png", marked);

            byte[]? qrBytes = null;
            if (result.QrSequence is { } qrSequence)
            {
                var qrFrame = frames.First(candidate => candidate.Sequence == qrSequence);
                using var picture = qrFrame.Image.Clone();
                DrawQr(picture, result.Qr.Codes);
                var qrMarked = Encode(picture, ".png", roi);
                SaveImage("qr_original.png", prefix + "_qr_original.png", Encode(qrFrame.Image, ".png", roi));
                SaveImage("qr_annotated.png", prefix + "_qr_annotated.png", qrMarked);
                if (result.Qr.Status == "REGISTERED" && qrSequence != frame.Sequence)
                    qrBytes = qrMarked;
            }
            byte[]? colorBytes = null;
            if (result.ColorEvidence is { } colorSequence)
            {
                var colorFrame = frames.First(candidate => candidate.Sequence == colorSequence);
                var (colorGear, _) = UpperGearGeometry.Measure(colorFrame.Image, roi, filterToothValleys: true);
                using var picture = Render(colorFrame.Image, colorGear, result);
                colorBytes = Encode(picture, ".png", roi);
                SaveImage("color_original.png", prefix + "_color_original.png", Encode(colorFrame.Image, ".png", roi));
                SaveImage("color_annotated.png", prefix + "_color_annotated.png", colorBytes);
            }
            if (result.ToothEvidence is { } teethSequence)
            {
                var toothFrame = frames.First(candidate => candidate.Sequence == teethSequence);
                var (toothGear, _) = UpperGearGeometry.Measure(toothFrame.Image, roi, filterToothValleys: true);
                using var picture = Render(toothFrame.Image, toothGear);
                SaveImage("tooth_original.png", prefix + "_tooth_original.png", Encode(toothFrame.Image, ".png", roi));
                SaveImage("tooth_annotated.png", prefix + "_tooth_annotated.png", Encode(picture, ".png", roi));
            }
            var record = System.Text.Json.JsonSerializer.SerializeToNode(details, InspectionJson.Options)!.AsObject();
            record["saved_images"] = System.Text.Json.JsonSerializer.SerializeToNode(saved);
            record["evidence_files"] = System.Text.Json.JsonSerializer.SerializeToNode(saved.Values.Skip(2).ToArray());
            record["storage_roi"] = System.Text.Json.JsonSerializer.SerializeToNode(new { rect = Coordinates(roi), coordinate_space = "full_frame" });
            record["qr_overlay"] = qrOverlay;
            record["saved_at"] = InspectionJson.Now();
            InspectionJson.Save(Path.Combine(staging, "result.json"), record);
            Directory.Move(staging, folder);
            return new UpperSavedPhoto(product, result.Status, folder, frame.CapturedAt, raw, marked, qrBytes, colorBytes);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }

        void SaveImage(string name, string filename, byte[] bytes)
        {
            File.WriteAllBytes(Path.Combine(staging, filename), bytes);
            saved[name] = filename;
        }
    }

    internal static int[]? Coordinates(Rect? roi) => roi is { } rect ? [rect.X, rect.Y, rect.Width, rect.Height] : null;

    internal static void SaveSnapshot(string folder, Mat original, Mat annotated, object result)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "original.png"), Encode(original, ".png"));
        File.WriteAllBytes(Path.Combine(folder, "annotated.png"), Encode(annotated, ".png"));
        InspectionJson.Save(Path.Combine(folder, "result.json"), result);
    }
}
