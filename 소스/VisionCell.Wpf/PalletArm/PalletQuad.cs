using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VisionCell.Wpf.PalletArm;

internal sealed record PalletQuad(double[] X, double[] Y)
{
    internal static PalletQuad CurrentView => new(
        [330.0 / 640, 600.0 / 640, 500.0 / 640, 215.0 / 640],
        [0, 66.0 / 480, 462.0 / 480, 394.0 / 480]);

    internal bool Valid => CheckValid(.02);

    internal bool CheckValid(double minimumArea)
    {
        if (X is not { Length: 4 } || Y is not { Length: 4 } ||
            X.Concat(Y).Any(value => !double.IsFinite(value) || value is < 0 or > 1)) return false;
        double area = 0;
        for (int i = 0; i < 4; i++)
        {
            int j = (i + 1) % 4, k = (i + 2) % 4;
            if ((X[j]-X[i])*(Y[k]-Y[j])-(Y[j]-Y[i])*(X[k]-X[j]) <= 0.000001) return false;
            area += X[i]*Y[j]-X[j]*Y[i];
        }
        return area > minimumArea;
    }

    internal double[] Transform(double minimumArea = .02)
    {
        if (!CheckValid(minimumArea)) throw new ArgumentException("팔레트 네 모서리 순서를 확인하세요.");

        double ax = X[1] - X[2], bx = X[3] - X[2], dx = X[0] - X[1] + X[2] - X[3];
        double ay = Y[1] - Y[2], by = Y[3] - Y[2], dy = Y[0] - Y[1] + Y[2] - Y[3];
        double gx = 0, gy = 0;
        if (Math.Abs(dx) + Math.Abs(dy) > 1e-12)
        {
            double determinant = ax * by - bx * ay;
            if (Math.Abs(determinant) < 1e-12) throw new ArgumentException("팔레트 모서리가 겹칩니다.");
            gx = (dx * by - bx * dy) / determinant;
            gy = (ax * dy - dx * ay) / determinant;
        }

        if (1 + gx <= 1e-8 || 1 + gy <= 1e-8 || 1 + gx + gy <= 1e-8)
            throw new ArgumentException("팔레트 수평 보정 좌표 오류.");

        return [X[1] - X[0] + gx * X[1], X[3] - X[0] + gy * X[3], X[0],
            Y[1] - Y[0] + gx * Y[1], Y[3] - Y[0] + gy * Y[3], Y[0], gx, gy];
    }

    internal Point Map(Point point)
    {
        var t = Transform();
        double d = t[6]*point.X+t[7]*point.Y+1;
        return new Point((t[0]*point.X+t[1]*point.Y+t[2])/d, (t[3]*point.X+t[4]*point.Y+t[5])/d);
    }

    internal Point Unmap(Point point)
    {
        var t = Transform();
        double a=t[0], b=t[1], c=t[2], d=t[3], e=t[4], f=t[5], g=t[6], h=t[7];
        double divisor=(d*h-e*g)*point.X+(b*g-a*h)*point.Y+a*e-b*d;
        if (Math.Abs(divisor)<1e-12) throw new ArgumentException("팔레트 역변환 좌표 오류");
        return new Point(((e-f*h)*point.X+(c*h-b)*point.Y+b*f-c*e)/divisor,
            ((f*g-d)*point.X+(a-c*g)*point.Y+c*d-a*f)/divisor);
    }

    internal BitmapSource Warp(BitmapSource source, int width, int height)
    {
        double[] matrix = Transform();
        var bitmap = source.Format == PixelFormats.Bgra32
            ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        int sourceWidth = bitmap.PixelWidth;
        int sourceHeight = bitmap.PixelHeight;
        int sourceStride = sourceWidth * 4;
        var pixels = new byte[sourceStride * sourceHeight];
        var output = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, sourceStride, 0);

        for (int y = 0; y < height; y++)
        {
            double v = (double)y / (height - 1);
            for (int x = 0; x < width; x++)
            {
                double u = (double)x / (width - 1);
                double divisor = matrix[6] * u + matrix[7] * v + 1;
                double sx = Math.Clamp((matrix[0] * u + matrix[1] * v + matrix[2]) / divisor * (sourceWidth - 1), 0, sourceWidth - 1);
                double sy = Math.Clamp((matrix[3] * u + matrix[4] * v + matrix[5]) / divisor * (sourceHeight - 1), 0, sourceHeight - 1);
                int left = (int)sx, top = (int)sy;
                int right = Math.Min(left + 1, sourceWidth - 1), bottom = Math.Min(top + 1, sourceHeight - 1);
                double tx = sx - left, ty = sy - top;
                int pixel = (y * width + x) * 4;

                for (int channel = 0; channel < 3; channel++)
                {
                    double upper = pixels[top * sourceStride + left * 4 + channel] * (1 - tx)
                        + pixels[top * sourceStride + right * 4 + channel] * tx;
                    double lower = pixels[bottom * sourceStride + left * 4 + channel] * (1 - tx)
                        + pixels[bottom * sourceStride + right * 4 + channel] * tx;
                    output[pixel + channel] = (byte)Math.Round(upper * (1 - ty) + lower * ty);
                }
                output[pixel + 3] = 255;
            }
        }

        var corrected = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, output, width * 4);
        corrected.Freeze();
        return corrected;
    }
}
