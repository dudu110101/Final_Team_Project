using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VisionCell.Wpf.PalletArm;

internal sealed record PalletRegion(double X, double Y, double Width, double Height, PalletQuad? Quad = null)
{
    internal bool Valid => X >= 0 && Y >= 0 && Width >= .02 && Height >= .02 &&
        X + Width <= 1.000001 && Y + Height <= 1.000001 && (Quad is null || Quad.CheckValid(.0001));

    internal Point[] Corners => Quad is { } q
        ? Enumerable.Range(0,4).Select(i => new Point(q.X[i],q.Y[i])).ToArray()
        : [new(X,Y), new(X+Width,Y), new(X+Width,Y+Height), new(X,Y+Height)];

    internal double SampleWidth => Quad is null ? Width : ((Corners[1]-Corners[0]).Length+(Corners[2]-Corners[3]).Length)/2;
    internal double SampleHeight
    {
        get
        {
            if (Quad is null) return Height;
            var points=Corners; double area=0;
            for(int i=0;i<4;i++) area+=points[i].X*points[(i+1)%4].Y-points[(i+1)%4].X*points[i].Y;
            return Math.Abs(area)/2/SampleWidth;
        }
    }

    internal static PalletRegion FromRectified(PalletRegion rectangle, PalletQuad pallet)
    {
        var points=rectangle.Corners.Select(pallet.Map).ToArray();
        double x=points.Min(p=>p.X), y=points.Min(p=>p.Y);
        return new PalletRegion(x,y,points.Max(p=>p.X)-x,points.Max(p=>p.Y)-y,
            new PalletQuad(points.Select(p=>p.X).ToArray(),points.Select(p=>p.Y).ToArray()));
    }

    internal byte[] Sample(BitmapSource source)
    {
        BitmapSource image = source.Format == PixelFormats.Bgra32 ? source :
            new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        if (Quad is not null)
        {
            var matrix=Quad.Transform(.0001);
            int sw=image.PixelWidth, sh=image.PixelHeight;
            byte[] input=new byte[sw*sh*4]; image.CopyPixels(input,sw*4,0);
            const int count=PalletObject.SampleSize;
            var result=new byte[count*count*3];
            for(int row=0;row<count;row++)
            for(int col=0;col<count;col++)
            {
                double u=(col+.5)/count, v=(row+.5)/count, divisor=matrix[6]*u+matrix[7]*v+1;
                int sx=Math.Clamp((int)Math.Round((matrix[0]*u+matrix[1]*v+matrix[2])/divisor*(sw-1)),0,sw-1);
                int sy=Math.Clamp((int)Math.Round((matrix[3]*u+matrix[4]*v+matrix[5])/divisor*(sh-1)),0,sh-1);
                Array.Copy(input,(sy*sw+sx)*4,result,(row*count+col)*3,3);
            }
            return result;
        }
        int x = (int)(X * image.PixelWidth);
        int y = (int)(Y * image.PixelHeight);
        int width = Math.Clamp((int)(Width * image.PixelWidth), 1, image.PixelWidth - x);
        int height = Math.Clamp((int)(Height * image.PixelHeight), 1, image.PixelHeight - y);
        int stride = width * 4;
        var pixels = new byte[stride * height];
        image.CopyPixels(new Int32Rect(x, y, width, height), pixels, stride, 0);

        const int size = PalletObject.SampleSize;
        var sampled = new byte[size * size * 3];
        for (int row = 0; row < size; row++)
        for (int column = 0; column < size; column++)
            Array.Copy(pixels, row * height / size * stride + column * width / size * 4,
                sampled, (row * size + column) * 3, 3);
        return sampled;
    }
}
