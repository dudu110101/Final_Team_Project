namespace VisionCell.Wpf.PalletArm;

// Occupancy only: compare illumination-resistant boundary evidence, not product quality.
internal sealed record PalletPresenceTemplate(int Slot, double Width, double Height, double[][] Points)
{
    internal bool Valid => Width>0 && Height>0 && Points is { Length: >=40 and <=512 } &&
        Points.All(p=>p is {Length:5} && p.All(double.IsFinite) && p[0] is >=0 and <32 &&
            p[1] is >=0 and <32 && p[4] is >=0 and <4 && p[4]==(int)p[4]);
}

internal sealed record PalletPresenceModel(PalletPresenceTemplate[] Templates)
{
    internal bool Valid => Templates is {Length:>=1 and <=12} && Templates.All(t=>t is {Valid:true});

    internal PalletOccupancy Classify(byte[] pixels, double width, double height)
    {
        if (!Valid || pixels.Length!=3072 || width<=0 || height<=0) return PalletOccupancy.Unknown;
        var gray=new double[1024];
        for(int i=0;i<1024;i++)gray[i]=(pixels[i*3]*29+pixels[i*3+1]*150+pixels[i*3+2]*77)/256d;
        var ordered=(double[])gray.Clone();Array.Sort(ordered);
        if(ordered[972]<18 || gray.Count(v=>v>248)>850) return PalletOccupancy.Unknown;
        var gx=new double[1024];var gy=new double[1024];var magnitude=new double[1024];
        for(int y=1;y<31;y++)for(int x=1;x<31;x++)
        {
            int i=y*32+x;
            double dx=gray[i-31]+2*gray[i+1]+gray[i+33]-gray[i-33]-2*gray[i-1]-gray[i+31];
            double dy=gray[i+31]+2*gray[i+32]+gray[i+33]-gray[i-33]-2*gray[i-32]-gray[i-31];
            double m=Math.Sqrt(dx*dx+dy*dy);magnitude[i]=m;
            if(m>0){gx[i]=dx/m;gy[i]=dy/m;}
        }
        var sorted=(double[])magnitude.Clone();Array.Sort(sorted);
        double noise=Math.Max(3,sorted[512]*2.5);
        double best=0;bool compared=false;
        var bins=new int[4];
        foreach(var template in Templates)
        {
            Array.Clear(bins);
            foreach(var point in template.Points)bins[(int)point[4]]++;
            if(bins.Any(n=>n==0))continue;
            var sums=new double[4];
            foreach(double scale in new[]{.85,1d,1.15})
            {
                double sx=template.Width/width*scale, sy=template.Height/height*scale;
                if(sx is <.5 or >2 || sy is <.5 or >2)continue;
                compared=true;
                // Spatial tolerance is limited to the saved cell; a camera move still needs alignment.
                for(int dy=-3;dy<=3;dy++)for(int dx=-3;dx<=3;dx++)
                {
                    Array.Clear(sums);
                    foreach(var p in template.Points)
                    {
                        int x=(int)Math.Round((p[0]-15.5)*sx+15.5+dx);
                        int y=(int)Math.Round((p[1]-15.5)*sy+15.5+dy);
                        if(x is <1 or >30 || y is <1 or >30)continue;
                        int i=y*32+x;
                        double dot=gx[i]*p[2]+gy[i]*p[3];double square=dot*dot;
                        sums[(int)p[4]]+=square*square*magnitude[i]/(magnitude[i]+noise);
                    }
                    double reciprocal=0;
                    for(int b=0;b<4;b++)reciprocal+=1/Math.Max(.001,sums[b]/bins[b]);
                    best=Math.Max(best,4/reciprocal);
                }
            }
        }
        if(!compared)return PalletOccupancy.Unknown;
        if(best>=.40)return PalletOccupancy.Occupied;
        if(best>=.235)return PalletOccupancy.Unknown;
        var directions=new int[4];
        for(int i=0;i<1024;i++)
            if(i%32 is >=4 and <=27 && i/32 is >=4 and <=27 && magnitude[i]>=Math.Max(16,noise*2.4))
            {
                double angle=Math.Atan2(gy[i],gx[i])%Math.PI;if(angle<0)angle+=Math.PI;
                int bin=Math.Min(3,(int)(angle/Math.PI*4));directions[bin]++;
            }
        int strong=directions.Sum();
        if(strong>=60 && directions.Min()>strong*.15)return PalletOccupancy.Unknown;
        return PalletOccupancy.Empty;
    }
}
